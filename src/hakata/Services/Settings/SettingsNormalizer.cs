using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Normalizes loaded or cloned <see cref="AppSettings"/> and seeds fresh installs.</summary>
internal static class SettingsNormalizer
{
    /// <summary>Issue #0015: a valid file can still carry null graphs; normalize so consumers cannot NRE.</summary>
    internal static void Normalize(AppSettings settings)
    {
        settings.Providers ??= [];
        settings.Providers.RemoveAll(p => p is null);
        foreach (var provider in settings.Providers)
        {
            provider.Name ??= "";
            provider.BaseUrl ??= "";
            provider.Model ??= "";
            provider.ExtraModels ??= [];
            provider.ExtraModels = provider.ExtraModels.Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        settings.Options ??= new TranslationOptions();
        settings.Options.Context ??= "";
        settings.Options.Preset ??= "";
        // nameless presets cannot be shown in the picker and are dropped here
        settings.Options.Presets.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.Name));
        foreach (var preset in settings.Options.Presets)
        {
            if (string.IsNullOrEmpty(preset.Id)) preset.Id = Guid.NewGuid().ToString("n");
            preset.Name = preset.Name.Trim();
            preset.Context ??= "";
        }
        // a preset deleted since the last save leaves a dangling id here: clear it
        settings.Options.Preset = settings.Options.ActivePreset?.Id ?? "";
        // glossary entries without a source term (or TranslateAs without a target) are dropped here;
        // coerce undefined kinds first so an undefined kind with an empty target does not survive as TranslateAs
        settings.Options.Glossary.RemoveAll(g => g is null || string.IsNullOrWhiteSpace(g.Source));
        foreach (var entry in settings.Options.Glossary)
        {
            if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
        }
        settings.Options.Glossary.RemoveAll(g =>
            g.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(g.Target));
        foreach (var entry in settings.Options.Glossary)
        {
            if (string.IsNullOrEmpty(entry.Id)) entry.Id = Guid.NewGuid().ToString("n");
            entry.Source = entry.Source.Trim();
            entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate ? "" : entry.Target.Trim();
            entry.From = NormalizeGlossaryLang(entry.From);
            entry.To = NormalizeGlossaryLang(entry.To);
        }
        // null strings in hand-edited json must not NRE consumers
        settings.BasicModel ??= "";
        settings.StandardModel ??= "";
        settings.BestModel ??= "";
        settings.BasicProvider ??= "";
        settings.StandardProvider ??= "";
        settings.BestProvider ??= "";
        settings.SpeechProvider ??= "";
        settings.SoundProvider ??= "";
        settings.SpeechModel ??= "";
        settings.SpeechUrl = ProviderUrls.StripQuery((settings.SpeechUrl ?? "").Trim());
        settings.SoundModel ??= "";
        settings.SoundVoice ??= "";
        settings.SoundUrl = ProviderUrls.StripQuery((settings.SoundUrl ?? "").Trim());
        settings.ReasoningEffort ??= "";
        settings.BasicEffort ??= "";
        settings.StandardEffort ??= "";
        settings.BestEffort ??= "";
        settings.IgnoredUpdateTag ??= "";
        settings.LastNotesVersion ??= "";
        if (string.IsNullOrWhiteSpace(settings.SourceLang) ||
            string.Equals(settings.SourceLang, "url", StringComparison.OrdinalIgnoreCase))
            settings.SourceLang = "auto";
        if (string.IsNullOrWhiteSpace(settings.TargetLang)) settings.TargetLang = "en";
        settings.SourceLang = CurrentLang(settings.SourceLang);
        settings.TargetLang = CurrentLang(settings.TargetLang);
        UpdateRouteRuleLanguages(settings.LanguageRouteRules ?? []);
        settings.FavoriteLanguages = NormalizeFavoriteLanguages(settings.FavoriteLanguages);
        settings.FavoriteModels = NormalizeFavoriteModels(settings.FavoriteModels);
        // hand-edited json must not carry an undefined tier/theme or absurd geometry/prices into the run
        if (!Enum.IsDefined(settings.Tier)) settings.Tier = QualityTier.Standard;
        if (!Enum.IsDefined(settings.Theme)) settings.Theme = ThemeMode.System;
        if (!Enum.IsDefined(settings.LogLevel)) settings.LogLevel = LogLevel.Normal;
        settings.GlobalHotkey ??= AppSettings.DefaultGlobalHotkey;
        settings.ContextHotkey ??= AppSettings.DefaultContextHotkey;
        // Someone may have picked the default of the context hotkey for Quick Translate before it existed.
        if (GlobalHotkeyParser.AreSame(settings.GlobalHotkey, settings.ContextHotkey)) settings.ContextHotkey = "";
        settings.QuickTranslateTargetLang = NormalizeQuickLang(settings.QuickTranslateTargetLang);
        settings.QuickTranslateFallbackLang = NormalizeQuickLang(settings.QuickTranslateFallbackLang);
        settings.QuickTranslatePresetId ??= "";
        if (settings.QuickTranslatePresetId.Length > 0 &&
            settings.QuickTranslatePresetId is not (QuickTranslatePresets.ConciseId or QuickTranslatePresets.FormalId or QuickTranslatePresets.CasualId) &&
            !settings.Options.Presets.Any(p => string.Equals(p.Id, settings.QuickTranslatePresetId, StringComparison.Ordinal)))
        {
            settings.QuickTranslatePresetId = "";
        }
        if (!Enum.IsDefined(settings.QuickTranslateAction)) settings.QuickTranslateAction = QuickTranslateAction.ShowPopup;
        if (!Enum.IsDefined(settings.QuickTranslateTier)) settings.QuickTranslateTier = QualityTier.Standard;
        settings.InputPricePerMTok = SanitizePrice(settings.InputPricePerMTok);
        settings.OutputPricePerMTok = SanitizePrice(settings.OutputPricePerMTok);
        SanitizeProviderPrices(settings);
        MigrateLegacyPrices(settings);
        settings.SpeechPricePerMinute = SanitizePrice(settings.SpeechPricePerMinute);
        settings.SoundPricePerMChars = SanitizePrice(settings.SoundPricePerMChars);
        settings.SoundCacheEntries = Math.Clamp(settings.SoundCacheEntries, 0, AppSettings.MaxSoundCacheEntries);
        settings.TransliterationMaxChars = Math.Max(0, settings.TransliterationMaxChars);
        settings.AutoInsightsMaxChars = Math.Max(0, settings.AutoInsightsMaxChars);
        settings.InsightsProvider ??= "";
        settings.InsightsModel ??= "";
        settings.InsightsEffort ??= "";
        settings.InsightsMaxWords = Math.Clamp(settings.InsightsMaxWords, AppSettings.MinInsightsMaxWords, AppSettings.MaxInsightsMaxWords);
        settings.InsightsVariantsPerWord = Math.Clamp(settings.InsightsVariantsPerWord, AppSettings.MinInsightsVariantsPerWord, AppSettings.MaxInsightsVariantsPerWord);
        if (!Enum.IsDefined(settings.InsightsExplanationLanguage)) settings.InsightsExplanationLanguage = InsightExplanationLanguage.Ui;
        settings.Temperature = AppSettings.ClampTemperature(settings.Temperature);
        settings.MaxTokens = Math.Max(0, settings.MaxTokens);
        settings.ChunkThreshold = settings.ChunkThreshold <= 0 ? 0 : Math.Clamp(settings.ChunkThreshold, 500, 1_000_000);
        settings.LocalChunkThreshold = Math.Clamp(settings.LocalChunkThreshold, 500, 1_000_000);
        settings.ProxyUrl = settings.ProxyUrl?.Trim() ?? "";
        settings.CustomHeaders ??= [];
        settings.CustomHeaders.RemoveAll(h => h is null || string.IsNullOrWhiteSpace(h.Name));
        foreach (var header in settings.CustomHeaders)
        {
            header.Name = header.Name.Trim();
            header.Value = header.Value ?? "";
        }
        if (!double.IsFinite(settings.SidebarWidth)) settings.SidebarWidth = AppSettings.DefaultSidebarWidth;
        settings.SidebarWidth = Math.Clamp(settings.SidebarWidth, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        if (!double.IsFinite(settings.WindowWidth) || settings.WindowWidth <= 0) settings.WindowWidth = AppSettings.DefaultWindowWidth;
        if (!double.IsFinite(settings.WindowHeight) || settings.WindowHeight <= 0) settings.WindowHeight = AppSettings.DefaultWindowHeight;
        settings.SettingsTab = Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
    }

    internal static List<string> NormalizeFavoriteLanguages(IEnumerable<string>? favorites) =>
        NormalizeFavorites(favorites, Languages.CanonicalIso);

    internal static List<string> NormalizeFavoriteModels(IEnumerable<string>? favorites) =>
        NormalizeFavorites(favorites, id => string.IsNullOrWhiteSpace(id) ? null : id.Trim());

    static List<string> NormalizeFavorites(IEnumerable<string>? favorites, Func<string?, string?> normalize)
    {
        var result = new List<string>();
        if (favorites is null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in favorites)
        {
            if (normalize(raw) is { } canonical && seen.Add(canonical))
                result.Add(canonical);
        }
        return result;
    }

    /// <summary>
    /// Rules for es_mx and es_ar are both for es now, and settings with two enabled rules for one source cannot be saved.
    /// The rule that had this source before stays enabled, else the first one.
    /// </summary>
    static void UpdateRouteRuleLanguages(List<LanguageRouteRule> rules)
    {
        var moved = new List<LanguageRouteRule>();
        var enabledSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            if (rule is null) continue;
            var source = CurrentLang(rule.SourceIso);
            var isMoved = !string.Equals(source, rule.SourceIso?.Trim(), StringComparison.OrdinalIgnoreCase);
            rule.SourceIso = source;
            rule.TargetIso = CurrentLang(rule.TargetIso);
            // es_es -> es_mx has become es -> es, which never applies
            if (!rule.Enabled || string.Equals(source, rule.TargetIso, StringComparison.OrdinalIgnoreCase)) continue;
            if (isMoved) moved.Add(rule);
            else enabledSources.Add(source);
        }
        foreach (var rule in moved)
        {
            if (!enabledSources.Add(rule.SourceIso)) rule.Enabled = false;
        }
    }

    static string NormalizeGlossaryLang(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        return string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) || trimmed == "*" ? "" : CurrentLang(trimmed);
    }

    static string NormalizeQuickLang(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        if (trimmed.Length == 0 ||
            string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "url", StringComparison.OrdinalIgnoreCase))
            return "";
        return CurrentLang(trimmed);
    }

    /// <summary>The code in use today for a code that an earlier version may have saved; an unknown one is kept.</summary>
    static string CurrentLang(string? iso) => Languages.CanonicalIso(iso) ?? iso ?? "";

    internal static double SanitizePrice(double value) =>
        double.IsFinite(value) && value > 0 ? Math.Min(value, 1_000_000_000d) : 0;

    internal static void SanitizeProviderPrices(AppSettings settings)
    {
        foreach (var provider in settings.Providers)
        {
            var normalized = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
            if (provider.ModelPrices is not null)
            {
                foreach (var (rawKey, rawPrice) in provider.ModelPrices)
                {
                    if (rawPrice is null) continue;
                    var key = rawKey?.Trim() ?? "";
                    normalized[key] = new ModelPrice
                    {
                        Input = SanitizePrice(rawPrice.Input),
                        Output = SanitizePrice(rawPrice.Output),
                    };
                }
            }
            provider.ModelPrices = normalized;
        }
    }

    /// <summary>Moves legacy global InputPricePerMTok/OutputPricePerMTok onto a non-local provider's model
    /// so local servers (Ollama, LM Studio) never inherit cloud tariffs.</summary>
    internal static void MigrateLegacyPrices(AppSettings settings)
    {
        if (settings.Providers.Count == 0) return;
        if (settings.InputPricePerMTok <= 0 && settings.OutputPricePerMTok <= 0) return;
        if (!settings.HasPerModelPrices)
        {
            var activeRoute = settings.Route(settings.Tier);
            if (!string.IsNullOrWhiteSpace(activeRoute.BaseUrl) && !SecretGuard.IsLocalEndpoint(activeRoute.BaseUrl))
            {
                settings.Connection(activeRoute.Provider)
                    .SetPrice(activeRoute.Model, settings.InputPricePerMTok, settings.OutputPricePerMTok);
            }
            else if (settings.Providers.FirstOrDefault(p =>
                         !string.IsNullOrWhiteSpace(p.BaseUrl) && !SecretGuard.IsLocalEndpoint(p.BaseUrl)) is { } cloud)
            {
                cloud.SetPrice(cloud.Model, settings.InputPricePerMTok, settings.OutputPricePerMTok);
            }
        }
        settings.InputPricePerMTok = 0;
        settings.OutputPricePerMTok = 0;
    }

    /// <summary>Default settings that count the running version's release notes as seen.</summary>
    internal static AppSettings WithoutOldNotes() => new() { LastNotesVersion = new AppMetadata().Version.ToString() };

    /// <summary>A first start seeds four deletable presets so the picker is not empty; they are ordinary
    /// presets and land in settings.json on the first save like anything else. A file that exists - even
    /// without presets - is never seeded.</summary>
    internal static AppSettings FreshInstall()
    {
        // a new user has not updated from anything, so there is no "what's new" to show
        var settings = WithoutOldNotes();
        settings.Options.Presets.AddRange(
        [
            new TranslationPreset
            {
                Name = Loc.T("Services_Preset_InGameChat_Name"),
                Context = Loc.T("Services_Preset_InGameChat_Context"),
                Formality = Formality.Informal,
                Complexity = Complexity.Simple,
            },
            new TranslationPreset
            {
                Name = Loc.T("Services_Preset_LegalContract_Name"),
                Context = Loc.T("Services_Preset_LegalContract_Context"),
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
            },
            new TranslationPreset
            {
                Name = Loc.T("Services_Preset_AcademicAbstract_Name"),
                Context = Loc.T("Services_Preset_AcademicAbstract_Context"),
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
            },
            new TranslationPreset
            {
                Name = Loc.T("Services_Preset_CustomerSupport_Name"),
                Context = Loc.T("Services_Preset_CustomerSupport_Context"),
                Formality = Formality.Formal,
                Complexity = Complexity.Simple,
            },
        ]);
        return settings;
    }
}
