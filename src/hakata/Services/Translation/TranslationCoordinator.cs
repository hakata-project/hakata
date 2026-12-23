using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>A finished translation: the history entry it produced, how long the run took and what it cost.</summary>
public sealed record TranslationOutcome(HistoryEntry Entry, TimeSpan Elapsed, TokenUsage Usage, bool Truncated = false);

/// <summary>Thrown when a multi-chunk translation fails on chunk 2+, carrying the already-billed usage and partial output.</summary>
public sealed class ChunkTranslationException(
    int failedChunk,
    int totalChunks,
    string partialOutput,
    TokenUsage? billedUsage,
    Exception inner) : Exception(inner.Message, inner)
{
    public int FailedChunk { get; } = failedChunk;
    public int TotalChunks { get; } = totalChunks;
    public string PartialOutput { get; } = partialOutput;
    public TokenUsage? BilledUsage { get; } = billedUsage;
}

/// <summary>Thread-safe accumulator for unplaced token usage and costs (detect, failed chunks, speech before any saved entry) shared across coordinators.</summary>
public sealed class PendingUsageLedger
{
    readonly Lock gate = new();
    double pendingCost;
    TokenUsage? pendingUsage;

    public void AddCost(double cost)
    {
        if (cost <= 0 || double.IsNaN(cost) || double.IsInfinity(cost)) return;
        lock (gate) pendingCost += cost;
    }

    public void AddUsage(TokenUsage usage, ProviderRoute route)
    {
        var cost = Pricing.Cost(usage, route) ?? 0;
        lock (gate)
        {
            pendingUsage = pendingUsage is { } held ? held.AddTokens(usage) : usage;
            pendingCost += cost;
        }
    }

    public (TokenUsage? Usage, double Cost) Drain()
    {
        lock (gate)
        {
            var result = (pendingUsage, pendingCost);
            pendingUsage = null;
            pendingCost = 0;
            return result;
        }
    }
}

/// <summary>Owns the provider, the cancellation token of the current run, streaming coalescing and history.</summary>
public sealed class TranslationCoordinator(
    ITranslationProvider provider,
    AppSettings settings,
    History history,
    PendingUsageLedger? ledger = null) : IDisposable
{
    sealed class CtsSlot { public CancellationTokenSource? Current; }

    readonly Lock ctsLock = new();
    readonly CtsSlot mainSlot = new();
    readonly CtsSlot auxSlot = new();
    readonly CtsSlot altSlot = new();
    readonly CtsSlot insightsSlot = new();
    readonly CtsSlot applyInsightSlot = new();
    readonly CtsSlot backTranslateSlot = new();
    readonly PendingUsageLedger ledger = ledger ?? new PendingUsageLedger();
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
        CancellationTokenSource?[] snapshot;
        lock (ctsLock)
            snapshot = [mainSlot.Current, auxSlot.Current, altSlot.Current, insightsSlot.Current, applyInsightSlot.Current, backTranslateSlot.Current];
        Cts.SafeCancel(snapshot);
    }

    public void CancelInsights() => CancelSlot(insightsSlot);
    public void CancelApplyInsight() => CancelSlot(applyInsightSlot);
    public void CancelBackTranslation() => CancelSlot(backTranslateSlot);

    void CancelSlot(CtsSlot slot)
    {
        CancellationTokenSource? current;
        lock (ctsLock) current = slot.Current;
        Cts.SafeCancel(current);
    }

    public void Dispose() => Cancel();

    internal int? ChunkThreshold { get; set; }
    internal int? MaxChunkChars { get; set; }

    /// <summary>Streams the translation: <paramref name="onText"/> gets the whole text so far.</summary>
    public Task<TranslationOutcome> TranslateAsync(string text, string from, string to, QualityTier tier,
        Action<string> onText, Action<string>? onDetected = null, Action<int, int>? onProgress = null,
        Func<string, string>? resolveTarget = null, TranslationOptions? optionsOverride = null,
        bool saveToHistory = true, ProviderRoute? routeOverride = null, bool detectOnRouteOverride = false) =>
        TrackAsync(() => TranslateCore(text, from, to, tier, onText, onDetected, onProgress, resolveTarget, optionsOverride, saveToHistory, routeOverride, detectOnRouteOverride));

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
        try
        {
            var ct = runCts.Token;
            var started = DateTime.UtcNow;
            var resolvedFrom = from;
            var mainRoute = routeOverride ?? settings.Route(tier);
            if (from == "auto")
            {
                TokenUsage? detected = null;
                var detectSample = TextRules.SafePrefix(text, 4000);
                var useOverrideForDetect = detectOnRouteOverride && routeOverride is not null;
                var detectRoute = useOverrideForDetect ? routeOverride! : settings.Route(QualityTier.Basic);
                string iso;
                if (useOverrideForDetect)
                {
                    iso = await provider.DetectWithRouteAsync(detectSample, detectRoute, ct, u => detected = u);
                }
                else
                {
                    try
                    {
                        iso = await provider.DetectAsync(detectSample, ct, u => detected = u);
                    }
                    catch (System.Net.Http.HttpRequestException) when (!ct.IsCancellationRequested &&
                        RoutesDiffer(mainRoute, detectRoute))
                    {
                        // Basic tier (e.g. a stopped local server or bad key) failed: fall back to the active route.
                        detectRoute = mainRoute;
                        iso = await provider.DetectWithRouteAsync(detectSample, mainRoute, ct, u => detected = u);
                    }
                }
                // the detect request is paid even when it answers nothing: it rides the run's entry
                AddPendingUsage(detected ?? TokenUsage.EstimatedFor(detectSample, ""), detectRoute);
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
            var threshold = ChunkThreshold ?? settings.ChunkThreshold;
            var maxChunkChars = MaxChunkChars ?? TextChunker.MaxChunkCharsFor(threshold);
            var chunks = threshold > 0 && text.Length > threshold
                ? TextChunker.Split(text, maxChunkChars)
                : [new TextChunk(text, "")];

            if (chunks.Count <= 1)
            {
                var buffer = new StringBuilder();
                TokenUsage? reported = null;
                var truncated = false;
                var singleStream = routeOverride is not null
                    ? provider.TranslateWithRouteAsync(text, resolvedFrom, to, effectiveOptions, tier, routeOverride, ct, u => reported = u, cut => truncated = cut)
                    : provider.TranslateAsync(text, resolvedFrom, to, effectiveOptions, tier, ct, u => reported = u, cut => truncated = cut);
                await StreamSingleAsync(
                    singleStream,
                    buffer,
                    () => onText(buffer.ToString()));
                ct.ThrowIfCancellationRequested();

                // providers that never send a usage chunk still get an honest, labelled estimate
                var usage = reported ?? TokenUsage.EstimatedFor(text, buffer.ToString());
                var entry = Commit(text, buffer.ToString(), resolvedFrom, to, usage, saveToHistory, mainRoute);
                return new TranslationOutcome(entry, DateTime.UtcNow - started, usage, truncated);
            }

            var glued = new StringBuilder();
            var completedPrefix = "";
            TokenUsage? totalUsage = null;
            var anyTruncated = false;
            string? prevSourceTail = null;
            string? prevTranslationTail = null;

            for (var i = 0; i < chunks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke(i + 1, chunks.Count);

                var chunk = chunks[i];
                var sepBefore = i > 0 ? chunks[i - 1].SeparatorAfter : "";
                var context = new ChunkContext(i, chunks.Count, prevSourceTail, prevTranslationTail);

                var chunkBuffer = new StringBuilder();
                TokenUsage? chunkReported = null;
                var chunkTruncated = false;
                var chunkStream = routeOverride is not null
                    ? provider.TranslateChunkWithRouteAsync(chunk.Text, resolvedFrom, to, effectiveOptions, tier, context, routeOverride, ct,
                        u => chunkReported = u, cut => chunkTruncated = cut)
                    : provider.TranslateChunkAsync(chunk.Text, resolvedFrom, to, effectiveOptions, tier, context, ct,
                        u => chunkReported = u, cut => chunkTruncated = cut);
                try
                {
                    await StreamSingleAsync(
                        chunkStream,
                        chunkBuffer,
                        () => onText(TextChunker.FormatProgress(completedPrefix, chunkBuffer.ToString(), sepBefore)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (totalUsage is not null)
                        AddPendingUsage(totalUsage, mainRoute);
                    if (i > 0)
                        throw new ChunkTranslationException(i + 1, chunks.Count, completedPrefix, totalUsage, ex);
                    throw;
                }
                ct.ThrowIfCancellationRequested();

                var chunkText = chunkBuffer.ToString();
                var chunkUsage = chunkReported ?? TokenUsage.EstimatedFor(chunk.Text, chunkText);
                totalUsage = totalUsage is null ? chunkUsage : totalUsage.Add(chunkUsage);
                anyTruncated |= chunkTruncated;

                prevSourceTail = TextChunker.Tail(chunk.Text);
                prevTranslationTail = TextChunker.Tail(chunkText);
                TextChunker.AppendChunk(glued, chunkText, sepBefore);
                completedPrefix = glued.ToString();
            }

            ct.ThrowIfCancellationRequested();
            onText(completedPrefix);
            var finalUsage = totalUsage ?? TokenUsage.EstimatedFor(text, completedPrefix);
            var finalEntry = Commit(text, completedPrefix, resolvedFrom, to, finalUsage, saveToHistory, mainRoute);
            return new TranslationOutcome(finalEntry, DateTime.UtcNow - started, finalUsage, anyTruncated);
        }
        catch (Exception ex) when (ex is not SameLanguageException && !runCts.IsCancellationRequested)
        {
            LogFailure("translation", routeOverride ?? settings.Route(tier), ex);
            throw;
        }
        finally
        {
            EndSlot(mainSlot, runCts);
        }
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
    /// a translation the user started meanwhile.
    /// </summary>
    public Task<(string Source, string Translation)> TransliterationAsync(
        string source, string output, string from, string to, Action<TokenUsage>? onUsage = null,
        ProviderRoute? routeOverride = null, bool useRouteOverride = false, Action<ProviderRoute>? onRouteUsed = null) =>
        RunExtraAsync("transliteration", auxSlot, routeOverride ?? settings.Route(QualityTier.Basic), async ct =>
        {
            if (useRouteOverride && routeOverride is not null)
            {
                onRouteUsed?.Invoke(routeOverride);
                return await provider.TransliterationWithRouteAsync(source, output, from, to, routeOverride, ct, onUsage);
            }

            var basicRoute = settings.Route(QualityTier.Basic);
            try
            {
                onRouteUsed?.Invoke(basicRoute);
                return await provider.TransliterationAsync(source, output, from, to, ct, onUsage);
            }
            catch (System.Net.Http.HttpRequestException) when (!ct.IsCancellationRequested &&
                routeOverride is not null && RoutesDiffer(routeOverride, basicRoute))
            {
                onRouteUsed?.Invoke(routeOverride);
                return await provider.TransliterationWithRouteAsync(source, output, from, to, routeOverride, ct, onUsage);
            }
        });

    /// <summary>Keeps a cancelled run's partial output instead of dropping what the user already sees.</summary>
    public HistoryEntry Commit(string text, string output, string from, string to, TokenUsage? usage = null, bool saveToHistory = true, ProviderRoute? route = null)
    {
        var actual = usage ?? TokenUsage.EstimatedFor(text, output);
        var entry = NewEntry(from, to, text, output, actual, route ?? settings.Route(settings.Tier), drainPending: saveToHistory);
        if (saveToHistory)
            history.Add(entry);
        return entry;
    }

    /// <summary>A speech cost that has no entry yet (a dictation before any run) rides on the next entry.</summary>
    public void AddPendingCost(double cost) => ledger.AddCost(cost);

    /// <summary>An extra request (detect, or an extra billed to no entry) rides on the next entry with its tokens.</summary>
    public void AddPendingUsage(TokenUsage usage, ProviderRoute? route = null) =>
        ledger.AddUsage(usage, route ?? settings.Route(settings.Tier));

    HistoryEntry NewEntry(string from, string to, string text, string output, TokenUsage usage, ProviderRoute route, bool drainPending)
    {
        // the detect (and any other unplaced extra) rides the run's own tokens only when saved to History
        double extraCost = 0;
        TokenUsage total = usage;
        if (drainPending)
        {
            var (pendingUsage, pendingCost) = ledger.Drain();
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
