using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Compact run metadata captured at translation start and persisted on the history entry.</summary>
public sealed record HistoryRunMeta(
    string Model,
    string PresetName,
    string Formality,
    string Style,
    string Complexity,
    string Context)
{
    public static HistoryRunMeta From(ProviderRoute route, TranslationOptions options)
    {
        var activePreset = options.ActivePreset;
        return new HistoryRunMeta(
            Model: route.Model?.Trim() ?? "",
            PresetName: activePreset?.Name?.Trim() ?? "",
            Formality: options.Formality == Models.Formality.Default ? "" : options.Formality.Token(),
            Style: options.Style == Models.Style.Natural ? "" : options.Style.Token(),
            Complexity: options.Complexity == Models.Complexity.Standard ? "" : options.Complexity.Token(),
            Context: activePreset is null ? (options.Context?.Trim() ?? "") : "");
    }
}

/// <summary>A finished translation: the history entry it produced, how long the run took and what it cost.
/// <see cref="IsTooShort"/> tells that the text, or a part of a split one, came back much shorter than its source.</summary>
public sealed record TranslationOutcome(HistoryEntry Entry, TimeSpan Elapsed, TokenUsage Usage, bool Truncated = false, bool IsTooShort = false);

/// <summary>A finished context translation with truncation, short-answer, and resolved target metadata.</summary>
public sealed record ContextTranslationOutcome(string Output, TimeSpan Elapsed, bool Truncated = false, bool IsTooShort = false, string TargetIso = "");

/// <summary>Thrown when a multi-chunk translation fails on chunk 2+, carrying the already-billed usage, the partial output
/// and the history entry it was saved to, if any.</summary>
public sealed class ChunkTranslationException(
    int failedChunk,
    int totalChunks,
    string partialOutput,
    TokenUsage? billedUsage,
    HistoryEntry? entry,
    Exception inner) : Exception(inner.Message, inner)
{
    public int FailedChunk { get; } = failedChunk;
    public int TotalChunks { get; } = totalChunks;
    public string PartialOutput { get; } = partialOutput;
    public TokenUsage? BilledUsage { get; } = billedUsage;
    public HistoryEntry? Entry { get; } = entry;
}

/// <summary>Owns the provider, the cancellation token of the current run, streaming coalescing and history.</summary>
public sealed class TranslationCoordinator(
    ITranslationProvider provider,
    AppSettings settings,
    History history) : IDisposable
{
    sealed class CtsSlot { public CancellationTokenSource? Current; }

    readonly Lock ctsLock = new();
    readonly CtsSlot mainSlot = new();
    readonly CtsSlot auxSlot = new();
    readonly CtsSlot altSlot = new();
    readonly CtsSlot insightsSlot = new();
    readonly CtsSlot applyInsightSlot = new();
    readonly CtsSlot backTranslateSlot = new();
    readonly CtsSlot contextTranslateSlot = new();
    readonly object idleLock = new();
    int active;
    TaskCompletionSource idle = NewIdle();

    static TaskCompletionSource NewIdle() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // active and idle are one pair and only move under idleLock, so a reader can never observe
    // active>0 together with the previous cycle's already-completed TCS.
    void Enter() { lock (idleLock) { if (active++ == 0) idle = NewIdle(); } }
    void Exit() { lock (idleLock) { if (--active == 0) idle.TrySetResult(); } }

    /// <summary>Completes when every in-flight request has finished (after Cancel they end promptly via the cancellation token).</summary>
    public Task WhenIdleAsync()
    {
        lock (idleLock) return active == 0 ? Task.CompletedTask : idle.Task;
    }

    /// <summary>Like <see cref="WhenIdleAsync"/>, but loops: a request can start between the idle completion
    /// and the caller's next line, and a profile swap must not dispose the graph on that request.</summary>
    public async Task UntilIdleAsync()
    {
        while (Volatile.Read(ref active) > 0) await WhenIdleAsync();
    }

    /// <summary>Tracks work that starts its own task: Enter runs before <paramref name="work"/> is invoked,
    /// so the counter cannot miss the start (a task started outside the counter lets idle complete early).</summary>
    internal async Task<T> TrackAsync<T>(Func<Task<T>> work)
    {
        Enter();
        try { return await work(); }
        finally { Exit(); }
    }

    /// <summary>Same for void work, e.g. a blocking Play wrapped in Task.Run.</summary>
    internal async Task TrackAsync(Func<Task> work)
    {
        Enter();
        try { await work(); }
        finally { Exit(); }
    }

    /// <summary>Cancels whatever is running, except requests with their own token; the next run starts a fresh token.</summary>
    public void Cancel()
    {
        // Not the translation of the context: it does not depend on the text whose run is cancelled.
        CancellationTokenSource?[] snapshot;
        lock (ctsLock)
            snapshot = [mainSlot.Current, auxSlot.Current, altSlot.Current, insightsSlot.Current, applyInsightSlot.Current, backTranslateSlot.Current];
        Cts.SafeCancel(snapshot);
    }

    public void CancelInsights() => CancelSlot(insightsSlot);
    public void CancelApplyInsight() => CancelSlot(applyInsightSlot);
    public void CancelBackTranslation() => CancelSlot(backTranslateSlot);
    public void CancelContextTranslation() => CancelSlot(contextTranslateSlot);

    void CancelSlot(CtsSlot slot)
    {
        CancellationTokenSource? current;
        lock (ctsLock) current = slot.Current;
        Cts.SafeCancel(current);
    }

    public void Dispose()
    {
        Cancel();
        CancelContextTranslation();
        // when the app quits or a popup closes, the cancelled run does not get to bill or store its finished parts any more
        if (lastLongRun is { IsCompleted: false } run) SaveLeaving(run);
        history.SavePending();
    }

    internal int? ChunkThreshold { get; set; }
    internal int? MaxChunkChars { get; set; }
    internal bool? IsMidnight { get; set; }

    public Task<ContextTranslationOutcome> TranslateContextAsync(
        string text, string from, string to, QualityTier tier,
        Action<string> onText, Action<string>? onDetected = null,
        Func<string, string>? resolveTarget = null,
        TranslationOptions? optionsOverride = null,
        ProviderRoute? routeOverride = null, bool detectOnRouteOverride = false) =>
        TrackAsync(async () =>
        {
            using var runCts = BeginExtra(contextTranslateSlot);
            var mainRoute = routeOverride ?? settings.Route(tier);
            try
            {
                var ct = runCts.Token;
                var started = DateTime.UtcNow;
                var runTemperature = AppSettings.ClampTemperature(settings.Temperature);
                var runMaxTokens = settings.MaxTokens;
                var effectiveOptions = (optionsOverride ?? settings.Options).Snapshot().WithLimits(runTemperature, runMaxTokens);
                if (effectiveOptions.ReferenceText.Length > 0)
                    effectiveOptions = effectiveOptions.WithReferenceText("");

                var resolvedFrom = from;
                if (from == "auto")
                {
                    var iso = await DetectAsync(text, mainRoute, detectOnRouteOverride && routeOverride is not null, ct);
                    ct.ThrowIfCancellationRequested();
                    if (iso != "auto")
                    {
                        resolvedFrom = iso;
                        onDetected?.Invoke(iso);
                        if (resolveTarget is not null)
                            to = resolveTarget(resolvedFrom);
                    }
                }

                ct.ThrowIfCancellationRequested();

                var threshold = ChunkThreshold ?? settings.ChunkThresholdFor(mainRoute);
                var isLocal = SecretGuard.IsLocalEndpoint(mainRoute.BaseUrl);
                var maxChunkChars = MaxChunkChars ?? TextChunker.MaxChunkCharsFor(threshold, text, isLocal);
                IReadOnlyList<TextChunk> chunks = threshold > 0 && text.Length > threshold
                    ? TextChunker.Split(text, maxChunkChars)
                    : [new TextChunk(text, "")];

                if (chunks.Count == 1)
                {
                    var (output, usage, isCut) = await StreamBilledAsync(
                        (onUsage, onCut) => provider.TranslateWithRouteAsync(text, resolvedFrom, to, effectiveOptions, tier, mainRoute, ct, onUsage, onCut),
                        text, mainRoute, onText, ct);
                    Commit(text, output, resolvedFrom, to, usage, saveToHistory: false, route: mainRoute);
                    return new ContextTranslationOutcome(output, DateTime.UtcNow - started, isCut, TextRules.IsTooShort(text, output), to);
                }

                var glued = new StringBuilder();
                var completedPrefix = "";
                var isAnyCut = false;
                var isTooShort = false;
                var totalUsage = new TokenUsage(0, 0, Estimated: false);
                var hasCompletedUsage = false;
                string? prevSourceTail = null;
                string? prevTranslationTail = null;
                try
                {
                    for (var i = 0; i < chunks.Count; i++)
                    {
                        var chunk = chunks[i];
                        var sepBefore = i > 0 ? chunks[i - 1].SeparatorAfter : "";
                        var sourceBefore = i > 0 ? chunks[i - 1].Text : "";
                        if (TextRules.HasNothingToTranslate(chunk.Text))
                        {
                            var passthrough = TextRules.StripHidden(chunk.Text);
                            TextChunker.AppendChunk(glued, passthrough, sepBefore, sourceBefore, chunk.Text);
                            completedPrefix = glued.ToString();
                            continue;
                        }

                        ct.ThrowIfCancellationRequested();
                        var context = new ChunkContext(i, chunks.Count, prevSourceTail, prevTranslationTail);
                        var (chunkOutput, chunkUsage, chunkCut) = await StreamBilledAsync(
                            (onUsage, onCut) => provider.TranslateChunkWithRouteAsync(
                                chunk.Text, resolvedFrom, to, effectiveOptions, tier, context, mainRoute, ct, onUsage, onCut),
                            chunk.Text, mainRoute,
                            soFar => onText(TextChunker.FormatProgress(completedPrefix, soFar, sepBefore, sourceBefore, chunk.Text)),
                            ct);
                        totalUsage = totalUsage.Add(chunkUsage);
                        hasCompletedUsage = true;
                        isAnyCut |= chunkCut;
                        isTooShort |= TextRules.IsTooShort(chunk.Text, chunkOutput);
                        TextChunker.AppendChunk(glued, chunkOutput, sepBefore, sourceBefore, chunk.Text);
                        completedPrefix = glued.ToString();
                        prevSourceTail = TextChunker.Tail(chunk.Text);
                        prevTranslationTail = TextChunker.Tail(chunkOutput);
                    }
                }
                catch
                {
                    if (hasCompletedUsage)
                        history.Pending.AddUsage(totalUsage, mainRoute);
                    throw;
                }

                onText(completedPrefix);
                Commit(text, completedPrefix, resolvedFrom, to, totalUsage, saveToHistory: false, route: mainRoute);
                return new ContextTranslationOutcome(completedPrefix, DateTime.UtcNow - started, isAnyCut, isTooShort, to);
            }
            catch (Exception ex) when (ex is not SameLanguageException && !runCts.IsCancellationRequested)
            {
                LogFailure("context translation", mainRoute, ex);
                throw;
            }
            finally
            {
                EndSlot(contextTranslateSlot, runCts);
                history.SavePending();
            }
        });

    /// <summary>Streams the translation: <paramref name="onText"/> gets the whole text so far.</summary>
    public Task<TranslationOutcome> TranslateAsync(string text, string from, string to, QualityTier tier,
        Action<string> onText, Action<string>? onDetected = null, Action<int, int>? onProgress = null,
        Func<string, string>? resolveTarget = null, TranslationOptions? optionsOverride = null,
        bool saveToHistory = true, ProviderRoute? routeOverride = null, bool detectOnRouteOverride = false,
        HistoryEntry? lineage = null) =>
        TrackAsync(() => TranslateCore(text, from, to, tier, onText, onDetected, onProgress, resolveTarget, optionsOverride, saveToHistory, routeOverride, detectOnRouteOverride, lineage));

    /// <summary>What decides the translation of a part of a long text. Parts are reused only under the same key.</summary>
    sealed record LongRunKey(string From, string To, string Instructions, string ReferenceText, string BaseUrl, string Model, string Effort, double? Temperature, int MaxTokens, int MaxChunkChars)
    {
        /// <summary>What the history keeps of the key.</summary>
        public string Hash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    /// <summary>A translated part of a long text.</summary>
    sealed record DoneChunk(string Source, string Translation, bool IsCut)
    {
        /// <summary>What separates its source from that of the next part of the same chunk.</summary>
        public string SeparatorAfter { get; init; } = "";
        /// <summary>What the answer had between its translation and the next part of the same answer.</summary>
        public string TranslationGap { get; init; } = "";
        /// <summary>Paid for, and in no history entry yet.</summary>
        public bool IsUnsaved { get; set; }

        public bool IsComplete => !IsCut && !TextRules.IsTooShort(Source, Translation) && SecretGuard.KeepsPlaceholders(Source, Translation);
    }

    /// <summary>A long translation as a later one sees it, whether it is still in memory or read from the history.</summary>
    sealed record PartedRun(
        string Text,
        string Output,
        bool IsCompleted,
        IReadOnlyList<DoneChunk> Parts,
        HistoryEntry? Entry,
        TranslationParts? StoredParts,
        IReadOnlyList<string>? Spans = null);

    /// <summary>A translation kept in parts: a text split into chunks, or one with code lines. Its finished parts are paid,
    /// so a later run sends only what it cannot take from here.</summary>
    sealed class LongRun(LongRunKey key, string text, string requestedFrom, ProviderRoute route, IReadOnlyList<TextChunk> chunks, HistoryEntry? continued, TranslationParts? restoredParts = null)
    {
        readonly List<TextChunk> chunks = [.. chunks];
        readonly Lock usageLock = new();
        TokenUsage unbilled = new(0, 0, Estimated: false);

        public LongRunKey Key { get; } = key;
        public string Text { get; } = text;
        public string RequestedFrom { get; } = requestedFrom;
        public ProviderRoute Route { get; } = route;
        public IReadOnlyList<TextChunk> Chunks => chunks;
        /// <summary>One slot for every chunk of the text with its translated parts, null until it is translated.
        /// A chunk with nothing to translate is never sent: it is its own translation.</summary>
        public List<IReadOnlyList<DoneChunk>?> DoneChunks { get; } = [.. chunks.Select(chunk => TextRules.HasNothingToTranslate(chunk.Text)
            ? (IReadOnlyList<DoneChunk>)[new DoneChunk(chunk.Text, TextRules.StripHidden(chunk.Text), IsCut: false)]
            : null)];
        public bool IsCompleted { get; set; }
        /// <summary>False for a text that is kept out of the history.</summary>
        public bool SavesToHistory { get; init; }
        /// <summary><see cref="History.Clears"/> when the run started.</summary>
        public int ClearsAtStart { get; init; }
        /// <summary>The translation up to the first missing chunk.</summary>
        public string FinishedOutput { get; set; } = "";
        /// <summary>Holds the unfinished text until the whole one replaces it.</summary>
        public HistoryEntry? Entry { get; set; } = continued;
        /// <summary>Run metadata captured at start so unfinished saves keep the same model/options.</summary>
        public HistoryRunMeta? Meta { get; init; }
        /// <summary>The entry the user edited or re-ran from, so unfinished saves join the right group.</summary>
        public HistoryEntry? Lineage { get; init; }

        /// <summary>Puts each matched item of <paramref name="reusable"/> into its slot by position.</summary>
        public void Reuse(IReadOnlyList<DoneChunk> reusable, int?[] matchedParts)
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                if (matchedParts[i] is not { } found) continue;
                // the chunk has its own separator, and the part is joined to another answer now
                DoneChunks[i] = [reusable[found] with { SeparatorAfter = "", TranslationGap = "" }];
            }
        }

        /// <summary>Replaces one edit-window placeholder chunk with its verified unit chunks and translations.
        /// Non-blank verified units are marked unsaved so a later failure preserves them; edit request usage is
        /// recorded separately via <see cref="AddUsage"/> right after each request completes.</summary>
        public void ReplaceWithEditParts(int index, IReadOnlyList<TextChunk> unitChunks, IReadOnlyList<IReadOnlyList<DoneChunk>> unitDone)
        {
            foreach (var parts in unitDone)
                foreach (var part in parts)
                    part.IsUnsaved = !TextRules.HasNothingToTranslate(part.Source);
            chunks.RemoveAt(index);
            chunks.InsertRange(index, unitChunks);
            DoneChunks.RemoveAt(index);
            DoneChunks.InsertRange(index, unitDone);
        }

        /// <summary>Adds already-billed request usage without committing a chunk (used for B1/R4 edit requests).</summary>
        public void AddUsage(TokenUsage usage)
        {
            lock (usageLock)
                unbilled = unbilled.Add(usage);
        }

        /// <summary>The parts up to the first missing chunk: those an entry of the unfinished text holds.</summary>
        IEnumerable<DoneChunk> FinishedPrefix => DoneChunks.TakeWhile(parts => parts is not null).SelectMany(parts => parts!);

        /// <summary>Whether an entry would hold a part that no entry has yet: of this run, or of an earlier one that wrote none.</summary>
        public bool HasUnsavedParts => FinishedPrefix.Any(part => part.IsUnsaved);

        public void MarkSaved()
        {
            foreach (var part in FinishedPrefix) part.IsUnsaved = false;
        }

        /// <summary>Contiguous finished source spans of this run, with exact chunk separators restored.</summary>
        public List<string> FinishedSpans()
        {
            var spans = new List<string>();
            var current = new StringBuilder();
            var pendingSep = "";
            for (var i = 0; i < chunks.Count; i++)
            {
                if (DoneChunks[i] is null)
                {
                    if (current.Length > 0)
                    {
                        spans.Add(current.ToString());
                        current.Clear();
                    }
                    pendingSep = "";
                    continue;
                }
                if (current.Length > 0) current.Append(pendingSep);
                current.Append(chunks[i].Text);
                pendingSep = chunks[i].SeparatorAfter;
            }
            if (current.Length > 0) spans.Add(current.ToString());
            return spans;
        }

        /// <summary>Whether a run of <paramref name="laterText"/> is a later version of this one, which then needs no entry
        /// of its own: under the same key, with at least half of its finished text by characters matched in order.</summary>
        public bool IsReplacedBy(LongRunKey laterKey, string laterText) =>
            laterKey == Key && MatchesHalfOfFinished(Text, FinishedSpans(), laterText, CollectIdentityUnits(laterText, Key.MaxChunkChars), Key.MaxChunkChars);

        public void AddChunk(int index, IReadOnlyList<DoneChunk> parts, TokenUsage usage)
        {
            foreach (var part in parts) part.IsUnsaved = true;
            DoneChunks[index] = parts;
            lock (usageLock)
                unbilled = unbilled.Add(usage);
        }

        /// <summary>The characters the chunks still to be sent take: the instructions, the text and the context before it.</summary>
        public int CharsToSend()
        {
            var chars = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (DoneChunks[i] is not null) continue;
                chars += Key.Instructions.Length + Key.ReferenceText.Length + chunks[i].Text.Length;
                if (i == 0) continue;
                var sourceTail = TextChunker.Tail(chunks[i - 1].Text).Length;
                // a chunk still to be sent has no translation yet: it counts as long as its source
                chars += sourceTail + (DoneChunks[i - 1] is { } before ? TextChunker.Tail(before[^1].Translation).Length : sourceTail);
            }
            return chars;
        }

        public TokenUsage TakeUnbilled()
        {
            lock (usageLock)
            {
                var usage = unbilled;
                unbilled = new(0, 0, Estimated: false);
                return usage;
            }
        }

        /// <summary>What the history keeps of the parts that <paramref name="output"/> holds; null when it holds none.</summary>
        public TranslationParts? PartsIn(string output)
        {
            if (restoredParts is not null && output == FinishedOutput) return restoredParts;
            var glued = new StringBuilder();
            var places = new List<TranslationPart>();
            var sourceStart = 0;
            var separator = "";
            // the parts before the first missing one, glued as for the screen: whitespace is trimmed where chunks join
            for (var i = 0; i < chunks.Count && DoneChunks[i] is { } parts; i++)
            {
                for (var j = 0; j < parts.Count; j++)
                {
                    var done = parts[j];
                    int start;
                    if (j == 0)
                    {
                        // the separator written into the translation can differ from the one of the source
                        (start, var written) = TextChunker.AppendChunk(glued, done.Translation, separator,
                            i > 0 ? chunks[i - 1].Text : "", done.Source);
                        if (places.Count > 0) places[^1] = places[^1] with { OutputLength = Math.Max(0, start - written - places[^1].OutputStart) };
                    }
                    else
                    {
                        glued.Append(parts[j - 1].TranslationGap);
                        start = glued.Length;
                        glued.Append(done.Translation);
                    }
                    places.Add(new TranslationPart(sourceStart, done.Source.Length, start, glued.Length - start, done.IsCut));
                    separator = j < parts.Count - 1 ? done.SeparatorAfter : done.SeparatorAfter + chunks[i].SeparatorAfter;
                    sourceStart += done.Source.Length + separator.Length;
                }
            }

            var finished = glued.ToString();
            // while the next part streams in, the whitespace at the end of the finished ones is already gone
            var kept = finished.TrimEnd();
            if (TextRules.HasNothingToTranslate(finished) || !output.StartsWith(kept, StringComparison.Ordinal)) return null;
            if (!output.StartsWith(finished, StringComparison.Ordinal))
                places[^1] = places[^1] with { OutputLength = Math.Max(0, kept.Length - places[^1].OutputStart) };
            return new TranslationParts(Key.Hash(), IsCompleted, places);
        }
    }

    /// <summary>The parts an answer holds: one for every part of a marked chunk that can be told apart, or the whole chunk.</summary>
    static List<DoneChunk> PartsOf(string source, PartMarks? marks, string answer, bool isCut)
    {
        if (marks is null) return [new DoneChunk(source, answer, isCut)];
        var cut = marks.Cut(answer, isCut);
        return cut.Select((part, i) => new DoneChunk(part.Piece.Text, part.Translation, isCut && i == cut.Count - 1)
        {
            SeparatorAfter = part.Piece.SeparatorAfter,
            TranslationGap = part.Gap,
        }).ToList();
    }

    /// <summary>The last run, when it was a long one and has not been completed.</summary>
    LongRun? longRun;
    /// <summary>The last long run that got a part, completed or not. Short runs leave it, so its parts stay for the next long one.</summary>
    LongRun? lastLongRun;

    /// <summary>Reconstructs exact source separators between stored parts when available.</summary>
    static List<DoneChunk> WithSeparators(string source, List<DoneChunk> done, TranslationParts? parts)
    {
        if (parts is null || parts.Places.Count != done.Count) return done;
        var places = parts.Places;
        var result = new List<DoneChunk>(done.Count);
        for (var i = 0; i < done.Count; i++)
        {
            var end = places[i].SourceStart + places[i].SourceLength;
            var next = i + 1 < places.Count ? places[i + 1].SourceStart : source.Length;
            var sep = end >= 0 && next >= end && next <= source.Length ? source[end..next] : done[i].SeparatorAfter;
            result.Add(done[i] with { SeparatorAfter = sep });
        }
        return result;
    }

    /// <summary>The long runs under <paramref name="key"/> that have parts, newest first. The last run of this coordinator
    /// is taken from memory, where it has all its parts, and stands where its entry stands in the history. Without an entry
    /// there (a text that is kept out of the history, or a deleted one) it goes first.</summary>
    List<PartedRun> RunsUnder(LongRunKey key)
    {
        var runs = new List<PartedRun>();
        var entries = history.SnapshotEntries();
        var last = lastLongRun?.Key == key ? lastLongRun : null;
        var lastParts = last?.PartsIn(last.FinishedOutput);
        var lastRun = last is null ? null
            : new PartedRun(last.Text, last.FinishedOutput, last.IsCompleted,
                WithSeparators(last.Text, [.. last.DoneChunks.SelectMany(parts => parts ?? [])], lastParts),
                last.Entry, lastParts, last.FinishedSpans());
        if (lastRun is not null && !Array.Exists(entries, entry => ReferenceEquals(entry, lastRun.Entry)))
            runs.Add(lastRun);

        var keyHash = key.Hash();
        foreach (var entry in entries)
        {
            if (ReferenceEquals(entry, lastRun?.Entry))
            {
                runs.Add(lastRun!);
                continue;
            }
            if (entry.Parts is not { } parts || parts.KeyHash != keyHash) continue;
            var done = parts.Places.ConvertAll(place => new DoneChunk(
                entry.Source.Substring(place.SourceStart, place.SourceLength),
                entry.OriginalOutput.Substring(place.OutputStart, place.OutputLength),
                place.IsCut));
            runs.Add(new PartedRun(entry.Source, entry.OriginalOutput, parts.IsCompleted, WithSeparators(entry.Source, done, parts), entry, parts));
        }
        return runs;
    }

    /// <summary>Groups contiguous stored parts of <paramref name="run"/> into source spans so multi-chunk documents
    /// (including 2-chunk prose and level-3 log blocks) evaluate document identity at fine unit granularity.</summary>
    static List<string> FinishedSpansOf(PartedRun run)
    {
        if (run.Spans is { Count: > 0 } spansFromRun)
            return [.. spansFromRun];
        if (run.StoredParts is { Places.Count: > 0 } stored && stored.Places.Count == run.Parts.Count)
        {
            var spans = new List<string>();
            var spanStart = stored.Places[0].SourceStart;
            var spanEnd = spanStart + stored.Places[0].SourceLength;
            for (var i = 1; i < stored.Places.Count; i++)
            {
                var p = stored.Places[i];
                if (p.SourceStart >= spanEnd &&
                    TextRules.HasNothingToTranslate(run.Text.Substring(spanEnd, p.SourceStart - spanEnd)))
                {
                    spanEnd = p.SourceStart + p.SourceLength;
                }
                else
                {
                    spans.Add(run.Text.Substring(spanStart, spanEnd - spanStart));
                    spanStart = p.SourceStart;
                    spanEnd = p.SourceStart + p.SourceLength;
                }
            }
            spans.Add(run.Text.Substring(spanStart, spanEnd - spanStart));
            return spans;
        }

        var fallback = new List<string>();
        var current = new StringBuilder();
        var pendingSep = "";
        foreach (var part in run.Parts)
        {
            if (part.Source.Length == 0) continue;
            if (current.Length > 0)
            {
                if (pendingSep.Length > 0) current.Append(pendingSep);
                else
                {
                    fallback.Add(current.ToString());
                    current.Clear();
                }
            }
            current.Append(part.Source);
            pendingSep = part.SeparatorAfter;
        }
        if (current.Length > 0) fallback.Add(current.ToString());
        return fallback;
    }

    /// <summary>Collects match units for document-identity checks by splitting at line breaks first and only falling
    /// back to <see cref="TextChunker.CollectMatchUnits"/> for individual lines longer than
    /// <paramref name="maxChunkChars"/>, so line-structured documents (logs, CSV, subtitles, code, Thai) keep
    /// consistent line units even when blocks cross <paramref name="maxChunkChars"/> or blank lines are toggled.</summary>
    internal static List<TextChunk> CollectIdentityUnits(string text, int maxChunkChars)
    {
        if (maxChunkChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChunkChars));
        if (string.IsNullOrEmpty(text)) return [];
        var lines = TextChunker.SplitLines(text);
        var expanded = new List<TextChunk>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Text.Length <= maxChunkChars)
            {
                expanded.Add(line);
                continue;
            }
            var sub = TextChunker.CollectMatchUnits(line.Text, maxChunkChars);
            for (var i = 0; i < sub.Count - 1; i++)
                expanded.Add(sub[i]);
            var last = sub[^1];
            expanded.Add(last with { SeparatorAfter = last.SeparatorAfter + line.SeparatorAfter });
        }
        return expanded;
    }

    /// <summary>Whether <paramref name="text"/> matches at least half of the finished non-blank source characters of
    /// <paramref name="finishedSpans"/> in order, evaluated at fine unit granularity.</summary>
    static bool MatchesHalfOfFinished(string previousText, IReadOnlyList<string> finishedSpans, string text,
        List<TextChunk> textUnits, int maxChunkChars)
    {
        if (previousText == text) return true;
        var finished = new List<string>();
        foreach (var span in finishedSpans)
        {
            if (TextRules.HasNothingToTranslate(span)) continue;
            var units = CollectIdentityUnits(span, maxChunkChars);
            var packed = TextChunker.PackUnitsAtMost(units, maxUnits: 128);
            foreach (var u in packed)
            {
                if (!TextRules.HasNothingToTranslate(u.Text))
                    finished.Add(u.Text);
            }
        }
        var finishedChars = finished.Sum(source => (long)source.Length);
        if (finishedChars == 0) return false;
        var matchedChars = TextChunker.MatchedCharsInOrder(text, textUnits, finished);
        return (long)matchedChars * 2 >= finishedChars;
    }

    /// <summary>The newest run of this document: of the same text, or matching at least half of its finished text by
    /// characters in order. Translations of other documents may be newer.</summary>
    static PartedRun? NewestRunOfDocument(List<PartedRun> runs, string text, int maxChunkChars)
    {
        if (runs.Count == 0) return null;
        List<TextChunk>? textUnits = null;
        return runs.Find(run => run.Text == text ||
            MatchesHalfOfFinished(run.Text, FinishedSpansOf(run), text,
                textUnits ??= CollectIdentityUnits(text, maxChunkChars), maxChunkChars));
    }

    /// <summary>The parts of the newest run of this document that can be reused for this text.</summary>
    static List<DoneChunk> ReusableFromNewest(PartedRun? newest, string text, bool reuseEdited, bool allowUnfinishedEdited)
    {
        if (newest is null) return [];
        if (newest.Text == text)
        {
            // translating a completed text again asks for another version of it;
            // retrying an unfinished run reuses only its complete parts
            return newest.IsCompleted ? [] : [.. newest.Parts.Where(part => part.IsComplete)];
        }
        // an edited text: reuse only complete parts from the latest version, when enabled;
        // cloud edit mode requires a completed basis so edits never bypass B1+R4 consistency checks
        if (!reuseEdited || (!allowUnfinishedEdited && !newest.IsCompleted)) return [];
        return [.. newest.Parts.Where(part => part.IsComplete)];
    }

    /// <summary>True when every stored place sits inside its text in non-overlapping source and output order and
    /// leaves no translatable text uncovered.</summary>
    static bool AreOrderedPlaces(string text, string output, IReadOnlyList<TranslationPart> places)
    {
        var sourceEnd = 0;
        var outputEnd = 0;
        foreach (var place in places)
        {
            if (place.SourceStart < sourceEnd || place.SourceLength < 0 || place.SourceStart > text.Length - place.SourceLength)
                return false;
            if (place.OutputStart < outputEnd || place.OutputLength < 0 || place.OutputStart > output.Length - place.OutputLength)
                return false;
            if (!TextRules.HasNothingToTranslate(text.Substring(sourceEnd, place.SourceStart - sourceEnd)))
                return false;
            if (!TextRules.HasNothingToTranslate(output.Substring(outputEnd, place.OutputStart - outputEnd)))
                return false;
            sourceEnd = place.SourceStart + place.SourceLength;
            outputEnd = place.OutputStart + place.OutputLength;
        }
        return TextRules.HasNothingToTranslate(text[sourceEnd..]) &&
               TextRules.HasNothingToTranslate(output[outputEnd..]);
    }

    /// <summary>Reconstructs chunks and done parts from an exact earlier completed run so it can become the newest run.</summary>
    static (List<TextChunk> Chunks, List<DoneChunk> Done) RestoreChunks(string text, string output, TranslationParts parts)
    {
        var chunks = new List<TextChunk>(parts.Places.Count + 1);
        var done = new List<DoneChunk>(parts.Places.Count + 1);
        if (parts.Places.Count > 0 && (parts.Places[0].SourceStart > 0 || parts.Places[0].OutputStart > 0))
        {
            var leadSource = text[..parts.Places[0].SourceStart];
            var leadOut = output[..parts.Places[0].OutputStart];
            var sepAt = leadSource.IndexOfAny('\r', '\n');
            var leadText = sepAt >= 0 ? leadSource[..sepAt] : leadSource;
            var leadSep = sepAt >= 0 ? leadSource[sepAt..] : "";
            var leadTranslation = leadSource.Length > 0 ? TextRules.StripHidden(leadText) : TextRules.StripHidden(leadOut);
            var leadGap = leadSource.Length > 0 ? TextRules.StripHidden(leadSep) : "";
            chunks.Add(new TextChunk(leadText, leadSep));
            done.Add(new DoneChunk(leadText, leadTranslation, IsCut: false) { SeparatorAfter = leadSep, TranslationGap = leadGap });
        }
        for (var i = 0; i < parts.Places.Count; i++)
        {
            var place = parts.Places[i];
            var nextSourceStart = i + 1 < parts.Places.Count ? parts.Places[i + 1].SourceStart : text.Length;
            var nextOutputStart = i + 1 < parts.Places.Count ? parts.Places[i + 1].OutputStart : output.Length;
            var sourceText = text.Substring(place.SourceStart, place.SourceLength);
            var sepAfter = text.Substring(place.SourceStart + place.SourceLength, nextSourceStart - (place.SourceStart + place.SourceLength));
            var outputText = output.Substring(place.OutputStart, place.OutputLength);
            var gapAfter = output.Substring(place.OutputStart + place.OutputLength, nextOutputStart - (place.OutputStart + place.OutputLength));
            chunks.Add(new TextChunk(sourceText, sepAfter));
            done.Add(new DoneChunk(sourceText, outputText, place.IsCut) { SeparatorAfter = sepAfter, TranslationGap = gapAfter });
        }
        return (chunks, done);
    }

    static bool RoutesDiffer(ProviderRoute a, ProviderRoute b) =>
        !string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.Model, b.Model, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.ApiKey, b.ApiKey, StringComparison.Ordinal) ||
        !string.Equals(a.Effort, b.Effort, StringComparison.OrdinalIgnoreCase);

    async Task<TranslationOutcome> TranslateCore(string text, string from, string to, QualityTier tier,
        Action<string> onText, Action<string>? onDetected, Action<int, int>? onProgress,
        Func<string, string>? resolveTarget, TranslationOptions? optionsOverride, bool saveToHistory,
        ProviderRoute? routeOverride, bool detectOnRouteOverride, HistoryEntry? lineage)
    {
        using var runCts = Begin();
        var previous = longRun;
        longRun = null;
        try
        {
            var ct = runCts.Token;
            var started = DateTime.UtcNow;
            var clearsAtStart = history.Clears;
            var resolvedFrom = from;
            var mainRoute = routeOverride ?? settings.Route(tier);
            var runTemperature = AppSettings.ClampTemperature(settings.Temperature);
            var runMaxTokens = settings.MaxTokens;
            // like the route, the options and sampling limits are those of the start: the user can change them while the run goes on
            var effectiveOptions = (optionsOverride ?? settings.Options).Snapshot().WithLimits(runTemperature, runMaxTokens);
            var runMeta = HistoryRunMeta.From(mainRoute, effectiveOptions);
            if (from == "auto")
            {
                var iso = previous is not null && previous.RequestedFrom == from && previous.Text == text
                    ? previous.Key.From
                    : await DetectAsync(text, mainRoute, detectOnRouteOverride && routeOverride is not null, ct);
                ct.ThrowIfCancellationRequested();
                if (iso != "auto")
                {
                    resolvedFrom = iso;
                    onDetected?.Invoke(iso);
                    if (resolveTarget is not null)
                        to = resolveTarget(resolvedFrom);
                }
            }

            ct.ThrowIfCancellationRequested();

            var threshold = ChunkThreshold ?? settings.ChunkThresholdFor(mainRoute);
            var isLocal = SecretGuard.IsLocalEndpoint(mainRoute.BaseUrl);
            var maxChunkChars = MaxChunkChars ?? TextChunker.MaxChunkCharsFor(threshold, text, isLocal);
            var mustSplit = threshold > 0 && text.Length > threshold;
            var isMidnight = IsMidnight ?? AppMetadata.IsCurrentBeta;
            // captured at the start of the run, like route and options; experimental reuse runs only in Hakata Midnight;
            // local reuse also requires auto-splitting to be ON (when ChunkLongInput is OFF, TranslateOnlyChangedLocal is hidden)
            var reuseEdited = isMidnight && settings.TranslateOnlyChangedFor(mainRoute) && (!isLocal || threshold > 0);
            // small local models drop the code lines, and their chunks are small already;
            // when edit reuse is off, cloud models send plain unmarked requests too
            var canMark = reuseEdited && !isLocal;
            LongRunKey? key = null;
            PartedRun? newestRun = null;
            List<DoneChunk> reusable = [];
            IReadOnlyList<TextChunk> chunks = [new TextChunk(text, "")];
            int?[] matchedParts = [null];
            if (mustSplit || (!isLocal || threshold > 0) && text.Length > TextChunker.MarkedPieceChars)
            {
                key = new LongRunKey(resolvedFrom, to, Prompts.TranslateSystem(resolvedFrom, to, effectiveOptions, tier),
                    effectiveOptions.ReferenceText, mainRoute.BaseUrl, mainRoute.Model, mainRoute.Effort,
                    // a request with an effort carries no temperature
                    mainRoute.Effort.Length > 0 ? null : runTemperature,
                    runMaxTokens, maxChunkChars);
                var runs = RunsUnder(key);
                newestRun = NewestRunOfDocument(runs, text, maxChunkChars);

                // if the user went back to an earlier completed version of the text, restore it without a request
                if (newestRun?.Text != text)
                {
                    var exact = runs.Find(run =>
                        run.IsCompleted &&
                        run.Text == text &&
                        run.Output.Length > 0 &&
                        run.StoredParts is { IsCompleted: true } stored &&
                        run.Parts.Count > 0 &&
                        AreOrderedPlaces(text, run.Output, stored.Places) &&
                        run.Parts.All(part => part.IsComplete && (TextRules.HasNothingToTranslate(part.Source) || !TextRules.HasNothingToTranslate(part.Translation))) &&
                        !TextRules.IsTooShort(text, run.Output) &&
                        SecretGuard.KeepsPlaceholders(text, run.Output));
                    if (exact is not null)
                    {
                        var storedParts = exact.StoredParts!;
                        var (restoredChunks, restoredDone) = RestoreChunks(text, exact.Output, storedParts);
                        if (lastLongRun is { IsCompleted: false } older && !older.IsReplacedBy(key, text))
                            SaveLeaving(older);
                        onText(exact.Output);
                        var zeroUsage = new TokenUsage(0, 0, Estimated: false);
                        var exactLineage = ResolveLineage(lineage, exact.Entry, text);
                        var restoredEntry = Commit(text, exact.Output, resolvedFrom, to, zeroUsage, saveToHistory, mainRoute, continued: null, parts: storedParts, meta: runMeta, lineage: exactLineage);
                        var restoredRun = new LongRun(key, text, from, mainRoute, restoredChunks, continued: null, restoredParts: storedParts)
                        {
                            SavesToHistory = saveToHistory,
                            ClearsAtStart = clearsAtStart,
                            IsCompleted = true,
                            FinishedOutput = exact.Output,
                            Entry = saveToHistory ? restoredEntry : null,
                            Meta = runMeta,
                            Lineage = exactLineage,
                        };
                        for (var i = 0; i < restoredDone.Count; i++)
                            restoredRun.DoneChunks[i] = [restoredDone[i]];
                        lastLongRun = restoredRun;
                        return new TranslationOutcome(restoredEntry, DateTime.UtcNow - started, zeroUsage, Truncated: false, IsTooShort: false);
                    }
                }

                var allowUnfinishedEdited = !canMark || text.Length <= TextChunker.MarkedPieceChars;
                reusable = ReusableFromNewest(newestRun, text, reuseEdited, allowUnfinishedEdited);

                if (mustSplit || reusable.Count > 0)
                {
                    // the gaps of a text that fits one request fit one request too
                    var gapChars = mustSplit ? maxChunkChars : text.Length;
                    (chunks, matchedParts) = TextChunker.SplitAroundInOrder(text, gapChars, reusable.ConvertAll(done => done.Source));
                }
            }

            // every request takes the route of the start: the settings can change during a long run
            IAsyncEnumerable<string> SendWhole(string sent, TranslationOptions options, Action<TokenUsage> onUsage, Action<bool> onCut) =>
                provider.TranslateWithRouteAsync(sent, resolvedFrom, to, options, tier, mainRoute, ct, onUsage, onCut);

            if (key is null)
            {
                var (output, usage, truncated) = await StreamBilledAsync(
                    (onUsage, onCut) => SendWhole(text, effectiveOptions, onUsage, onCut),
                    text, mainRoute, onText, ct);
                var entry = Commit(text, output, resolvedFrom, to, usage, saveToHistory, mainRoute, meta: runMeta, lineage: lineage);
                return new TranslationOutcome(entry, DateTime.UtcNow - started, usage, truncated, TextRules.IsTooShort(text, output));
            }

            long matchedSourceChars = 0;
            for (var i = 0; i < chunks.Count; i++)
                if (matchedParts[i] is not null && !TextRules.HasNothingToTranslate(chunks[i].Text))
                    matchedSourceChars += chunks[i].Text.Length;
            var tooMuchChanged = !mustSplit && newestRun is not null && newestRun.Text != text
                && matchedSourceChars * 2 < Math.Max((long)newestRun.Text.Length, text.Length);

            // post-edit two-request flow (B1 + R4) on cloud texts above MarkedPieceChars with a completed newest run
            var hasEditPlan = false;
            var editingCompleted = newestRun is { IsCompleted: true } && newestRun.Text != text;
            List<AlignedDocUnit> aligned = [];
            List<IReadOnlyList<DoneChunk>?> prefilledDone = [];
            Dictionary<TextChunk, (EditWindow Window, List<int> NonBlankIndices)> editWindows = new(ReferenceEqualityComparer.Instance);
            var isEditCandidate = canMark
                && text.Length > TextChunker.MarkedPieceChars
                && editingCompleted;
            if (isEditCandidate)
            {
                if (!provider.SupportsEditPrompts)
                {
                    chunks = mustSplit ? TextChunker.Split(text, maxChunkChars) : [new TextChunk(text, "")];
                    matchedParts = new int?[chunks.Count];
                }
                else if (!tooMuchChanged)
                {
                    (aligned, chunks, prefilledDone, editWindows) = BuildEditPlan(text, newestRun!.Text, reusable, maxChunkChars, mustSplit);
                    hasEditPlan = true;
                }
            }

            // after a restart the unfinished run is known by its entry only
            var continued = !hasEditPlan && previous?.Text == text && previous.Key == key ? previous.Entry
                : !hasEditPlan && newestRun is { IsCompleted: false } && newestRun.Text == text ? newestRun.Entry
                : null;
            var effectiveLineage = ResolveLineage(lineage, newestRun?.Entry, text);
            LongRun NewRun(IReadOnlyList<TextChunk> of) => new(key, text, from, mainRoute, of, continued) { SavesToHistory = saveToHistory, ClearsAtStart = clearsAtStart, Meta = runMeta, Lineage = effectiveLineage };
            var current = NewRun(chunks);
            if (hasEditPlan)
            {
                for (var i = 0; i < prefilledDone.Count; i++)
                    if (prefilledDone[i] is { } prefilled) current.DoneChunks[i] = prefilled;
            }
            else
            {
                current.Reuse(reusable, matchedParts); // before the first request, so that a failure keeps the parts behind it too
                // a text that fits one request goes whole when half or more changed, or when reuse would not save characters
                if (!mustSplit)
                {
                    var whole = NewRun([new TextChunk(text, "")]);
                    if (tooMuchChanged || whole.CharsToSend() <= current.CharsToSend()) current = whole;
                }
            }
            longRun = current;
            var glued = new StringBuilder();
            var completedPrefix = "";
            var isTooShort = false;
            var isAnyCut = false;
            string? prevSourceTail = null;
            string? prevTranslationTail = null;

            for (var i = 0; i < current.Chunks.Count; i++)
            {
                var chunk = current.Chunks[i];
                var sepBefore = i > 0 ? current.Chunks[i - 1].SeparatorAfter : "";
                var sourceBefore = i > 0 ? current.Chunks[i - 1].Text : "";
                var parts = current.DoneChunks[i];
                if (parts is null)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var reportedProgress = false;
                        if (editWindows.Remove(chunk, out var editWin))
                        {
                            // avoid emitting an output callback before any edit window is verified/translated,
                            // so cancelling window 0 does not commit an incomplete v2 entry that shadows v1
                            if (i > 0 && current.HasUnsavedParts) onText(completedPrefix);
                            if (current.Chunks.Count > 1)
                            {
                                onProgress?.Invoke(i + 1, current.Chunks.Count);
                                reportedProgress = true;
                            }
                            var verified = await TryRunEditWindowAsync(
                                editWin.Window, editWin.NonBlankIndices, aligned, resolvedFrom, to,
                                effectiveOptions, tier, mainRoute, ct, current.AddUsage);
                            if (verified is not null)
                            {
                                var count = editWin.Window.EndUnit - editWin.Window.StartUnit + 1;
                                var unitChunks = new List<TextChunk>(count);
                                var unitDone = new List<IReadOnlyList<DoneChunk>>(count);
                                for (var k = 0; k < count; k++)
                                {
                                    var u = aligned[editWin.Window.StartUnit + k];
                                    unitChunks.Add(new TextChunk(u.Text, u.SeparatorAfter));
                                    unitDone.Add([new DoneChunk(u.Text, verified[k], IsCut: false)]);
                                }
                                current.ReplaceWithEditParts(i, unitChunks, unitDone);
                                chunk = current.Chunks[i];
                                parts = current.DoneChunks[i]!;
                            }
                        }

                        if (parts is null)
                        {
                            if (i > 0) onText(completedPrefix); // chunks taken from the previous run are not on screen yet
                            if (!reportedProgress && current.Chunks.Count > 1) onProgress?.Invoke(i + 1, current.Chunks.Count);
                            var context = new ChunkContext(i, current.Chunks.Count, prevSourceTail, prevTranslationTail);
                            var marks = canMark ? PartMarks.For(chunk.Text, TextChunker.LeadOf(current.Chunks, i)) : null;
                            var sent = marks?.Text ?? chunk.Text;
                            var options = marks is null ? effectiveOptions : effectiveOptions.WithPartMarks(marks.Example);
                            var (output, usage, isCut) = await StreamBilledAsync(
                                (onUsage, onCut) => current.Chunks.Count == 1 ? SendWhole(sent, options, onUsage, onCut)
                                    : provider.TranslateChunkWithRouteAsync(sent, resolvedFrom, to, options, tier, context, mainRoute, ct, onUsage, onCut),
                                sent, mainRoute, soFar => onText(TextChunker.FormatProgress(completedPrefix, soFar, sepBefore, sourceBefore, chunk.Text)), ct, marks);
                            parts = PartsOf(chunk.Text, marks, output, isCut);
                            current.AddChunk(i, parts, usage);
                        }
                    }
                    // blank as long as nothing is translated: then the failure is that of the first request
                    catch (Exception ex) when (!TextRules.HasNothingToTranslate(completedPrefix)
                        && (!editingCompleted || current.HasUnsavedParts)
                        && ex is not OperationCanceledException)
                    {
                        var billed = current.TakeUnbilled();
                        SaveUnfinished(current, billed);
                        throw new ChunkTranslationException(i + 1, current.Chunks.Count, completedPrefix, billed, current.Entry, ex);
                    }
                    catch
                    {
                        history.Pending.AddUsage(current.TakeUnbilled(), mainRoute);
                        throw;
                    }
                }

                var chunkText = string.Concat(parts.Select(part => part.Translation + part.TranslationGap));
                isAnyCut |= parts.Any(part => part.IsCut);
                isTooShort |= parts.Any(part => TextRules.IsTooShort(part.Source, part.Translation));
                TextChunker.AppendChunk(glued, chunkText, sepBefore, sourceBefore, chunk.Text);
                current.FinishedOutput = completedPrefix = glued.ToString();
                if (TextRules.HasNothingToTranslate(chunk.Text)) continue;

                // only a run that has a part replaces the older one, so a failure before the first keeps the paid parts
                if (!editingCompleted || current.HasUnsavedParts)
                {
                    if (lastLongRun is { IsCompleted: false } older && older != current && !older.IsReplacedBy(key, text))
                        SaveLeaving(older);
                    lastLongRun = current;
                }
                prevSourceTail = TextChunker.Tail(chunk.Text);
                prevTranslationTail = TextChunker.Tail(chunkText);
            }

            if (lastLongRun is { IsCompleted: false } leaving && leaving != current && !leaving.IsReplacedBy(key, text))
                SaveLeaving(leaving);
            lastLongRun = current;
            onText(completedPrefix);
            longRun = null;
            current.IsCompleted = true;
            var totalUsage = current.TakeUnbilled();
            var commitLineage = ResolveLineage(lineage, newestRun?.Entry ?? current.Lineage, text);
            var finalEntry = Commit(text, completedPrefix, resolvedFrom, to, totalUsage, saveToHistory, mainRoute, current.Entry, current.PartsIn(completedPrefix), meta: runMeta, lineage: commitLineage);
            if (saveToHistory)
            {
                current.Entry = finalEntry; // so that RunsUnder does not list this run twice
                current.MarkSaved();
            }
            return new TranslationOutcome(finalEntry, DateTime.UtcNow - started, totalUsage, isAnyCut, isTooShort);
        }
        catch (Exception ex) when (ex is not SameLanguageException && !runCts.IsCancellationRequested)
        {
            LogFailure("translation", routeOverride ?? settings.Route(tier), ex);
            throw;
        }
        finally
        {
            EndSlot(mainSlot, runCts);
            history.SavePending(); // a run that ended without an entry may have been paid for all the same
        }
    }

    /// <summary>Aligns an edited document against the previous completed version and plans chunks for
    /// <see cref="TranslateCore"/>: unchanged units stay prefilled (unsaved = false), eligible edit windows become
    /// placeholders for B1 + R4, and ineligible windows are split with <see cref="TextChunker.Split"/> when splitting
    /// (or sent whole otherwise) as normal chunks.</summary>
    static (
        List<AlignedDocUnit> Aligned,
        IReadOnlyList<TextChunk> Chunks,
        List<IReadOnlyList<DoneChunk>?> PrefilledDone,
        Dictionary<TextChunk, (EditWindow Window, List<int> NonBlankIndices)> EditWindows)
        BuildEditPlan(string text, string previousText, List<DoneChunk> reusable, int maxChunkChars, bool mustSplit)
    {
        var basis = reusable.Select(d => new EditDone(d.Source, d.SeparatorAfter, d.Translation)).ToList();
        var (aligned, nonBlankBasis) = EditTranslation.AlignDocument(text, basis, maxChunkChars, mustSplit);
        var changedWindows = EditTranslation.PlanWindows(aligned, nonBlankBasis, maxChunkChars, mustSplit, previousText, text)
            .Where(w => w.HasChanges)
            .ToList();

        var chunks = new List<TextChunk>();
        var prefilledDone = new List<IReadOnlyList<DoneChunk>?>();
        var editWindows = new Dictionary<TextChunk, (EditWindow Window, List<int> NonBlankIndices)>(ReferenceEqualityComparer.Instance);
        var wIdx = 0;

        for (var uIdx = 0; uIdx < aligned.Count; uIdx++)
        {
            if (wIdx < changedWindows.Count && uIdx == changedWindows[wIdx].StartUnit)
            {
                var w = changedWindows[wIdx++];
                List<int> nonBlankIndices = [];
                var sb = new StringBuilder();
                for (var k = w.StartUnit; k <= w.EndUnit; k++)
                {
                    if (!aligned[k].IsBlank) nonBlankIndices.Add(k);
                    sb.Append(aligned[k].Text);
                    if (k < w.EndUnit) sb.Append(aligned[k].SeparatorAfter);
                }
                var windowText = sb.ToString();
                var windowSepAfter = aligned[w.EndUnit].SeparatorAfter;

                if (w.EligibleForEdit && nonBlankIndices.Count > 0)
                {
                    var placeholder = new TextChunk(windowText, windowSepAfter);
                    chunks.Add(placeholder);
                    prefilledDone.Add(null);
                    editWindows[placeholder] = (w, nonBlankIndices);
                }
                else
                {
                    var subChunks = mustSplit ? TextChunker.Split(windowText, maxChunkChars) : [new TextChunk(windowText, "")];
                    for (var s = 0; s < subChunks.Count; s++)
                    {
                        var sc = s == subChunks.Count - 1
                            ? subChunks[s] with { SeparatorAfter = subChunks[s].SeparatorAfter + windowSepAfter }
                            : subChunks[s];
                        chunks.Add(sc);
                        prefilledDone.Add(null);
                    }
                }
                uIdx = w.EndUnit;
                continue;
            }

            var u = aligned[uIdx];
            chunks.Add(new TextChunk(u.Text, u.SeparatorAfter));
            var trans = u.IsBlank ? TextRules.StripHidden(u.Text) : u.PreviousTranslation!;
            prefilledDone.Add([new DoneChunk(u.Text, trans, IsCut: false)]);
        }

        return (aligned, chunks, prefilledDone, editWindows);
    }

    async Task<List<string>?> TryRunEditWindowAsync(
        EditWindow window, List<int> nonBlankIndices, List<AlignedDocUnit> aligned,
        string resolvedFrom, string to, TranslationOptions effectiveOptions, QualityTier tier,
        ProviderRoute mainRoute, CancellationToken ct, Action<TokenUsage> addUsage)
    {
        var rawUnits = nonBlankIndices.Select((docIdx, k) =>
        {
            var u = aligned[docIdx];
            var nextDocIdx = k + 1 < nonBlankIndices.Count ? nonBlankIndices[k + 1] : window.EndUnit + 1;
            var sep = u.SeparatorAfter;
            for (var s = docIdx + 1; s < nextDocIdx; s++)
                sep += aligned[s].Text + aligned[s].SeparatorAfter;
            int? localBasis = u.BasisIndex is { } b ? b - window.BasisStart : null;
            return (DocIdx: docIdx, Source: u.Text, Separator: sep, Previous: u.PreviousTranslation, BasisIndex: localBasis);
        }).ToList();

        var occurringBuilder = new StringBuilder(effectiveOptions.ReferenceText);
        foreach (var u in rawUnits)
        {
            occurringBuilder.Append('\n').Append(u.Source);
            if (u.Previous is not null) occurringBuilder.Append('\n').Append(u.Previous);
        }
        foreach (var b in window.WindowBasis)
            occurringBuilder.Append('\n').Append(b.Source).Append('\n').Append(b.Translation);
        var occurring = occurringBuilder.ToString();

        if (EditTranslation.TryCodes(rawUnits.Count, occurring) is not { } codes)
            return null;
        var editUnits = rawUnits.Select((u, k) => new EditUnit(codes[k], u.Source, k < rawUnits.Count - 1 ? u.Separator : "", u.Previous, u.BasisIndex)).ToList();
        var required = editUnits.Where(u => u.Previous is null).Select(u => u.Code).ToList();
        var sourceTextForGlossary = string.Concat(editUnits.Select(u => u.Source + u.Separator));
        var firstReq = EditTranslation.BuildFirst(editUnits, resolvedFrom, to, effectiveOptions, tier, sourceTextForGlossary, occurring);

        List<EditDone> afterFirst;
        if (required.Count == 0)
        {
            // removal-only edit: skip B1 and send R4 directly
            afterFirst = editUnits.Select(u => new EditDone(u.Source, u.Separator, u.Previous!)).ToList();
        }
        else
        {
            var (b1Output, b1Usage, b1Cut) = await StreamEditBilledAsync(firstReq.System, firstReq.User, firstReq.Fence,
                effectiveOptions, tier, mainRoute, ct);
            addUsage(b1Usage);
            var b1Parsed = EditTranslation.ReadAnswer(b1Output, editUnits, required);
            var b1Outcome = EditTranslation.TryApplyFirst(b1Parsed, b1Cut, editUnits);
            if (b1Outcome.Merged is null)
                return null;
            afterFirst = b1Outcome.Merged;
        }

        var secondReq = EditTranslation.BuildSecond(firstReq.System, firstReq.Fence, window.WindowBasis, editUnits, afterFirst, to);
        var (r4Output, r4Usage, r4Cut) = await StreamEditBilledAsync(secondReq.System, secondReq.User, secondReq.Fence,
            effectiveOptions, tier, mainRoute, ct);
        addUsage(r4Usage);
        var r4Parsed = EditTranslation.ReadAnswer(r4Output, editUnits, []);
        var r4Outcome = EditTranslation.TryApplySecond(r4Parsed, r4Cut, editUnits, afterFirst, secondReq.StandingCodes);
        if (r4Outcome.Fallback || r4Outcome.Final is null)
            return null;

        var verified = new List<string>(window.EndUnit - window.StartUnit + 1);
        for (var docIdx = window.StartUnit; docIdx <= window.EndUnit; docIdx++)
            verified.Add(aligned[docIdx].IsBlank ? TextRules.StripHidden(aligned[docIdx].Text) : "");
        for (var k = 0; k < rawUnits.Count; k++)
            verified[rawUnits[k].DocIdx - window.StartUnit] = r4Outcome.Final[k].Translation;
        return verified;
    }

    async Task<(string Output, TokenUsage Usage, bool IsCut)> StreamEditBilledAsync(
        string system, string user, string fence, TranslationOptions options, QualityTier tier,
        ProviderRoute route, CancellationToken ct)
    {
        var buffer = new StringBuilder();
        TokenUsage? reported = null;
        var isCut = false;
        var promptText = system + "\n" + Prompts.ReferenceBlock(options.ReferenceText, fence) + user;
        try
        {
            await StreamSingleAsync(
                provider.SendEditPromptAsync(system, user, fence, options, tier, route, ct, u => reported = u, cut => isCut = cut),
                buffer, () => { });
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            if (reported is null && buffer.Length > 0) reported = TokenUsage.EstimatedFor(promptText, buffer.ToString());
            if (reported is not null) history.Pending.AddUsage(reported, route);
            throw;
        }
        return (buffer.ToString(), reported ?? TokenUsage.EstimatedFor(promptText, buffer.ToString()), isCut);
    }

    /// <summary>For an unfinished run that is about to leave memory: its paid parts are kept in the history.</summary>
    void SaveLeaving(LongRun run, bool drainPending = true)
    {
        // text that the user has cleared or deleted since the run started must not come back,
        // but deleting an unrelated sidebar entry must not discard this run's paid parts
        var cleared = run.ClearsAtStart != history.Clears;
        var ownEntryDeleted = run.Entry is { } entry && !history.Contains(entry);
        if (!cleared && !ownEntryDeleted) SaveUnfinished(run, run.TakeUnbilled(), drainPending);
        else history.Pending.AddUsage(run.TakeUnbilled(), run.Route);
    }

    /// <summary>Stores the finished parts of an unfinished run in an entry. A run that is kept out of the history, or has no
    /// new part for it, leaves only its cost.</summary>
    void SaveUnfinished(LongRun run, TokenUsage billed, bool drainPending = true)
    {
        // nothing to add when every finished part is in the history already
        if (!run.SavesToHistory || !run.HasUnsavedParts)
        {
            history.Pending.AddUsage(billed, run.Route);
            return;
        }
        var output = run.FinishedOutput;
        run.Entry = CommitCore(run.Text, output, run.Key.From, run.Key.To, billed, saveToHistory: true,
            route: run.Route, continued: run.Entry, parts: run.PartsIn(output), drainPending, meta: run.Meta, lineage: run.Lineage);
        run.MarkSaved();
    }

    const int DetectionPieces = 5;
    const int DetectionPieceChars = 100;

    /// <summary>What language detection gets: a short text whole, of a longer one some pieces spread evenly from its start to its end.</summary>
    static string DetectionSample(string text)
    {
        if (text.Length <= DetectionPieces * DetectionPieceChars) return text;

        // code, links, mail headers or footers in another language can stand at either end, so no single part is trusted
        var pieces = new string[DetectionPieces];
        for (var i = 0; i < DetectionPieces; i++)
        {
            var start = i * (text.Length - DetectionPieceChars) / (DetectionPieces - 1);
            if (char.IsLowSurrogate(text[start])) start++;
            // one character more than the piece, so that SafePrefix sees a surrogate pair on its edge
            var window = text.Substring(start, Math.Min(DetectionPieceChars + 1, text.Length - start));
            pieces[i] = TextRules.SafePrefix(window, DetectionPieceChars);
        }
        return string.Join('\n', pieces);
    }

    async Task<string> DetectAsync(string text, ProviderRoute mainRoute, bool onMainRoute, CancellationToken ct)
    {
        var sample = DetectionSample(text);
        if (onMainRoute) return await DetectOnMainRoute();
        var basicRoute = settings.Route(QualityTier.Basic);
        try
        {
            return await DetectBilledAsync(basicRoute, onUsage => provider.DetectAsync(sample, ct, onUsage));
        }
        catch (System.Net.Http.HttpRequestException) when (!ct.IsCancellationRequested && RoutesDiffer(mainRoute, basicRoute))
        {
            // Basic tier (e.g. a stopped local server or bad key) failed: fall back to the active route.
            return await DetectOnMainRoute();
        }

        Task<string> DetectOnMainRoute() =>
            DetectBilledAsync(mainRoute, onUsage => provider.DetectWithRouteAsync(sample, mainRoute, ct, onUsage));

        // the request is paid even when it answers nothing: it rides the run's entry
        Task<string> DetectBilledAsync(ProviderRoute route, Func<Action<TokenUsage>, Task<string>> detect) =>
            BilledAsync(detect, _ => TokenUsage.EstimatedFor(sample, ""), usage => history.Pending.AddUsage(usage, route));
    }

    /// <summary>Bills one request once, also when it fails after the provider has reported its usage.</summary>
    /// <param name="estimate">For an answer without a reported usage; null when nothing was sent.</param>
    internal static async Task<T> BilledAsync<T>(Func<Action<TokenUsage>, Task<T>> send, Func<T, TokenUsage?> estimate, Action<TokenUsage> bill)
    {
        TokenUsage? usage = null;
        try
        {
            var answer = await send(u => usage = u);
            usage ??= estimate(answer);
            return answer;
        }
        finally
        {
            if (usage is not null) bill(usage);
        }
    }

    /// <summary>Collects one stream. When it breaks off or is cancelled, what it has cost so far waits for the next entry.</summary>
    async Task<(string Output, TokenUsage Usage, bool IsCut)> StreamBilledAsync(
        Func<Action<TokenUsage>, Action<bool>, IAsyncEnumerable<string>> start, string source, ProviderRoute route,
        Action<string> onText, CancellationToken ct, PartMarks? marks = null)
    {
        var buffer = new StringBuilder();
        string Shown() => marks?.Show(buffer.ToString()) ?? buffer.ToString();
        TokenUsage? reported = null;
        var isCut = false;
        try
        {
            await StreamSingleAsync(start(u => reported = u, cut => isCut = cut), buffer, () => onText(Shown()));
            ct.ThrowIfCancellationRequested();
            // some local models end the answer at once: without an error the text, or a part of it, would silently be missing
            if (!string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(Shown()))
                throw new System.Net.Http.HttpRequestException(Loc.T(isCut ? "Errors_ProviderCutBeforeText" : "Onboarding_Sample_EmptyResponse"));
        }
        catch
        {
            if (reported is null && buffer.Length > 0) reported = TokenUsage.EstimatedFor(source, buffer.ToString());
            if (reported is not null) history.Pending.AddUsage(reported, route);
            throw;
        }
        // providers that never send a usage chunk still get an honest, labelled estimate
        return (buffer.ToString(), reported ?? TokenUsage.EstimatedFor(source, buffer.ToString()), isCut);
    }

    static async Task StreamSingleAsync(IAsyncEnumerable<string> stream, StringBuilder buffer, Action flush)
    {
        var lastFlushMs = Environment.TickCount64;
        var flushedLen = 0;
        await foreach (var delta in stream)
        {
            // the strip is per character, so nothing hidden survives even in a one-token chunk
            buffer.Append(TextRules.StripHidden(delta));
            // Coalesce model deltas: one callback per ~60ms instead of per token.
            var nowMs = Environment.TickCount64;
            if (nowMs - lastFlushMs < 60) continue;
            flush();
            flushedLen = buffer.Length;
            lastFlushMs = nowMs;
        }
        if (flushedLen == 0 || buffer.Length != flushedLen)
            flush();
    }

    static void LogFailure(string action, ProviderRoute route, Exception ex) =>
        Log.Warn($"{action} failed, model {route.Model} at {ProviderErrors.Host(route.BaseUrl)}", ex);

    /// <summary>A request with <paramref name="ownToken"/> ends only by that token: a new translation, another request of the
    /// same kind and <see cref="Cancel"/> leave it running.</summary>
    Task<T> RunExtraAsync<T>(string action, CtsSlot slot, ProviderRoute route, Func<CancellationToken, Task<T>> work,
        CancellationToken ownToken = default) =>
        TrackAsync(async () =>
        {
            using var runCts = ownToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ownToken)
                : BeginExtra(slot);
            try { return await work(runCts.Token); }
            catch (Exception ex) when (!runCts.IsCancellationRequested)
            {
                LogFailure(action, route, ex);
                throw;
            }
            finally { EndSlot(slot, runCts); }
        });

    public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
        string source, string existing, string from, string to, Action<TokenUsage>? onUsage = null, ProviderRoute? routeOverride = null,
        AlternativeRequestOptions? options = null, CancellationToken ownToken = default) =>
        RunExtraAsync("alternatives", altSlot, routeOverride ?? settings.Route(settings.Tier), ct =>
            provider.AlternativesWithOptionsAsync(source, existing, from, to, options ?? new AlternativeRequestOptions(), routeOverride, ct, onUsage), ownToken);

    public Task<List<WordInsight>> InsightsAsync(string source, string output, string from, string to,
        Action<TokenUsage>? onUsage = null, ProviderRoute? routeOverride = null, InsightRequestOptions? insightOptions = null,
        CancellationToken ownToken = default) =>
        RunExtraAsync("word insights", insightsSlot, routeOverride ?? settings.Route(settings.Tier), ct => insightOptions is not null
            ? provider.InsightsWithOptionsAsync(source, output, from, to, insightOptions, routeOverride, ct, onUsage)
            : routeOverride is not null
                ? provider.InsightsWithRouteAsync(source, output, from, to, routeOverride, ct, onUsage)
                : provider.InsightsAsync(source, output, from, to, ct, onUsage), ownToken);

    public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
        string from, string to, Action<TokenUsage>? onUsage = null, ProviderRoute? routeOverride = null, string targetSpot = "") =>
        RunExtraAsync("applying a word insight", applyInsightSlot, routeOverride ?? settings.Route(settings.Tier), ct => targetSpot.Length > 0
            ? provider.ApplyInsightAtSpotAsync(source, existing, sourceWord, currentPhrase, chosenVariant, targetSpot, from, to, routeOverride, ct, onUsage)
            : routeOverride is not null
                ? provider.ApplyInsightWithRouteAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, routeOverride, ct, onUsage)
                : provider.ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage));

    public Task<string> BackTranslateAsync(string source, string translation, string from, string to, Action<TokenUsage>? onUsage = null, ProviderRoute? routeOverride = null) =>
        RunExtraAsync("back-translation", backTranslateSlot, routeOverride ?? settings.Route(settings.Tier), ct => routeOverride is not null
            ? provider.BackTranslateWithRouteAsync(source, translation, from, to, routeOverride, ct, onUsage)
            : provider.BackTranslateAsync(source, translation, from, to, ct, onUsage));

    /// <summary>
    /// Runs beside a finished translation, so it gets its own token: a new run would cancel
    /// a translation the user started meanwhile. <paramref name="onUsage"/> also names the route that answered; it is not
    /// called when the texts need no romanisation, because then nothing is sent. A caller that does not show
    /// one side passes it empty. Each side is a request of its own, the source first: when the translation's fails or is
    /// cancelled after the source line has arrived, that line is returned alone, because it is paid for.
    /// </summary>
    public Task<(string Source, string Translation)> TransliterationAsync(
        string source, string output, string from, string to, Action<TokenUsage, ProviderRoute>? onUsage = null,
        ProviderRoute? routeOverride = null, bool useRouteOverride = false)
    {
        // a side that needs no line is blanked here, so it is neither sent nor counted in the estimate
        if (!NeedsTransliteration(source, from)) source = "";
        if (!NeedsTransliteration(output, to)) output = "";

        return RunExtraAsync("transliteration", auxSlot, routeOverride ?? settings.Route(QualityTier.Basic), async ct =>
        {
            // null as long as the Basic route is to be used; after it has failed, the other side does not try it again
            var runRoute = useRouteOverride ? routeOverride : null;

            var sourceLine = await RomaniseAsync(source, from);
            try
            {
                return (sourceLine, await RomaniseAsync(output, to));
            }
            catch (Exception ex) when (sourceLine.Length > 0)
            {
                if (!ct.IsCancellationRequested) LogFailure("transliteration", runRoute ?? settings.Route(QualityTier.Basic), ex);
                return (sourceLine, "");
            }

            async Task<string> RomaniseAsync(string text, string language)
            {
                if (text.Length == 0) return "";
                if (runRoute is null)
                {
                    // read for each side, like the provider does: the settings may change between the two requests
                    var basicRoute = settings.Route(QualityTier.Basic);
                    try
                    {
                        return await SendAsync(text, basicRoute, report => provider.TransliterationAsync(text, language, ct, report));
                    }
                    catch (System.Net.Http.HttpRequestException) when (!ct.IsCancellationRequested &&
                        routeOverride is not null && RoutesDiffer(routeOverride, basicRoute))
                    {
                        runRoute = routeOverride;
                    }
                }
                return await SendAsync(text, runRoute, report => provider.TransliterationWithRouteAsync(text, language, runRoute, ct, report));
            }

            Task<string> SendAsync(string text, ProviderRoute route, Func<Action<TokenUsage>, Task<string>> send) =>
                BilledAsync(send,
                    answer => answer.Length == 0 ? null : TokenUsage.EstimatedFor(text, answer),
                    usage => onUsage?.Invoke(usage, route));
        });
    }

    bool NeedsTransliteration(string text, string language) =>
        TextRules.NeedsRomanisation(text) &&
        (settings.TransliterationOnUiLanguage || !Languages.SameLanguageFamily(language, Loc.Instance.CurrentCode));

    /// <summary>Keeps a cancelled run's partial output instead of dropping what the user already sees.
    /// Returns null without writing a history entry when a reused prefix was shown before any new tokens arrived,
    /// so cancelling before new work does not shadow the completed basis or drop trailing reused chunks.</summary>
    public HistoryEntry? CommitCancelled(string text, string output, string from, string to, ProviderRoute route,
        HistoryRunMeta? meta = null, HistoryEntry? lineage = null)
    {
        var matchedRun = longRun?.Text == text ? longRun : null;
        if (matchedRun is not null && !matchedRun.HasUnsavedParts && output == matchedRun.FinishedOutput)
            return null;
        var parts = matchedRun?.PartsIn(output);
        if (matchedRun is not null && parts is not null &&
            lastLongRun is { IsCompleted: false } older && older != matchedRun && !older.IsReplacedBy(matchedRun.Key, text))
            SaveLeaving(older, drainPending: false); // keep history.Pending for matchedRun's own cancelled usage
        var entry = Commit(text, output, from, to, new TokenUsage(0, 0, Estimated: false), route: route,
            continued: matchedRun?.Entry, parts: parts, meta: meta ?? matchedRun?.Meta, lineage: ResolveLineage(lineage, matchedRun?.Lineage, text));
        if (matchedRun is not null)
        {
            matchedRun.Entry = entry;
            if (parts is not null)
            {
                matchedRun.MarkSaved();
                lastLongRun = matchedRun;
            }
        }
        return entry;
    }

    /// <param name="continued">The entry of the unfinished run that this one has completed.</param>
    /// <param name="parts">The finished parts of a long translation.</param>
    public HistoryEntry Commit(string text, string output, string from, string to, TokenUsage? usage = null, bool saveToHistory = true,
        ProviderRoute? route = null, HistoryEntry? continued = null, TranslationParts? parts = null,
        HistoryRunMeta? meta = null, HistoryEntry? lineage = null) =>
        CommitCore(text, output, from, to, usage, saveToHistory, route, continued, parts, drainPending: true, meta: meta, lineage: lineage);

    HistoryEntry? ResolveLineage(HistoryEntry? lineage, HistoryEntry? fallback, string text)
    {
        if (lineage is not null && history.Contains(lineage) && HistoryGrouping.AreSimilar(lineage.Source, text))
            return lineage;
        if (fallback is not null && history.Contains(fallback) && HistoryGrouping.AreSimilar(fallback.Source, text))
            return fallback;
        return lineage ?? fallback;
    }

    HistoryEntry CommitCore(string text, string output, string from, string to, TokenUsage? usage, bool saveToHistory,
        ProviderRoute? route, HistoryEntry? continued, TranslationParts? parts, bool drainPending,
        HistoryRunMeta? meta = null, HistoryEntry? lineage = null)
    {
        var actual = usage ?? TokenUsage.EstimatedFor(text, output);
        var entry = NewEntry(from, to, text, output, actual, route ?? settings.Route(settings.Tier), drainPending: saveToHistory && drainPending, parts, meta);
        if (saveToHistory) return history.Add(entry, continued, lineage);
        history.AddUnlistedCost(entry.Cost);
        return entry;
    }

    /// <summary>A speech cost that has no entry yet (a dictation before any run) rides on the next entry.</summary>
    public void AddPendingCost(double cost)
    {
        history.Pending.AddCost(cost);
        history.SavePending();
    }

    /// <summary>An extra request billed to no entry rides on the next entry with its tokens.</summary>
    public void AddPendingUsage(TokenUsage usage, ProviderRoute? route = null)
    {
        history.Pending.AddUsage(usage, route ?? settings.Route(settings.Tier));
        history.SavePending();
    }

    HistoryEntry NewEntry(string from, string to, string text, string output, TokenUsage usage, ProviderRoute route, bool drainPending, TranslationParts? parts, HistoryRunMeta? meta = null)
    {
        // the detect (and any other unplaced extra) rides the run's own tokens only when saved to History
        double extraCost = 0;
        TokenUsage total = usage;
        if (drainPending)
        {
            var (pendingUsage, pendingCost) = history.Pending.Drain();
            if (pendingUsage is { } extra)
                total = usage.AddTokens(extra);
            extraCost = pendingCost;
        }
        var cost = (Pricing.Cost(usage, route) ?? 0) + extraCost;
        return new HistoryEntry
        {
            From = from,
            To = to,
            Source = text,
            Output = output,
            OriginalOutput = output,
            Model = meta?.Model ?? "",
            PresetName = meta?.PresetName ?? "",
            Formality = meta?.Formality ?? "",
            Style = meta?.Style ?? "",
            Complexity = meta?.Complexity ?? "",
            Context = meta?.Context ?? "",
            Parts = parts,
            At = DateTime.UtcNow,
            PromptTokens = total.PromptTokens,
            CompletionTokens = total.CompletionTokens,
            UsageEstimated = total.Estimated,
            InputPricePerMTok = route.InputPricePerMTok,
            OutputPricePerMTok = route.OutputPricePerMTok,
            Cost = cost,
        };
    }

    CancellationTokenSource Begin()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource?[] toCancel;
        lock (ctsLock)
        {
            toCancel = [mainSlot.Current, altSlot.Current, insightsSlot.Current, applyInsightSlot.Current, backTranslateSlot.Current];
            mainSlot.Current = next;
        }
        Cts.SafeCancel(toCancel);
        return next;
    }

    /// <summary>A fresh token for one extra request; restarting the same extra cancels its previous one.</summary>
    CancellationTokenSource BeginExtra(CtsSlot slot)
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? prev;
        lock (ctsLock)
        {
            prev = slot.Current;
            slot.Current = next;
        }
        Cts.SafeCancel(prev);
        return next;
    }

    void EndSlot(CtsSlot slot, CancellationTokenSource current)
    {
        lock (ctsLock)
        {
            if (ReferenceEquals(slot.Current, current)) slot.Current = null;
        }
    }
}
