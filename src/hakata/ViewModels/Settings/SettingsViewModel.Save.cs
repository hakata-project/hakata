using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

public sealed partial class SettingsViewModel
{
    // ---- save ------------------------------------------------------------

    /// <summary>Every check Save runs before persisting, in order; null when the dialog may save.</summary>
    SettingsValidationError? Validate(IReadOnlyList<ProviderRow> rows, string? speechUrl, string? soundUrl)
    {
        var tierSlots = new List<(string Slot, string? ProviderName, string? Model, int TabIndex)>(5)
        {
            (Loc.T("Tier_Basic"), Slots.BasicProvider, Slots.BasicModel, ProviderErrors.ModelsTab),
            (Loc.T("Tier_Standard"), Slots.StandardProvider, Slots.StandardModel, ProviderErrors.ModelsTab),
            (Loc.T("Tier_Best"), Slots.BestProvider, Slots.BestModel, ProviderErrors.ModelsTab),
        };
        // Quick Translate with no provider override falls back to QuickTranslateTier (already validated above);
        // only validate it directly when an explicit provider override is selected.
        if (!string.IsNullOrWhiteSpace(Slots.QuickTranslateProvider))
            tierSlots.Add((Loc.T("Settings_Models_Quick_Title"), Slots.QuickTranslateProvider, Slots.QuickTranslateModel, SettingsValidator.QuickTranslateTab));

        if (!string.IsNullOrWhiteSpace(Slots.InsightsProvider))
            tierSlots.Add((Loc.T("Settings_Translation_Insights_Header"), Slots.InsightsProvider, Slots.InsightsModel, SettingsValidator.TranslationTab));

        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in LanguageRouteRules)
        {
            if (!rule.Enabled) continue;
            var src = rule.Source?.Iso?.Trim() ?? "";
            if (src.Length == 0) continue;
            if (!seenSources.Add(src))
                return new SettingsValidationError(Loc.T("Validation_DuplicateLanguageRule", rule.Source!.DisplayName), 3);
        }

        return SettingsValidator.ValidateDetailed(
            rows.Select(r => r.ToConfig()).ToList(),
            tierSlots,
            speechUrl,
            soundUrl,
            ProxyUrl,
            CustomHeaders.Select(h => (Name: h.Name ?? "", Value: h.Value ?? "")).ToList(),
            IsGlobalHotkeySupported && GlobalHotkeyEnabled,
            GlobalHotkey,
            Slots.SpeechProvider,
            Slots.SoundProvider,
            ContextHotkey);
    }

    /// <summary>Records the release the user chose to ignore, so the launch check stays quiet until a newer one.</summary>
    internal void IgnoreUpdate(string tag) =>
        settingsService.TryMutate(s => s.IgnoredUpdateTag = tag, Loc.T("Settings_IgnoreUpdateFailed"), msg =>
        {
            About.StatusIsError = true;
            About.Status = msg;
            Say(msg);
        });

    /// <summary>Saves the beta toggle on its own, without the rest of the dialog; false when it could not be saved.</summary>
    bool SaveUpdateChannel(UpdateChannel channel)
    {
        var settings = settingsService.Settings;
        var previous = settings.UpdateChannel;
        var saved = true;
        settingsService.TryMutate(s => s.UpdateChannel = channel, Loc.T("Settings_UpdateChannelFailed"), msg =>
        {
            saved = false;
            settings.UpdateChannel = previous;
            About.StatusIsError = true;
            About.Status = msg;
        });
        return saved;
    }

    [RelayCommand]
    void Save()
    {
        var error = Validate(Providers.Rows, SpeechUrl, SoundUrl);
        if (error != null)
        {
            SettingsTab = error.TabIndex;
            Say(error.Message);
            return;
        }

        // validation passed, so every empty-base-url row is an untouched row: drop it like Save did
        var providers = Providers.Rows.Select(r => r.ToConfig()).Where(p => p.BaseUrl.Length > 0).ToList();

        var (basicProvider, basicDropped) = ResolveSavedProvider(Slots.BasicProvider, providers);
        var (standardProvider, standardDropped) = ResolveSavedProvider(Slots.StandardProvider, providers);
        var (bestProvider, bestDropped) = ResolveSavedProvider(Slots.BestProvider, providers);
        var (quickProvider, quickDropped) = ResolveSavedProvider(Slots.QuickTranslateProvider, providers);
        var (insightsProvider, insightsDropped) = ResolveSavedProvider(Slots.InsightsProvider, providers);
        var (speechProvider, speechDropped) = ResolveSavedProvider(Slots.SpeechProvider, providers);
        var (soundProvider, soundDropped) = ResolveSavedProvider(Slots.SoundProvider, providers);

        var settings = settingsService.Settings;
        settings.Providers = providers;
        settings.BasicModel = basicDropped ? "" : Slots.BasicModel?.Trim() ?? "";
        settings.StandardModel = standardDropped ? "" : Slots.StandardModel?.Trim() ?? "";
        settings.BestModel = bestDropped ? "" : Slots.BestModel?.Trim() ?? "";
        settings.QuickTranslateModel = quickDropped ? "" : Slots.QuickTranslateModel?.Trim() ?? "";
        settings.BasicProvider = basicProvider;
        settings.StandardProvider = standardProvider;
        settings.BestProvider = bestProvider;
        settings.QuickTranslateProvider = quickProvider;
        settings.SpeechProvider = speechProvider;
        settings.SoundProvider = soundProvider;
        settings.SpeechModel = speechDropped ? "" : Slots.SpeechModel?.Trim() ?? "";
        settings.SpeechUrl = ProviderUrls.StripQuery(SpeechUrl?.Trim() ?? "");
        settings.SoundModel = soundDropped ? "" : Slots.SoundModel?.Trim() ?? "";
        settings.SoundVoice = SoundVoice?.Trim() ?? "";
        settings.SoundUrl = ProviderUrls.StripQuery(SoundUrl?.Trim() ?? "");
        settings.SpeechPricePerMinute = SettingsNormalizer.SanitizePrice((double)(SpeechPricePerMinute ?? 0m));
        settings.SoundPricePerMChars = SettingsNormalizer.SanitizePrice((double)(SoundPricePerMChars ?? 0m));
        settings.CacheSound = CacheSound;
        settings.SoundCacheEntries = (int)Math.Clamp(SoundCacheEntries ?? 20m, 0m, AppSettings.MaxSoundCacheEntries);
        settings.ReasoningEffort = Slots.ReasoningEffort?.Trim() ?? "";
        settings.BasicEffort = basicDropped ? "" : Slots.BasicEffort?.Trim() ?? "";
        settings.StandardEffort = standardDropped ? "" : Slots.StandardEffort?.Trim() ?? "";
        settings.BestEffort = bestDropped ? "" : Slots.BestEffort?.Trim() ?? "";
        settings.QuickTranslateEffort = quickDropped ? "" : Slots.QuickTranslateEffort?.Trim() ?? "";
        settings.Transliteration = Transliteration;
        settings.TransliterationMaxChars = (int)Math.Clamp(TransliterationMaxChars ?? 400m, 0m, int.MaxValue);
        settings.TransliterationOnSource = TransliterationOnSource;
        settings.TransliterationOnUiLanguage = TransliterationOnUiLanguage;
        settings.SaveExtras = SaveExtras;
        settings.Options.AlternativesCount = (int)Math.Clamp(AlternativesCount ?? 3m, 1m, 5m);
        settings.AutoInsights = AutoInsights;
        settings.AutoInsightsMaxChars = (int)Math.Clamp(AutoInsightsMaxChars ?? AppSettings.DefaultAutoInsightsMaxChars, 0m, int.MaxValue);
        settings.InsightsProvider = insightsProvider;
        settings.InsightsModel = insightsDropped ? "" : Slots.InsightsModel?.Trim() ?? "";
        settings.InsightsEffort = insightsDropped ? "" : Slots.InsightsEffort?.Trim() ?? "";
        settings.InsightsMaxWords = (int)Math.Clamp(InsightsMaxWords ?? AppSettings.DefaultInsightsMaxWords, AppSettings.MinInsightsMaxWords, AppSettings.MaxInsightsMaxWords);
        settings.InsightsVariantsPerWord = (int)Math.Clamp(InsightsVariantsPerWord ?? AppSettings.DefaultInsightsVariantsPerWord, AppSettings.MinInsightsVariantsPerWord, AppSettings.MaxInsightsVariantsPerWord);
        settings.InsightsExplanationLanguage = SelectedInsightExplanationLanguage?.Value ?? InsightExplanationLanguage.Ui;
        settings.Temperature = Math.Clamp((double)(Temperature ?? 0.2m), 0.0, 2.0);
        settings.MaxTokens = LimitMaxTokens ? (int)Math.Clamp(MaxTokens ?? 4096m, 1m, int.MaxValue) : 0;
        settings.ChunkThreshold = ChunkLongInput ? (int)Math.Clamp(ChunkThreshold ?? TextChunker.LongInputThreshold, 500m, 1_000_000m) : 0;
        settings.LocalChunkThreshold = (int)Math.Clamp(LocalChunkThreshold ?? TextChunker.LocalLongInputThreshold, 500m, 1_000_000m);
        settings.TranslateOnlyChangedCloud = TranslateOnlyChangedCloud;
        settings.TranslateOnlyChangedLocal = TranslateOnlyChangedLocal;
        settings.ProxyUrl = ProxyUrl?.Trim() ?? "";
        settings.CustomHeaders = BuildCustomHeaders();
        settings.CheckUpdatesOnLaunch = About.AutoCheck;
        settings.ShowNotesAfterUpdate = About.ShowNotesAfterUpdate;
        settings.LogLevel = About.SelectedLogLevel.Value;
        Log.Level = settings.LogLevel;
        settings.Theme = SelectedTheme.Value;
        themeApplier?.Apply(settings.Theme);
        settings.UiLanguage = SelectedUiLanguage.Code;
        languageApplier?.Apply(settings.UiLanguage);
        settings.SidebarWidth = Math.Clamp((double)(SidebarWidth ?? (decimal)AppSettings.DefaultSidebarWidth), AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        settings.SettingsTab = Math.Clamp(SettingsTab, 0, AppSettings.SettingsTabCount - 1);
        NormalizeNumericInputs(settings);
        settings.GlobalHotkeyEnabled = GlobalHotkeyEnabled;
        settings.GlobalHotkey = GlobalHotkeyParser.TryParse(GlobalHotkey, out var parsedHotkey, out _)
            ? parsedHotkey!.Canonical
            : (string.IsNullOrWhiteSpace(GlobalHotkey) ? AppSettings.DefaultGlobalHotkey : GlobalHotkey.Trim());
        settings.ContextHotkey = string.IsNullOrWhiteSpace(ContextHotkey)
            ? ""
            : (GlobalHotkeyParser.TryParse(ContextHotkey, out var parsedContextHotkey, out _)
                ? parsedContextHotkey!.Canonical
                : ContextHotkey.Trim());
        settings.DoubleCopyEnabled = DoubleCopyEnabled;
        settings.QuickTranslateProtectSecrets = QuickTranslateProtectSecrets;
        settings.ProtectSecretsInMainWindow = ProtectSecretsInMainWindow;
        settings.SecretProtectionLevel = SelectedSecretProtectionLevel.Value;
        settings.SkipSecretCheckForLocalProviders = SkipSecretCheckForLocalProviders;
        settings.QuickTranslateAction = SelectedQuickTranslateAction.Value;
        settings.QuickTranslatePinByDefault = QuickTranslatePinByDefault;
        settings.QuickTranslateTargetLang = SelectedQuickTargetLang.Iso;
        settings.QuickTranslateFallbackLang = SelectedQuickFallbackLang.Iso;
        settings.QuickTranslatePresetId = SelectedQuickPreset.Id;
        settings.QuickTranslateTier = SelectedQuickTier.Value;
        settings.LanguageRulesInQuickTranslate = LanguageRulesInQuickTranslate;
        settings.LanguageRulesInMainWindow = LanguageRulesInMainWindow;
        settings.LanguageRouteRules = BuildLanguageRouteRules();
        settings.ShowTrayIcon = ShowTrayIcon;
        settings.MinimizeToTray = MinimizeToTray;
        settings.StartInTray = StartInTray;
        // the catalog price lands only at save time: Cancel leaves the live prices untouched.
        // SetPrices applies and raises PricesChanged, which is what wakes the footer; the Save
        // below then performs a single atomic write of the same file.
        try
        {
            Slots.ApplyPublishedPrices(reportStatus: false);
            if (Slots.HasPublishedPrices) settingsService.SetPrices(settings.Route(settings.Tier), Slots.PublishedInput, Slots.PublishedOutput, onlyIfUntouched: true, save: false);
            if (hotkeyService is not null &&
                settings.GlobalHotkeyEnabled &&
                CurrentCapabilities.DisplayServer == LinuxDisplayServer.Wayland &&
                (!string.Equals(hotkeyService.ActiveWaylandHotkey, settings.GlobalHotkey, StringComparison.Ordinal) ||
                 !hotkeyService.IsWaylandHotkeyBound ||
                 hotkeyService.WaylandPortalFailureKind == PortalRegistrationFailureKind.DesktopKeptExistingShortcut ||
                 hotkeyService.NeedsWaylandContextRebind(settings.ContextHotkey)))
            {
                hotkeyService.RequestWaylandRebind();
            }
            isSaving = true;
            try
            {
                settingsService.Save();
            }
            finally
            {
                isSaving = false;
            }
        }
        catch (Exception ex)
        {
            // the fields above already mutated the live settings, so the app runs on the new config
            // while the disk keeps the old file: say so, and republish the header model label the
            // way a successful write does (RefreshProviderLabel after PickModel or a closed dialog)
            Log.Warn("saving the settings failed", ex);
            Say(Loc.T("Settings_SaveFailed", ex.Message));
            LabelRefreshRequested?.Invoke();
            return;
        }
        themePreviewed = false;
        languagePreviewed = false;
        savedTheme = settings.Theme;
        savedUiLanguage = settings.UiLanguage;
        foreach (var row in Providers.Rows) row.CommitPriceBaseline();
        CommitGlobalHotkeyDisplay();
        CommitContextHotkeyDisplay();
        baseline = CaptureSnapshot();
        IsDirty = false;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    void NormalizeNumericInputs(AppSettings settings)
    {
        var prevLoading = loading;
        loading = true;
        try
        {
            if (SpeechPricePerMinute is null || SpeechPricePerMinute < 0m || SpeechPricePerMinute > 1_000_000_000m)
                SpeechPricePerMinute = (decimal)settings.SpeechPricePerMinute;
            if (SoundPricePerMChars is null || SoundPricePerMChars < 0m || SoundPricePerMChars > 1_000_000_000m)
                SoundPricePerMChars = (decimal)settings.SoundPricePerMChars;
            if (SoundCacheEntries is null || SoundCacheEntries < 0m || SoundCacheEntries > AppSettings.MaxSoundCacheEntries)
                SoundCacheEntries = settings.SoundCacheEntries;
            if (TransliterationMaxChars is null || TransliterationMaxChars < 0m || TransliterationMaxChars > int.MaxValue)
                TransliterationMaxChars = settings.TransliterationMaxChars;
            if (AlternativesCount is null || AlternativesCount < 1m || AlternativesCount > 5m)
                AlternativesCount = settings.Options.AlternativesCount;
            if (AutoInsightsMaxChars is null || AutoInsightsMaxChars < 0m || AutoInsightsMaxChars > int.MaxValue)
                AutoInsightsMaxChars = settings.AutoInsightsMaxChars;
            if (InsightsMaxWords is null || InsightsMaxWords < AppSettings.MinInsightsMaxWords || InsightsMaxWords > AppSettings.MaxInsightsMaxWords)
                InsightsMaxWords = settings.InsightsMaxWords;
            if (InsightsVariantsPerWord is null || InsightsVariantsPerWord < AppSettings.MinInsightsVariantsPerWord || InsightsVariantsPerWord > AppSettings.MaxInsightsVariantsPerWord)
                InsightsVariantsPerWord = settings.InsightsVariantsPerWord;
            if (Temperature is null || Temperature < 0m || Temperature > 2m)
                Temperature = (decimal)settings.Temperature;
            if (MaxTokens is null || (LimitMaxTokens && (MaxTokens < 1m || MaxTokens > int.MaxValue)))
                MaxTokens = LimitMaxTokens ? settings.MaxTokens : 0m;
            if (ChunkThreshold is null || (ChunkLongInput && (ChunkThreshold < 500m || ChunkThreshold > 1_000_000m)))
                ChunkThreshold = ChunkLongInput ? settings.ChunkThreshold : TextChunker.LongInputThreshold;
            if (LocalChunkThreshold is null || LocalChunkThreshold < 500m || LocalChunkThreshold > 1_000_000m)
                LocalChunkThreshold = settings.LocalChunkThreshold;
            if (SidebarWidth is null || SidebarWidth < (decimal)AppSettings.MinSidebarWidth || SidebarWidth > (decimal)AppSettings.MaxSidebarWidth)
                SidebarWidth = (decimal)settings.SidebarWidth;
        }
        finally
        {
            loading = prevLoading;
        }
    }

    /// <summary>A slot naming a provider that is no longer on the list falls back to the first one,
    /// signalling <c>Dropped</c> so stale model/effort overrides from the removed provider are cleared.</summary>
    static (string Name, bool Dropped) ResolveSavedProvider(string? name, List<ProviderConfig> providers)
    {
        var wanted = name?.Trim() ?? "";
        if (wanted.Length == 0) return ("", false);
        var match = providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, wanted));
        return match is not null ? (match.Name, false) : ("", true);
    }

    [RelayCommand]
    void Cancel()
    {
        // When hosted in SettingsWindow, defer language revert until the window actually closes
        // (Dispose) so declining the "Discard unsaved changes?" prompt keeps the live UI consistent.
        if (CloseRequested is null)
            RevertPreviewedAppearance();
        else
            CloseRequested.Invoke(this, EventArgs.Empty);
    }

    internal List<CustomHeader> BuildCustomHeaders() => CustomHeaders
        .Select(h => new CustomHeader { Name = h.Name?.Trim() ?? "", Value = h.Value ?? "" })
        .Where(h => h.Name.Length > 0)
        .ToList();

    internal List<LanguageRouteRule> BuildLanguageRouteRules()
    {
        var list = new List<LanguageRouteRule>();
        var enabledSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in LanguageRouteRules)
        {
            var src = row.Source?.Iso?.Trim() ?? "";
            var tgt = row.Target?.Iso?.Trim() ?? "";
            if (src.Length == 0 || tgt.Length == 0) continue;
            if (string.Equals(src, tgt, StringComparison.OrdinalIgnoreCase)) continue;
            if (row.Enabled && !enabledSources.Add(src)) continue;
            list.Add(new LanguageRouteRule { Enabled = row.Enabled, SourceIso = src, TargetIso = tgt });
        }
        return list;
    }
}
