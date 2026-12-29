using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>A finished translation: the history entry it produced, how long the run took and what it cost.
/// <see cref="IsTooShort"/> tells that the text, or a part of a split one, came back much shorter than its source.</summary>
public sealed record TranslationOutcome(HistoryEntry Entry, TimeSpan Elapsed, TokenUsage Usage, bool Truncated = false, bool IsTooShort = false);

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
        // when the app quits, the cancelled run does not get to bill its finished chunks any more
        if (longRun is { } run) history.Pending.AddUsage(run.TakeUnbilled(), run.Route);
        history.SavePending();
    }

    internal int? ChunkThreshold { get; set; }
    internal int? MaxChunkChars { get; set; }

    public Task<string> TranslateContextAsync(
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

                var effectiveOptions = optionsOverride ?? settings.Options;
                if (effectiveOptions.ReferenceText.Length > 0)
                    effectiveOptions = effectiveOptions.WithReferenceText("");

                var (output, usage, _) = await StreamBilledAsync(
                    (onUsage, onCut) => routeOverride is not null
                        ? provider.TranslateWithRouteAsync(text, resolvedFrom, to, effectiveOptions, tier, routeOverride, ct, onUsage, onCut)
                        : provider.TranslateAsync(text, resolvedFrom, to, effectiveOptions, tier, ct, onUsage, onCut),
                    text, mainRoute, onText, ct);
                Commit(text, output, resolvedFrom, to, usage, saveToHistory: false, route: mainRoute);
                return output;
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
        bool saveToHistory = true, ProviderRoute? routeOverride = null, bool detectOnRouteOverride = false) =>
        TrackAsync(() => TranslateCore(text, from, to, tier, onText, onDetected, onProgress, resolveTarget, optionsOverride, saveToHistory, routeOverride, detectOnRouteOverride));

    /// <summary>What decides the result of a long translation. Only a run with the same key may go on from an unfinished one.</summary>
    sealed record LongRunKey(string Text, string From, string To, string Instructions, string ReferenceText, string BaseUrl, string Model, string Effort, int MaxTokens, int MaxChunkChars);

    /// <summary>A long translation. Its finished chunks are paid, so when it fails or is stopped, a repeat goes on from them.</summary>
    sealed class LongRun(LongRunKey key, string requestedFrom, ProviderRoute route, LongRun? continued)
    {
        TokenUsage unbilled = new(0, 0, Estimated: false);

        public LongRunKey Key { get; } = key;
        public string RequestedFrom { get; } = requestedFrom;
        public ProviderRoute Route { get; } = route;
        public List<(string Text, bool IsCut)> DoneChunks { get; } = [.. continued?.DoneChunks ?? []];
        /// <summary>Holds the unfinished text until the whole one replaces it.</summary>
        public HistoryEntry? Entry { get; set; } = continued?.Entry;

        public void AddChunk(string text, bool isCut, TokenUsage usage)
        {
            DoneChunks.Add((text, isCut));
            unbilled = unbilled.Add(usage);
        }

        public TokenUsage TakeUnbilled()
        {
            var usage = unbilled;
            unbilled = new(0, 0, Estimated: false);
            return usage;
        }
    }

    /// <summary>The last run, when it was a long one and has not been completed.</summary>
    LongRun? longRun;

    static bool RoutesDiffer(ProviderRoute a, ProviderRoute b) =>
        !string.Equals(a.BaseUrl, b.BaseUrl, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.Model, b.Model, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.ApiKey, b.ApiKey, StringComparison.Ordinal) ||
        !string.Equals(a.Effort, b.Effort, StringComparison.OrdinalIgnoreCase);

    async Task<TranslationOutcome> TranslateCore(string text, string from, string to, QualityTier tier,
        Action<string> onText, Action<string>? onDetected, Action<int, int>? onProgress,
        Func<string, string>? resolveTarget, TranslationOptions? optionsOverride, bool saveToHistory,
        ProviderRoute? routeOverride, bool detectOnRouteOverride)
    {
        using var runCts = Begin();
        var previous = longRun;
        longRun = null;
        try
        {
            var ct = runCts.Token;
            var started = DateTime.UtcNow;
            var resolvedFrom = from;
            var mainRoute = routeOverride ?? settings.Route(tier);
            if (from == "auto")
            {
                var iso = previous is not null && previous.RequestedFrom == from && previous.Key.Text == text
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

            var effectiveOptions = optionsOverride ?? settings.Options;
            var threshold = ChunkThreshold ?? settings.ChunkThresholdFor(mainRoute);
            var maxChunkChars = MaxChunkChars ?? TextChunker.MaxChunkCharsFor(threshold);
            var chunks = threshold > 0 && text.Length > threshold
                ? TextChunker.Split(text, maxChunkChars)
                : [new TextChunk(text, "")];

            if (chunks.Count <= 1)
            {
                var (output, usage, truncated) = await StreamBilledAsync(
                    (onUsage, onCut) => routeOverride is not null
                        ? provider.TranslateWithRouteAsync(text, resolvedFrom, to, effectiveOptions, tier, routeOverride, ct, onUsage, onCut)
                        : provider.TranslateAsync(text, resolvedFrom, to, effectiveOptions, tier, ct, onUsage, onCut),
                    text, mainRoute, onText, ct);
                var entry = Commit(text, output, resolvedFrom, to, usage, saveToHistory, mainRoute);
                return new TranslationOutcome(entry, DateTime.UtcNow - started, usage, truncated, TextRules.IsTooShort(text, output));
            }

            var key = new LongRunKey(text, resolvedFrom, to, Prompts.TranslateSystem(resolvedFrom, to, effectiveOptions, tier),
                effectiveOptions.ReferenceText, mainRoute.BaseUrl, mainRoute.Model, mainRoute.Effort, settings.MaxTokens, maxChunkChars);
            var current = longRun = new LongRun(key, from, mainRoute, previous?.Key == key ? previous : null);
            var doneChunks = current.DoneChunks;
            var glued = new StringBuilder();
            var completedPrefix = "";
            var isTooShort = false;
            string? prevSourceTail = null;
            string? prevTranslationTail = null;

            for (var i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                var sepBefore = i > 0 ? chunks[i - 1].SeparatorAfter : "";
                if (i == doneChunks.Count)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (i > 0) onText(completedPrefix); // chunks taken from the previous run are not on screen yet
                        onProgress?.Invoke(i + 1, chunks.Count);
                        var context = new ChunkContext(i, chunks.Count, prevSourceTail, prevTranslationTail);
                        var (output, usage, isCut) = await StreamBilledAsync(
                            (onUsage, onCut) => routeOverride is not null
                                ? provider.TranslateChunkWithRouteAsync(chunk.Text, resolvedFrom, to, effectiveOptions, tier, context, routeOverride, ct, onUsage, onCut)
                                : provider.TranslateChunkAsync(chunk.Text, resolvedFrom, to, effectiveOptions, tier, context, ct, onUsage, onCut),
                            chunk.Text, mainRoute, soFar => onText(TextChunker.FormatProgress(completedPrefix, soFar, sepBefore)), ct);
                        current.AddChunk(output, isCut, usage);
                    }
                    catch (Exception ex) when (i > 0 && ex is not OperationCanceledException)
                    {
                        var billed = current.TakeUnbilled();
                        if (saveToHistory) current.Entry = Commit(text, completedPrefix, resolvedFrom, to, billed, saveToHistory, mainRoute, current.Entry);
                        else history.Pending.AddUsage(billed, mainRoute);
                        throw new ChunkTranslationException(i + 1, chunks.Count, completedPrefix, billed, current.Entry, ex);
                    }
                    catch
                    {
                        history.Pending.AddUsage(current.TakeUnbilled(), mainRoute);
                        throw;
                    }
                }

                var chunkText = doneChunks[i].Text;
                isTooShort |= TextRules.IsTooShort(chunk.Text, chunkText);
                prevSourceTail = TextChunker.Tail(chunk.Text);
                prevTranslationTail = TextChunker.Tail(chunkText);
                TextChunker.AppendChunk(glued, chunkText, sepBefore);
                completedPrefix = glued.ToString();
            }

            onText(completedPrefix);
            longRun = null;
            var totalUsage = current.TakeUnbilled();
            var finalEntry = Commit(text, completedPrefix, resolvedFrom, to, totalUsage, saveToHistory, mainRoute, current.Entry);
            return new TranslationOutcome(finalEntry, DateTime.UtcNow - started, totalUsage, doneChunks.Exists(c => c.IsCut), isTooShort);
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
        Action<string> onText, CancellationToken ct)
    {
        var buffer = new StringBuilder();
        TokenUsage? reported = null;
        var isCut = false;
        try
        {
            await StreamSingleAsync(start(u => reported = u, cut => isCut = cut), buffer, () => onText(buffer.ToString()));
            ct.ThrowIfCancellationRequested();
            // some local models end the answer at once: without an error the text, or a part of it, would silently be missing
            if (!string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(buffer.ToString()))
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
    /// Its cost is waiting among the pending ones already.</summary>
    public HistoryEntry CommitCancelled(string text, string output, string from, string to, ProviderRoute route)
    {
        var entry = Commit(text, output, from, to, new TokenUsage(0, 0, Estimated: false), route: route, continued: longRun?.Entry);
        if (longRun is not null) longRun.Entry = entry;
        return entry;
    }

    /// <param name="continued">The entry of the unfinished run that this one has completed.</param>
    public HistoryEntry Commit(string text, string output, string from, string to, TokenUsage? usage = null, bool saveToHistory = true,
        ProviderRoute? route = null, HistoryEntry? continued = null)
    {
        var actual = usage ?? TokenUsage.EstimatedFor(text, output);
        var entry = NewEntry(from, to, text, output, actual, route ?? settings.Route(settings.Tier), drainPending: saveToHistory);
        if (saveToHistory) history.Add(entry, continued);
        else history.AddUnlistedCost(entry.Cost);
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

    HistoryEntry NewEntry(string from, string to, string text, string output, TokenUsage usage, ProviderRoute route, bool drainPending)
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
