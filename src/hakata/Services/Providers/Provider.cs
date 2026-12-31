using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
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

    /// <summary>True when this provider supports single-turn post-edit prompts (<see cref="SendEditPromptAsync"/>).</summary>
    bool SupportsEditPrompts => false;

    /// <summary>Streams a single-turn post-edit prompt (B1 or R4) with no continuation retry.</summary>
    IAsyncEnumerable<string> SendEditPromptAsync(string system, string user, string fence,
        TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
        throw new NotSupportedException("This provider does not support edit prompts.");

    Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        DetectAsync(text, ct, onUsage);
    Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<(string Description, List<Alternative> Items)> AlternativesWithRouteAsync(string text, string existing, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        AlternativesAsync(text, existing, from, to, ct, onUsage);
    Task<(string Description, List<Alternative> Items)> AlternativesWithOptionsAsync(string text, string existing, string from, string to, AlternativeRequestOptions options, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        routeOverride is not null
            ? AlternativesWithRouteAsync(text, existing, from, to, routeOverride, ct, onUsage)
            : AlternativesAsync(text, existing, from, to, ct, onUsage);
    Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<List<WordInsight>> InsightsWithRouteAsync(string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        InsightsAsync(text, translation, from, to, ct, onUsage);
    Task<List<WordInsight>> InsightsWithOptionsAsync(string text, string translation, string from, string to, InsightRequestOptions options, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        routeOverride is not null
            ? InsightsWithRouteAsync(text, translation, from, to, routeOverride, ct, onUsage)
            : InsightsAsync(text, translation, from, to, ct, onUsage);
    Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> ApplyInsightWithRouteAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage);
    /// <summary>Same, but <paramref name="targetSpot"/> marks which of several identical words to replace.</summary>
    Task<string> ApplyInsightAtSpotAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string targetSpot, string from, string to, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        routeOverride is not null
            ? ApplyInsightWithRouteAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, routeOverride, ct, onUsage)
            : ApplyInsightAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, ct, onUsage);

    /// <summary>The Latin-letter spelling of one text; empty when it needs none or the answer is unreadable.</summary>
    Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null);
    Task<string> TransliterationWithRouteAsync(string text, string language, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        TransliterationAsync(text, language, ct, onUsage);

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

    /// <summary>How a JSON answer is requested, the strictest way first. No single one works everywhere: LM Studio takes
    /// a schema but not a plain JSON object, DeepSeek the other way round, and some endpoints take neither.</summary>
    enum JsonRequest { Schema, JsonObject, PromptOnly }

    /// <summary>What each endpoint and model accepted, so that a refused format is not sent every time.</summary>
    readonly ConcurrentDictionary<(string BaseUrl, string Model), JsonRequest> acceptedJsonRequests = new();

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

    public bool SupportsEditPrompts => true;

    public async IAsyncEnumerable<string> SendEditPromptAsync(string system, string user, string fence,
        TranslationOptions options, QualityTier tier, ProviderRoute routeOverride,
        [EnumeratorCancellation] CancellationToken ct,
        Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
    {
        var reference = Prompts.ReferenceBlock(options.ReferenceText, fence);
        var temperature = options.TemperatureOverride ?? ConfiguredTemperature;
        var receivedChars = 0;
        var cut = false;
        try
        {
            await foreach (var delta in StreamAsync(routeOverride, system, reference + user, temperature, ct, onUsage, c => cut = c, options.MaxTokensOverride))
            {
                receivedChars += delta.Length;
                if (receivedChars > MaxTranslation) { cut = true; yield break; }
                yield return delta;
            }
        }
        finally
        {
            onCut?.Invoke(cut);
        }
    }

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
        var system = Prompts.TranslateSystem(from, to, options, tier, fence, text);
        var route = routeOverride ?? settings.Route(tier);
        var reference = Prompts.ReferenceBlock(options.ReferenceText, fence);
        var temperature = options.TemperatureOverride ?? ConfiguredTemperature;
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
                await foreach (var delta in StreamAsync(route, system, reference + user, temperature, ct, usage, c => cut = c, options.MaxTokensOverride))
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

    /// <summary>Adds up the usage of every request of one run: a continuation and a repeat in another JSON format are billed on their own.</summary>
    static Action<TokenUsage>? SumUsage(Action<TokenUsage>? onUsage)
    {
        if (onUsage is null) return null;
        var total = new TokenUsage(0, 0, false);
        return u => onUsage(total = total.Add(u));
    }

    Task<string> CompleteFencedWithRouteAsync(ProviderRoute route, Func<string, string> systemForFence, string userText,
        object schema, double temperature, CancellationToken ct, Action<TokenUsage>? onUsage, string referenceText = "")
    {
        var fence = NewFence();
        var prefix = Prompts.ReferenceBlock(referenceText, fence);
        return CompleteAsync(route, systemForFence(fence),
            prefix + Prompts.FencedUserText(userText, fence), schema, temperature, ct, onUsage);
    }

    /// <summary>Detection is a one-line job ahead of the run: it stays on the cheap Basic route unless overridden.</summary>
    public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        DetectWithRouteAsync(text, settings.Route(QualityTier.Basic), ct, onUsage);

    public async Task<string> DetectWithRouteAsync(string text, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var fence = NewFence();
        var raw = await CompleteAsync(routeOverride, Prompts.DetectSystem(fence),
            Prompts.FencedUserText(Prompts.UserText(text), fence), AnswerSchemas.Detection, 0, ct, onUsage);
        if (Jsons.TryGet(raw, "iso") is { Length: > 0 } iso) return NormalizeDetectedIso(iso);
        WarnUnreadable("language detection", routeOverride);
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
        return Languages.CanonicalIso(code) ?? code;
    }

    /// <summary>Alternatives for the translation on screen, so they come from the tier that produced it.</summary>
    public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
        string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        AlternativesWithOptionsAsync(text, existing, from, to, BuildDefaultAlternativeOptions(from, to), routeOverride: null, ct, onUsage);

    public Task<(string Description, List<Alternative> Items)> AlternativesWithRouteAsync(
        string text, string existing, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        AlternativesWithOptionsAsync(text, existing, from, to, BuildDefaultAlternativeOptions(from, to), routeOverride, ct, onUsage);

    public async Task<(string Description, List<Alternative> Items)> AlternativesWithOptionsAsync(
        string text, string existing, string from, string to, AlternativeRequestOptions options, ProviderRoute? routeOverride,
        CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var route = routeOverride ?? settings.Route(settings.Tier);
        var raw = await CompleteFencedWithRouteAsync(route,
            fence => Prompts.AlternativesSystem(from, to, settings.Options.AlternativesCount, fence, options.ExplanationLanguage),
            Prompts.AlternativesUserText(text, existing, options.ExcludeTexts), AnswerSchemas.Alternatives, 0.7, ct, onUsage);
        if (Jsons.TryParse(raw) is not { } root)
        {
            WarnUnreadable("alternatives", route);
            return ("", []);
        }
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
        InsightsWithOptionsAsync(text, translation, from, to, BuildDefaultInsightOptions(from, to), routeOverride: null, ct, onUsage);

    public Task<List<WordInsight>> InsightsWithRouteAsync(string text, string translation, string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        InsightsWithOptionsAsync(text, translation, from, to, BuildDefaultInsightOptions(from, to), routeOverride, ct, onUsage);

    public async Task<List<WordInsight>> InsightsWithOptionsAsync(
        string text, string translation, string from, string to,
        InsightRequestOptions options, ProviderRoute? routeOverride,
        CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var route = routeOverride ?? settings.Route(settings.Tier);
        var opts = options ?? BuildDefaultInsightOptions(from, to);
        var raw = await CompleteFencedWithRouteAsync(route,
            fence => Prompts.InsightsSystem(from, to, opts, fence),
            Prompts.InsightsUserText(text, translation, opts.FocusPhrase, opts.FocusIsFromOutput, opts.ExcludeVariants, opts.FocusSourceWord),
            AnswerSchemas.Insights, 0.35, ct, onUsage, referenceText: opts.ReferenceText ?? "");
        if (Jsons.TryParse(raw) is not { } root)
        {
            WarnUnreadable("word insights", route);
            return [];
        }
        HashSet<string>? excluded = null;
        if (opts.ExcludeVariants is { Count: > 0 })
        {
            excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in opts.ExcludeVariants)
                if (!string.IsNullOrWhiteSpace(v)) excluded.Add(v.Trim());
        }
        var list = new List<WordInsight>();
        foreach (var el in Jsons.Elements(root, "insights"))
        {
            var word = Jsons.Str(el, "word").Trim();
            var current = Jsons.Str(el, "current").Trim();
            var insight = new WordInsight
            {
                Word = word,
                Current = current,
                Original = current,
                Kind = Jsons.Str(el, "kind").Trim(),
                Note = Jsons.Str(el, "note").Trim(),
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (current.Length > 0) seen.Add(current);
            foreach (var a in Jsons.Elements(el, "alternatives"))
            {
                var altText = Jsons.Str(a, "text").Trim();
                if (altText.Length == 0) continue;
                if (!seen.Add(altText)) continue;
                if (excluded is not null && excluded.Contains(altText)) continue;
                insight.Alternatives.Add(new Alternative { Text = altText, Explanation = Jsons.Str(a, "explanation").Trim() });
            }
            if (insight.Word.Length > 0 && insight.Alternatives.Count > 0) list.Add(insight);
        }
        if (!string.IsNullOrWhiteSpace(opts.FocusPhrase) && list.Count > 1)
            return [SelectBestFocusedInsight(list, opts.FocusPhrase.Trim(), opts.FocusIsFromOutput)];
        return list;
    }

    static WordInsight SelectBestFocusedInsight(List<WordInsight> candidates, string focus, bool fromOutput)
    {
        WordInsight best = candidates[0];
        var bestScore = int.MinValue;
        foreach (var item in candidates)
        {
            var primary = (fromOutput ? item.Current : item.Word).Trim();
            var secondary = (fromOutput ? item.Word : item.Current).Trim();
            var score = ScoreFocusMatch(primary, focus) * 10 + ScoreFocusMatch(secondary, focus);
            if (score > bestScore)
            {
                bestScore = score;
                best = item;
            }
        }
        return best;
    }

    static int ScoreFocusMatch(string candidate, string focus)
    {
        if (candidate.Length == 0 || focus.Length == 0) return 0;
        if (string.Equals(candidate, focus, StringComparison.OrdinalIgnoreCase))
            return 10_000 + candidate.Length;
        if (candidate.Contains(focus, StringComparison.OrdinalIgnoreCase))
            return 5_000 - Math.Abs(candidate.Length - focus.Length);
        if (focus.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            return 1_000 + candidate.Length;
        return 0;
    }

    AlternativeRequestOptions BuildDefaultAlternativeOptions(string from, string to) => new(
        Prompts.ResolveInsightExplanationLanguage(settings.InsightsExplanationLanguage, from, to, Loc.Instance.CurrentCode));

    InsightRequestOptions BuildDefaultInsightOptions(string from, string to) => new(
        MaxWords: settings.InsightsMaxWords,
        VariantsPerWord: settings.InsightsVariantsPerWord,
        ExplanationLanguage: Prompts.ResolveInsightExplanationLanguage(settings.InsightsExplanationLanguage, from, to, Loc.Instance.CurrentCode),
        StyleContext: Prompts.FormatInsightStyleContext(settings.Options));

    public Task<string> ApplyInsightAsync(
        string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
        string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        ApplyInsightWithRouteAsync(source, existing, sourceWord, currentPhrase, chosenVariant, from, to, settings.Route(settings.Tier), ct, onUsage);

    public Task<string> ApplyInsightWithRouteAsync(
        string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
        string from, string to, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        ApplyInsightAtSpotAsync(source, existing, sourceWord, currentPhrase, chosenVariant, targetSpot: "", from, to, routeOverride, ct, onUsage);

    public async Task<string> ApplyInsightAtSpotAsync(
        string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string targetSpot,
        string from, string to, ProviderRoute? routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var route = routeOverride ?? settings.Route(settings.Tier);
        var raw = await CompleteFencedWithRouteAsync(route,
            fence => Prompts.ApplyInsightSystem(from, to, fence, hasTargetSpot: targetSpot.Length > 0),
            Prompts.ApplyInsightUserText(source, existing, sourceWord, currentPhrase, chosenVariant, targetSpot),
            AnswerSchemas.AppliedInsight, ConfiguredTemperature, ct, onUsage);
        var translation = Jsons.TryGet(raw, "translation");
        if (translation is null) WarnUnreadable("applying a word insight", route);
        return translation ?? "";
    }

    public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
        TransliterationWithRouteAsync(text, language, settings.Route(QualityTier.Basic), ct, onUsage);

    public async Task<string> TransliterationWithRouteAsync(
        string text, string language, ProviderRoute routeOverride, CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        // Latin text has nothing to romanise: skip the round trip entirely
        if (!TextRules.NeedsRomanisation(text)) return "";
        var raw = await CompleteFencedWithRouteAsync(routeOverride,
            fence => Prompts.RomanisationSystem(language, fence),
            text, AnswerSchemas.Romanisation, 0, ct, onUsage);
        var romanised = Jsons.TryGet(raw, "romanised");
        if (romanised is null) WarnUnreadable("transliteration", routeOverride);
        return romanised ?? "";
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
            Prompts.BackTranslateUserText(source, translation, from),
            AnswerSchemas.BackTranslation, Math.Min(ConfiguredTemperature, 0.2), ct, onUsage);
        var parsed = Jsons.TryGet(raw, "back_translation");
        if (parsed is null) WarnUnreadable("back-translation", routeOverride);
        return TextRules.StripHidden(parsed ?? "");
    }

    /// <summary>The caller only gets an empty result, so without this line the reason would be lost.</summary>
    static void WarnUnreadable(string feature, ProviderRoute route) =>
        Log.Warn($"{feature}: the answer of {route.Model} is not the requested JSON");

    // ---- transport -------------------------------------------------------

    async IAsyncEnumerable<string> StreamAsync(ProviderRoute route, string system, string user, double temperature,
        [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null,
        int? maxTokensOverride = null)
    {
        using var res = await SendPayloadAsync(route, system, user, temperature, stream: true, ct, maxTokensOverride: maxTokensOverride);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StreamDeadline);

        var finish = "";
        var done = false;
        var halfEmoji = "";
        TokenUsage? lastUsage = null;
        var receivedChars = 0;
        var isComplete = false;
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
                if (parsed.Error is { Length: > 0 })
                {
                    var errEx = UnexpectedLine(line);
                    ProviderHttp.AttachRequestUrl(errEx, requestUri);
                    throw errEx;
                }
                if (parsed.IsDone) { done = true; break; } // [DONE] is terminal: what follows is not part of the answer
                if (parsed.Delta is { Length: > 0 })
                {
                    var delta = halfEmoji + parsed.Delta;
                    halfEmoji = "";
                    receivedChars += parsed.Delta.Length;
                    // an emoji can be split between two chunks: its first half waits for the second one
                    if (char.IsHighSurrogate(delta[^1]))
                    {
                        halfEmoji = delta[^1..];
                        delta = delta[..^1];
                    }
                    if (delta.Length > 0) yield return delta;
                }
                if (parsed.FinishReason is { Length: > 0 } reason)
                {
                    finish = reason;
                    if (string.Equals(reason, "error", StringComparison.OrdinalIgnoreCase))
                    {
                        var reasonEx = UnexpectedLine(line);
                        ProviderHttp.AttachRequestUrl(reasonEx, requestUri);
                        throw reasonEx;
                    }
                }
            }
            isComplete = true;
        }
        finally
        {
            // a stream that broke off or came without counters is paid too, instructions included
            if (lastUsage is null && (isComplete || receivedChars > 0))
                lastUsage = new TokenUsage(TokenUsage.Estimate(system + "\n" + user), TokenUsage.Estimate(receivedChars), Estimated: true);
            if (lastUsage is { } finalUsage) onUsage?.Invoke(finalUsage);
            await lines.DisposeAsync();
        }
        onCut?.Invoke(SseParser.StreamWasCut(done, finish));
    }

    static HttpRequestException UnexpectedLine(string line) =>
        ProviderHttp.UnexpectedAnswer(line.StartsWith("data:", StringComparison.Ordinal) ? line[5..] : line);

    /// <summary>Asks for a JSON answer. When the endpoint refuses the format or answers with nothing (LM Studio puts the
    /// JSON of a reasoning model outside the content), the same request goes out with a looser one.</summary>
    async Task<string> CompleteAsync(ProviderRoute route, string system, string user, object schema, double temperature,
        CancellationToken ct, Action<TokenUsage>? onUsage = null)
    {
        var endpoint = (route.BaseUrl, route.Model);
        var usage = SumUsage(onUsage);
        for (var format = acceptedJsonRequests.GetValueOrDefault(endpoint, JsonRequest.Schema); ; format++)
        {
            var isLast = format == JsonRequest.PromptOnly;
            try
            {
                var (content, isCut) = await CompleteOnceAsync(route, system, user, ResponseFormat(format, schema), temperature, ct, usage);
                var isBlank = string.IsNullOrWhiteSpace(content);
                if (!isBlank) acceptedJsonRequests[endpoint] = format;
                // an answer that used up its token limit is blank in any format: asking again only costs the same once more
                if (!isBlank || isCut || isLast) return content;
            }
            catch (HttpRequestException ex) when (!isLast &&
                ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                // the format was refused, the loop goes on with the next one
            }
        }
    }

    static object? ResponseFormat(JsonRequest format, object schema) => format switch
    {
        JsonRequest.Schema => new { type = "json_schema", json_schema = new { name = "answer", strict = true, schema } },
        JsonRequest.JsonObject => new { type = "json_object" },
        _ => null,
    };

    async Task<(string Content, bool IsCut)> CompleteOnceAsync(ProviderRoute route, string system, string user, object? responseFormat, double temperature,
        CancellationToken ct, Action<TokenUsage>? onUsage)
    {
        using var res = await SendPayloadAsync(route, system, user, temperature, stream: false, ct, responseFormat);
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
            var parseEx = ProviderHttp.UnexpectedAnswer(body);
            ProviderHttp.AttachRequestUrl(parseEx, requestUri);
            throw parseEx;
        }
        using (doc)
        {
            var root = doc.RootElement;
            // the counters come first: an answer without content is paid too
            TokenUsage? reported = null;
            if (Jsons.TryProp(root, "usage", out var u) && u.ValueKind == JsonValueKind.Object &&
                u.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var prompt) &&
                u.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var completion))
            {
                // the provider's own bill, when it states one beside the counters
                reported = new TokenUsage(prompt, completion, Estimated: false, ReportedCost: Jsons.ReportedCost(root));
                onUsage?.Invoke(reported);
            }
            // a 200 body that parses but carries no answer (an {"error":{...}} envelope, or a non-object/null shape)
            // is an error like any other failure, never the raw body shown and billed as the translation
            if (!Jsons.TryProp(root, "choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0 ||
                !Jsons.TryProp(choices[0], "message", out var message) ||
                !Jsons.TryProp(message, "content", out var raw) || raw.ValueKind != JsonValueKind.String)
            {
                var shapeEx = ProviderHttp.UnexpectedAnswer(body);
                ProviderHttp.AttachRequestUrl(shapeEx, requestUri);
                throw shapeEx;
            }
            var content = TextRules.StripHidden(raw.GetString() ?? "");
            // the estimate covers the system prompt too: it is sent and billed like the user text
            if (reported is null) onUsage?.Invoke(TokenUsage.EstimatedFor(system + "\n" + user, content));
            return (content, SseParser.IsTokenLimit(Jsons.Str(choices[0], "finish_reason")));
        }
    }

    double ConfiguredTemperature => AppSettings.ClampTemperature(settings.Temperature);

    Task<HttpResponseMessage> SendPayloadAsync(ProviderRoute route, string system, string user, double temperature, bool stream, CancellationToken ct,
        object? responseFormat = null, int? maxTokensOverride = null)
    {
        // reasoning models reject a custom temperature, so an effort request leaves it at the provider default
        var wantsEffort = route.Effort.Length > 0;
        var effectiveMaxTokens = maxTokensOverride ?? settings.MaxTokens;
        var payload = new
        {
            model = route.Model,
            stream,
            temperature = wantsEffort ? (double?)null : temperature,
            max_tokens = effectiveMaxTokens > 0 ? effectiveMaxTokens : (int?)null,
            reasoning_effort = wantsEffort ? route.Effort : null,
            response_format = responseFormat,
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
