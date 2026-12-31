using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

public sealed partial class SettingsViewModel
{
    SettingsSnapshot? baseline;

    /// <summary>
    /// Immutable memento of all editable fields in the settings dialog. Comparing the current
    /// snapshot against <see cref="baseline"/> lets <see cref="IsDirty"/> clear automatically
    /// when a user reverts an edit back to its original value.
    /// </summary>
    sealed record SettingsSnapshot(
        EquatableList<ProviderSnapshot> Providers,
        EquatableList<CustomHeaderSnapshot> CustomHeaders,
        EquatableList<LanguageRouteRuleSnapshot> LanguageRouteRules,
        string BasicModel,
        string StandardModel,
        string BestModel,
        string QuickTranslateModel,
        string BasicProvider,
        string StandardProvider,
        string BestProvider,
        string QuickTranslateProvider,
        string SpeechProvider,
        string SoundProvider,
        string SpeechModel,
        string SoundModel,
        string ReasoningEffort,
        string BasicEffort,
        string StandardEffort,
        string BestEffort,
        string QuickTranslateEffort,
        bool AutoCheckUpdates,
        bool ShowNotesAfterUpdate,
        LogLevel LogLevel,
        string SpeechUrl,
        string SoundVoice,
        string SoundUrl,
        decimal SpeechPricePerMinute,
        decimal SoundPricePerMChars,
        bool CacheSound,
        decimal SoundCacheEntries,
        bool Transliteration,
        decimal TransliterationMaxChars,
        decimal SidebarWidth,
        ThemeMode Theme,
        string UiLanguage,
        bool TransliterationOnSource,
        bool TransliterationOnUiLanguage,
        bool SaveExtras,
        decimal AlternativesCount,
        bool AutoInsights,
        decimal AutoInsightsMaxChars,
        string InsightsProvider,
        string InsightsModel,
        string InsightsEffort,
        decimal InsightsMaxWords,
        decimal InsightsVariantsPerWord,
        InsightExplanationLanguage InsightsExplanationLanguage,
        decimal Temperature,
        bool LimitMaxTokens,
        decimal EffectiveMaxTokens,
        bool ChunkLongInput,
        decimal EffectiveChunkThreshold,
        decimal LocalChunkThreshold,
        bool TranslateOnlyChangedCloud,
        bool TranslateOnlyChangedLocal,
        string ProxyUrl,
        bool GlobalHotkeyEnabled,
        string GlobalHotkey,
        string ContextHotkey,
        bool DoubleCopyEnabled,
        bool QuickTranslateProtectSecrets,
        bool ProtectSecretsInMainWindow,
        bool LanguageRulesInQuickTranslate,
        bool LanguageRulesInMainWindow,
        SecretProtectionLevel SecretProtectionLevel,
        bool SkipSecretCheckForLocalProviders,
        QuickTranslateAction QuickTranslateAction,
        bool QuickTranslatePinByDefault,
        string QuickTargetLangIso,
        string QuickFallbackLangIso,
        string QuickPresetId,
        QualityTier QuickTier,
        bool ShowTrayIcon,
        bool MinimizeToTray,
        bool StartInTray);

    sealed record ProviderSnapshot(
        string Name,
        string BaseUrl,
        string ApiKey,
        string Model,
        EquatableList<string> ExtraModels,
        EquatableList<ModelPriceSnapshot> ModelPrices);

    sealed record ModelPriceSnapshot(string ModelKey, double Input, double Output);

    sealed record CustomHeaderSnapshot(string Name, string Value);
    sealed record LanguageRouteRuleSnapshot(bool Enabled, string SourceIso, string TargetIso);

    sealed class EquatableList<T>(IReadOnlyList<T> items) : IEquatable<EquatableList<T>>
    {
        public IReadOnlyList<T> Items { get; } = items;

        public bool Equals(EquatableList<T>? other) =>
            other is not null && Items.SequenceEqual(other.Items);

        public override bool Equals(object? obj) => Equals(obj as EquatableList<T>);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var item in Items) hash.Add(item);
            return hash.ToHashCode();
        }
    }

    SettingsSnapshot CaptureSnapshot() => new(
        Providers: new EquatableList<ProviderSnapshot>(
            Providers.Rows.Select(r => new ProviderSnapshot(
                r.Name ?? "",
                r.BaseUrl ?? "",
                r.ApiKey ?? "",
                r.Model ?? "",
                new EquatableList<string>(r.ExtraModels.Select(e => e.Id ?? "").ToList()),
                new EquatableList<ModelPriceSnapshot>(
                    r.PriceSnapshot().Select(p => new ModelPriceSnapshot(p.ModelKey, p.Input, p.Output)).ToList()))).ToList()),
        CustomHeaders: new EquatableList<CustomHeaderSnapshot>(
            CustomHeaders.Select(h => new CustomHeaderSnapshot(h.Name ?? "", h.Value ?? "")).ToList()),
        LanguageRouteRules: new EquatableList<LanguageRouteRuleSnapshot>(
            LanguageRouteRules.Select(r => new LanguageRouteRuleSnapshot(r.Enabled, r.Source?.Iso ?? "", r.Target?.Iso ?? "")).ToList()),
        BasicModel: Slots.BasicModel ?? "",
        StandardModel: Slots.StandardModel ?? "",
        BestModel: Slots.BestModel ?? "",
        QuickTranslateModel: Slots.QuickTranslateModel ?? "",
        BasicProvider: Slots.BasicProvider ?? "",
        StandardProvider: Slots.StandardProvider ?? "",
        BestProvider: Slots.BestProvider ?? "",
        QuickTranslateProvider: Slots.QuickTranslateProvider ?? "",
        SpeechProvider: Slots.SpeechProvider ?? "",
        SoundProvider: Slots.SoundProvider ?? "",
        SpeechModel: Slots.SpeechModel ?? "",
        SoundModel: Slots.SoundModel ?? "",
        ReasoningEffort: Slots.ReasoningEffort ?? "",
        BasicEffort: Slots.BasicEffort ?? "",
        StandardEffort: Slots.StandardEffort ?? "",
        BestEffort: Slots.BestEffort ?? "",
        QuickTranslateEffort: Slots.QuickTranslateEffort ?? "",
        AutoCheckUpdates: About.AutoCheck,
        ShowNotesAfterUpdate: About.ShowNotesAfterUpdate,
        LogLevel: About.SelectedLogLevel?.Value ?? LogLevel.Normal,
        SpeechUrl: SpeechUrl ?? "",
        SoundVoice: SoundVoice ?? "",
        SoundUrl: SoundUrl ?? "",
        SpeechPricePerMinute: SpeechPricePerMinute ?? 0m,
        SoundPricePerMChars: SoundPricePerMChars ?? 0m,
        CacheSound: CacheSound,
        SoundCacheEntries: SoundCacheEntries ?? 20m,
        Transliteration: Transliteration,
        TransliterationMaxChars: TransliterationMaxChars ?? 400m,
        SidebarWidth: SidebarWidth ?? (decimal)AppSettings.DefaultSidebarWidth,
        Theme: SelectedTheme?.Value ?? ThemeMode.System,
        UiLanguage: SelectedUiLanguage?.Code ?? Loc.SystemCode,
        TransliterationOnSource: TransliterationOnSource,
        TransliterationOnUiLanguage: TransliterationOnUiLanguage,
        SaveExtras: SaveExtras,
        AlternativesCount: AlternativesCount ?? 3m,
        AutoInsights: AutoInsights,
        AutoInsightsMaxChars: AutoInsightsMaxChars ?? AppSettings.DefaultAutoInsightsMaxChars,
        InsightsProvider: Slots.InsightsProvider ?? "",
        InsightsModel: Slots.InsightsModel ?? "",
        InsightsEffort: Slots.InsightsEffort ?? "",
        InsightsMaxWords: InsightsMaxWords ?? AppSettings.DefaultInsightsMaxWords,
        InsightsVariantsPerWord: InsightsVariantsPerWord ?? AppSettings.DefaultInsightsVariantsPerWord,
        InsightsExplanationLanguage: SelectedInsightExplanationLanguage?.Value ?? InsightExplanationLanguage.Ui,
        Temperature: Temperature ?? 0.2m,
        LimitMaxTokens: LimitMaxTokens,
        EffectiveMaxTokens: LimitMaxTokens ? (MaxTokens ?? 4096m) : 0m,
        ChunkLongInput: ChunkLongInput,
        EffectiveChunkThreshold: ChunkLongInput ? (ChunkThreshold ?? TextChunker.LongInputThreshold) : 0m,
        LocalChunkThreshold: LocalChunkThreshold ?? TextChunker.LocalLongInputThreshold,
        TranslateOnlyChangedCloud: TranslateOnlyChangedCloud,
        TranslateOnlyChangedLocal: TranslateOnlyChangedLocal,
        ProxyUrl: ProxyUrl ?? "",
        GlobalHotkeyEnabled: GlobalHotkeyEnabled,
        GlobalHotkey: (hotkeySuspendedByDialog ? suspendedGlobalHotkey : GlobalHotkey) ?? "",
        ContextHotkey: (hotkeySuspendedByDialog ? suspendedContextHotkey : ContextHotkey) ?? "",
        DoubleCopyEnabled: DoubleCopyEnabled,
        QuickTranslateProtectSecrets: QuickTranslateProtectSecrets,
        ProtectSecretsInMainWindow: ProtectSecretsInMainWindow,
        LanguageRulesInQuickTranslate: LanguageRulesInQuickTranslate,
        LanguageRulesInMainWindow: LanguageRulesInMainWindow,
        SecretProtectionLevel: SelectedSecretProtectionLevel?.Value ?? SecretProtectionLevel.Standard,
        SkipSecretCheckForLocalProviders: SkipSecretCheckForLocalProviders,
        QuickTranslateAction: SelectedQuickTranslateAction?.Value ?? QuickTranslateAction.ShowPopup,
        QuickTranslatePinByDefault: QuickTranslatePinByDefault,
        QuickTargetLangIso: SelectedQuickTargetLang?.Iso ?? "",
        QuickFallbackLangIso: SelectedQuickFallbackLang?.Iso ?? "",
        QuickPresetId: SelectedQuickPreset?.Id ?? "",
        QuickTier: SelectedQuickTier?.Value ?? QualityTier.Standard,
        ShowTrayIcon: ShowTrayIcon,
        MinimizeToTray: MinimizeToTray,
        StartInTray: StartInTray);
}
