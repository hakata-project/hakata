using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

public interface ITranslationProvider
{
    IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, CancellationToken ct, Action<TokenUsage>? onUsage = null,
        Action<bool>? onCut = null);

    IAsyncEnumerable<string> TranslateWithRouteAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateAsync(text, from, to, options, tier, ct, onUsage, onCut);

    IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ChunkContext context, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateAsync(text, from, to, options, tier, ct, onUsage, onCut);

    IAsyncEnumerable<string> TranslateChunkWithRouteAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ChunkContext context, ProviderRoute routeOverride, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateChunkAsync(text, from, to, options, tier, context, ct, onUsage, onCut);

    Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        DetectAsync(text, ct, onUsage);
    Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<(string Description, List<Alternative> Items)> AlternativesWithRouteAsync(string text, string existing, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        AlternativesAsync(text, existing, from, to, ct, onUsage);
    Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<List<WordInsight>> InsightsWithRouteAsync(string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        InsightsAsync(text, translation, from, to, ct, onUsage);
    Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> ApplyInsightWithRouteAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage);

    /// <summary>Latin-letter spellings of both sides; empty side means it needs none.</summary>
    Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<(string Source, string Translation)> TransliterationWithRouteAsync(string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        TransliterationAsync(text, translation, from, to, ct, onUsage);

    /// <summary>Translates an existing translation back into the source language to verify meaning.</summary>
    Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> BackTranslateWithRouteAsync(string source, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        BackTranslateAsync(source, translation, from, to, ct, onUsage);
}

public interface ISpeechProvider
{
    Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null);
    Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct);
}

public interface IModelCatalog
{
    Task<List<ModelListing>> ListModelCatalogAsync(ProviderRoute route, CancellationToken ct = default);
}

/// <summary>Streams from any OpenAI-compatible chat completions endpoint.
/// The model catalog lives in <see cref="CatalogApi"/>, the speech routes in the speech half of the same class.</summary>
public sealed partial class OpenAiCompatibleProvider(HttpClient http, AppSettings settings) : ITranslationProvider, ISpeechProvider, IModelCatalog
{
    /// <summary>Continuations one translation may ask for before the text is taken as it stands.</summary>
    const int Continuations = 3;

    /// <summary>Characters one translation may collect before the stream is taken as cut: a hostile or
    /// looping endpoint then costs a request, not the process.</summary>
    const int MaxTranslation = 2_000_000;

    /// <summary>Per-read idle deadline on the SSE stream (default <see cref="ProviderHttp.StreamIdle"/>):
    /// a provider that stops sending mid-stream is cut after this long instead of hanging the run.
    /// Settable so tests can shorten it.</summary>
    internal TimeSpan StreamIdleTimeout { get; set; } = ProviderHttp.StreamIdle;

    /// <summary>Aggregate wall-clock deadline for one SSE stream (default <see cref="ProviderHttp.StreamDeadline"/>):
    /// caps a drip-fed stream that keeps resetting the per-read idle timer. Settable so tests can shorten it.</summary>
    internal TimeSpan StreamDeadline { get; set; } = ProviderHttp.StreamDeadline;

    public IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateCoreAsync(text, from, to, options, tier, context: null, routeOverride: null, ct, onUsage, onCut);

    public IAsyncEnumerable<string> TranslateWithRouteAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateCoreAsync(text, from, to, options, tier, context: null, routeOverride, ct, onUsage, onCut);

    public IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ChunkContext context, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateCoreAsync(text, from, to, options, tier, context, routeOverride: null, ct, onUsage, onCut);

    public IAsyncEnumerable<string> TranslateChunkWithRouteAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ChunkContext context, ProviderRoute routeOverride, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        TranslateCoreAsync(text, from, to, options, tier, context, routeOverride, ct, onUsage, onCut);

    async IAsyncEnumerable<string> TranslateCoreAsync(string text, string from, string to,
        TranslationOptions options, QualityTier tier, ChunkContext? context, ProviderRoute? routeOverride,
        [EnumeratorCancellation] CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
    {
        // the tier decides which provider and model answer (unless a dedicated route override is supplied);
        // the fence is a per-run nonce so a source text that itself carries the closing tag cannot close the fence and speak as instructions
        var fence = NewFence();
        var system = Prompts.TranslateSystem(from, to, options, tier, fence);
        var route = routeOverride ?? settings.Route(tier);
        var usage = SumUsage(onUsage);
        var soFar = new StringBuilder();
        var cut = false;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var before = soFar.Length;
                cut = false;
                var user = attempt == 0
                    ? (context is null
                        ? Prompts.SourceRecord(text, to, fence)
                        : Prompts.ChunkUser(text, to, context, fence))
                    : Prompts.ContinuationUser(text, soFar.ToString(), to, fence);
                await foreach (var delta in StreamAsync(route, system, user, ConfiguredTemperature, ct, usage, c => cut = c))
                {
                    soFar.Append(delta);
                    if (soFar.Length > MaxTranslation) { cut = true; yield break; }
                    yield return delta;
                }
                // a stream the provider ended mid-sentence (dropped connection, exhausted output budget) is
                // asked for the rest; a continuation that adds nothing means there was nothing left to add
                if (!cut || attempt == Continuations || soFar.Length == before) yield break;
            }
        }
        finally
        {
            // exactly one signal per run, whatever way it ends: was the last stream cut short?
            onCut?.Invoke(cut);
        }
    }

    /// <summary>A per-run fence nonce: a source text that itself carries the closing tag cannot close
    /// the fence and speak as instructions.</summary>
    static string NewFence() => "source_text-" + Guid.NewGuid().ToString("n")[..6];

    /// <summary>Adds up the usage of every request of one run: a continuation is billed on its own.</summary>
    static Action<TokenUsage>? SumUsage(Action<TokenUsage>? onUsage)
    {
        if (onUsage is null) return null;
        var total = new TokenUsage(0, 0, false);
        return u => onUsage(total = total.Add(u));
    }

    Task<string> CompleteFencedAsync(QualityTier tier, Func<string, string> systemForFence, string userText,
        double temperature, CancellationToken ct, Action<TokenUsage>? onUsage) =>
        CompleteFencedWithRouteAsync(settings.Route(tier), systemForFence, userText, temperature, ct, onUsage);

    Task<string> CompleteFencedWithRouteAsync(ProviderRoute route, Func<string, string> systemForFence, string userText,
        double temperature, CancellationToken ct, Action<TokenUsage>? onUsage)
    {
        var fence = NewFence();
        return CompleteAsync(route, systemForFence(fence),
            Prompts.FencedUserText(userText, fence), temperature, ct, onUsage);
    }

    /// <summary>Detection is a one-line job ahead of the run: it stays on the cheap Basic route unless overridden.</summary>
    public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        DetectWithRouteAsync(text, settings.Route(QualityTier.Basic), ct, onUsage);

    public async Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var fence = NewFence();
        var raw = await CompleteAsync(routeOverride, Prompts.DetectSystem(fence),
            Prompts.FencedUserText(Prompts.UserText(text), fence), 0, ct, onUsage);
        if (Jsons.TryGet(raw, "iso") is { Length: > 0 } iso) return NormalizeDetectedIso(iso);
        return "auto";
    }

    internal static string NormalizeDetectedIso(string rawIso)
    {
        var code = rawIso.Trim().ToLowerInvariant().Replace('-', '_');
        if (code is "" or "auto" or "unknown" or "und" or "none" or "n/a")
            return "auto";
        if (code is "iw") return "he";
        if (code is "in") return "id";
        if (code is "ji") return "yi";
        if (code is "cmn") return "zh";
        if (code is "zh_hans" or "zh_chs") return "zh_cn";
        if (code is "zh_hant" or "zh_cht") return "zh_tw";
        if (Languages.NameOf(code) != code) return code;
        var sep = code.IndexOf('_');
        if (sep > 0 && Languages.NameOf(code[..sep]) != code[..sep])
            return code[..sep];
        return code;
    }

    /// <summary>Alternatives for the translation on screen, so they come from the tier that produced it.</summary>
    public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
        string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        AlternativesWithRouteAsync(text, existing, from, to, settings.Route(settings.Tier), ct, onUsage);

    public async Task<(string Description, List<Alternative> Items)> AlternativesWithRouteAsync(
        string text, string existing, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var raw = await CompleteFencedWithRouteAsync(routeOverride,
            fence => Prompts.AlternativesSystem(from, to, settings.Options.AlternativesCount, fence),
            Prompts.UserText(text, existing), 0.7, ct, onUsage);
        if (Jsons.TryParse(raw) is not { } root) return ("", []);
        var items = new List<Alternative>();
        foreach (var el in Jsons.Elements(root, "alternatives"))
        {
            var alt = new Alternative
            {
                Text = Jsons.Str(el, "text"),
                Explanation = Jsons.Str(el, "explanation"),
            };
            if (alt.Text.Length > 0) items.Add(alt);
        }
        return (Jsons.Str(root, "original_description"), items);
    }

    /// <summary>Insights read the translation on screen, on the same route that wrote it.</summary>
    public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        InsightsWithRouteAsync(text, translation, from, to, settings.Route(settings.Tier), ct, onUsage);

    public async Task<List<WordInsight>> InsightsWithRouteAsync(string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var raw = await CompleteFencedWithRouteAsync(routeOverride,
            fence => Prompts.InsightsSystem(from, to, fence),
            Prompts.UserText(text, translation), 0.35, ct, onUsage);
        if (Jsons.TryParse(raw) is not { } root) return [];
        var list = new List<WordInsight>();
        foreach (var el in Jsons.Elements(root, "insights"))
        {
            var insight = new WordInsight { Word = Jsons.Str(el, "word"), Current = Jsons.Str(el, "current"), Kind = Jsons.Str(el, "kind") };
            foreach (var a in Jsons.Elements(el, "alternatives"))
                insight.Alternatives.Add(new Alternative { Text = Jsons.Str(a, "text"), Explanation = Jsons.Str(a, "explanation") });
            if (insight.Word.Length > 0 && insight.Alternatives.Count > 0) list.Add(insight);
        }
        return list;
    }

    public Task<string> ApplyInsightAsync(
        string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
        string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        ApplyInsightWithRouteAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, settings.Route(settings.Tier), ct, onUsage);

    public async Task<string> ApplyInsightWithRouteAsync(
        string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
        string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var raw = await CompleteFencedWithRouteAsync(routeOverride,
            fence => Prompts.ApplyInsightSystem(from, to, fence),
            Prompts.ApplyInsightUserText(source, existing, sourceWord, currentPhrase, chosenVariant),
            ConfiguredTemperature, ct, onUsage);
        return Jsons.TryGet(raw, "translation") ?? "";
    }

    public Task<(string Source, string Translation)> TransliterationAsync(
        string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        TransliterationWithRouteAsync(text, translation, from, to, settings.Route(QualityTier.Basic), ct, onUsage);

    public async Task<(string Source, string Translation)> TransliterationWithRouteAsync(
        string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        // Latin text has nothing to romanise: skip the round trip entirely
        if (!TextRules.NeedsRomanisation(text) && !TextRules.NeedsRomanisation(translation)) return ("", "");
        var fence = NewFence();
        var raw = await CompleteAsync(routeOverride, Prompts.TransliterationSystem(from, to, fence),
            Prompts.FencedUserText(Prompts.UserText(text, translation), fence), 0, ct, onUsage);
        if (Jsons.TryParse(raw) is not { } root) return ("", "");
        return (Jsons.Str(root, "source"), Jsons.Str(root, "translation"));
    }

    /// <summary>Back-translates the current translation into the source language on the active tier.</summary>
    public Task<string> BackTranslateAsync(
        string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        BackTranslateWithRouteAsync(source, translation, from, to, settings.Route(settings.Tier), ct, onUsage);

    public async Task<string> BackTranslateWithRouteAsync(
        string source, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var raw = await CompleteFencedWithRouteAsync(routeOverride,
            fence => Prompts.BackTranslateSystem(from, to, fence),
            Prompts.UserText(source, translation),
            Math.Min(ConfiguredTemperature, 0.2), ct, onUsage);
        var parsed = Jsons.TryGet(raw, "back_translation");
        return TextRules.StripHidden(parsed ?? "");
    }

    // ---- transport -------------------------------------------------------

    async IAsyncEnumerable<string> StreamAsync(ProviderRoute route, string system, string user, double temperature,
        [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
    {
        using var res = await SendPayloadAsync(route, system, user, temperature, stream: true, ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StreamDeadline);

        var finish = "";
        var done = false;
        TokenUsage? lastUsage = null;
        var requestUri = res.RequestMessage?.RequestUri;
        Stream stream;
        try
        {
            stream = await res.Content.ReadAsStreamAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var timeoutEx = new HttpRequestException(Loc.T("Errors_ProviderStreamDeadline", StreamDeadline.TotalSeconds));
            ProviderHttp.AttachRequestUrl(timeoutEx, requestUri);
            throw timeoutEx;
        }
        catch (HttpRequestException ex)
        {
            ProviderHttp.AttachRequestUrl(ex, requestUri);
            throw;
        }
        await using var ownedStream = stream;
        using var reader = new StreamReader(ownedStream, Encoding.UTF8);
        var lines = ProviderHttp.ReadLines(reader, ProviderHttp.MaxSseLine, deadline.Token, StreamIdleTimeout).GetAsyncEnumerator(deadline.Token);
        try
        {
            while (true)
            {
                bool hasNext;
                try { hasNext = await lines.MoveNextAsync(); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var timeoutEx = new HttpRequestException(Loc.T("Errors_ProviderStreamDeadline", StreamDeadline.TotalSeconds));
                    ProviderHttp.AttachRequestUrl(timeoutEx, requestUri);
                    throw timeoutEx;
                }
                catch (HttpRequestException ex)
                {
                    ProviderHttp.AttachRequestUrl(ex, requestUri);
                    throw;
                }
                if (!hasNext) break;
                var maybe = lines.Current;
                // an overlong line means a broken or hostile endpoint: the stream is taken as cut
                if (maybe is not { } line) { onCut?.Invoke(true); yield break; }
                // the last chunk carries the billing counters, but can also carry text - parse both in one JSON pass;
                // providers like Gemini emit cumulative usage on every chunk, so keep only the latest snapshot per stream
                var parsed = SseParser.ParseLine(line);
                if (parsed.Usage is { } usage) lastUsage = usage;
                if (parsed.Error is { Length: > 0 } err)
                {
                    var errEx = new HttpRequestException(err);
                    ProviderHttp.AttachRequestUrl(errEx, requestUri);
                    throw errEx;
                }
                if (parsed.IsDone) { done = true; break; } // [DONE] is terminal: what follows is not part of the answer
                if (parsed.Delta is { Length: > 0 } delta) yield return delta;
                if (parsed.FinishReason is { Length: > 0 } reason)
                {
                    finish = reason;
                    if (string.Equals(reason, "error", StringComparison.OrdinalIgnoreCase))
                    {
                        var reasonEx = new HttpRequestException(ProviderHttp.Describe(
                            line.StartsWith("data:", StringComparison.Ordinal) ? line[5..].Trim() : line));
                        ProviderHttp.AttachRequestUrl(reasonEx, requestUri);
                        throw reasonEx;
                    }
                }
            }
        }
        finally
        {
            if (lastUsage is { } finalUsage) onUsage?.Invoke(finalUsage);
            await lines.DisposeAsync();
        }
        onCut?.Invoke(SseParser.StreamWasCut(done, finish));
    }

    async Task<string> CompleteAsync(ProviderRoute route, string system, string user, double temperature,
        CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        using var res = await SendPayloadAsync(route, system, user, temperature, stream: false, ct);
        var requestUri = res.RequestMessage?.RequestUri;
        string body;
        try
        {
            body = await ProviderHttp.ReadTextCappedAsync(res.Content, ProviderHttp.MaxBody, ct);
        }
        catch (HttpRequestException ex)
        {
            ProviderHttp.AttachRequestUrl(ex, requestUri);
            throw;
        }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            // a body that is no JSON at all is an error, not the translation text
            var parseEx = new HttpRequestException(ProviderHttp.Describe(body));
            ProviderHttp.AttachRequestUrl(parseEx, requestUri);
            throw parseEx;
        }
        using (doc)
        {
            var root = doc.RootElement;
            // a 200 body that parses but carries no answer (an {"error":{...}} envelope, or a non-object/null shape)
            // is an error like any other failure, never the raw body shown and billed as the translation
            if (!Jsons.TryProp(root, "choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0 ||
                !Jsons.TryProp(choices[0], "message", out var message) ||
                !Jsons.TryProp(message, "content", out var raw) || raw.ValueKind != JsonValueKind.String)
            {
                var shapeEx = new HttpRequestException(ProviderHttp.Describe(body));
                ProviderHttp.AttachRequestUrl(shapeEx, requestUri);
                throw shapeEx;
            }
            var content = TextRules.StripHidden(raw.GetString() ?? "");
            // the billing counters ride along when the provider sends them; otherwise estimate, like a stream
            if (onUsage is not null &&
                Jsons.TryProp(root, "usage", out var u) && u.ValueKind == JsonValueKind.Object &&
                u.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var prompt) &&
                u.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var completion))
            {
                // the provider's own bill, when it states one beside the counters
                onUsage(new TokenUsage(prompt, completion, Estimated: false, ReportedCost: Jsons.ReportedCost(root)));
            }
            // the estimate covers the system prompt too: it is sent and billed like the user text
            else onUsage?.Invoke(TokenUsage.EstimatedFor(system + "\n" + user, content));
            return content;
        }
    }

    double ConfiguredTemperature => AppSettings.ClampTemperature(settings.Temperature);

    Task<HttpResponseMessage> SendPayloadAsync(ProviderRoute route, string system, string user, double temperature, bool stream, CancellationToken ct)
    {
        // reasoning models reject a custom temperature, so an effort request leaves it at the provider default
        var wantsEffort = route.Effort.Length > 0;
        var payload = new
        {
            model = route.Model,
            stream,
            temperature = wantsEffort ? (double?)null : temperature,
            max_tokens = settings.MaxTokens > 0 ? settings.MaxTokens : (int?)null,
            reasoning_effort = wantsEffort ? route.Effort : null,
            // ask for the final usage chunk; servers that do not know the knob ignore it
            stream_options = stream ? new { include_usage = true } : null,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user },
            },
        };
        return ProviderHttp.PostJsonOkAsync(http, ProviderUrls.Endpoint(route.BaseUrl), payload, route.ApiKey, ct, settings.CustomHeaders);
    }
}
