using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The settings dialog: the speech and display fields and the save / cancel actions. The provider list
/// lives in <see cref="ProvidersViewModel"/>, the model routing and efforts in <see cref="SlotsViewModel"/>.
/// </summary>
public sealed partial class SettingsViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly IThemeApplier? themeApplier;
    readonly ILanguageApplier? languageApplier;
    readonly GlobalHotkeyService? hotkeyService;
    readonly Func<LinuxDesktopCapabilities>? getCapabilities;
    readonly IMacOsPermissionService? macOsPermissions;
    readonly ILinuxDesktopIntegration desktopIntegration;
    readonly bool? isMacOsOverride;
    readonly Action<string?>? hotkeyStatusHandler;
    readonly Action<LinuxDesktopCapabilities>? capabilitiesChangedHandler;
    readonly Action<MacOsPermissionSnapshot>? macOsSnapshotHandler;
    MacOsPermissionSnapshot macOsPermissionsSnapshot;
    LinuxDesktopIntegrationStatus desktopIntegrationStatus;
    internal SettingsService Service => settingsService;

    [ObservableProperty] private string? speechUrl;
    [ObservableProperty] private string? soundVoice;
    [ObservableProperty] private string? soundUrl;
    [ObservableProperty] private decimal? speechPricePerMinute;
    [ObservableProperty] private decimal? soundPricePerMChars;
    [ObservableProperty] private bool cacheSound;
    [ObservableProperty] private decimal? soundCacheEntries;
    [ObservableProperty] private bool transliteration;
    [ObservableProperty] private decimal? transliterationMaxChars;
    [ObservableProperty] private decimal? sidebarWidth;
    [ObservableProperty] private ThemeChoice selectedTheme;
    [ObservableProperty] private UiLanguageChoice selectedUiLanguage;
    [ObservableProperty] private bool transliterationOnSource;
    [ObservableProperty] private bool transliterationOnUiLanguage;
    [ObservableProperty] private bool saveExtras;
    [ObservableProperty] private decimal? alternativesCount;
    [ObservableProperty] private bool autoInsights;
    [ObservableProperty] private decimal? autoInsightsMaxChars;
    [ObservableProperty] private decimal? insightsMaxWords;
    [ObservableProperty] private decimal? insightsVariantsPerWord;
    [ObservableProperty] private InsightExplanationLanguageChoice selectedInsightExplanationLanguage;
    [ObservableProperty] private decimal? temperature;
    [ObservableProperty] private bool limitMaxTokens;
    [ObservableProperty] private decimal? maxTokens;
    [ObservableProperty] private bool chunkLongInput;
    [ObservableProperty] private decimal? chunkThreshold;
    [ObservableProperty] private decimal? localChunkThreshold;
    [ObservableProperty] private bool translateOnlyChangedCloud;
    [ObservableProperty] private bool translateOnlyChangedLocal;
    [ObservableProperty] private string? proxyUrl;
    [ObservableProperty] private bool globalHotkeyEnabled;
    [ObservableProperty] private string globalHotkey = AppSettings.DefaultGlobalHotkey;
    [ObservableProperty] private string contextHotkey = AppSettings.DefaultContextHotkey;
    [ObservableProperty] private bool doubleCopyEnabled;
    [ObservableProperty] private bool quickTranslateProtectSecrets;
    [ObservableProperty] private bool protectSecretsInMainWindow;
    [ObservableProperty] private SecretProtectionLevelChoice selectedSecretProtectionLevel;
    [ObservableProperty] private bool skipSecretCheckForLocalProviders;
    [ObservableProperty] private QuickTranslateActionChoice selectedQuickTranslateAction;
    [ObservableProperty] private bool quickTranslatePinByDefault;
    [ObservableProperty] private LangItem selectedQuickTargetLang;
    [ObservableProperty] private LangItem selectedQuickFallbackLang;
    [ObservableProperty] private QuickPresetChoice selectedQuickPreset;
    [ObservableProperty] private QualityTierChoice selectedQuickTier;
    [ObservableProperty] private bool showTrayIcon;
    [ObservableProperty] private bool minimizeToTray;
    [ObservableProperty] private bool startInTray;
    [ObservableProperty] private bool modelsAdvancedExpanded;
    [ObservableProperty] private bool networkAdvancedExpanded;
    [ObservableProperty] private int settingsTab;
    [ObservableProperty] private string error = "";
    [ObservableProperty] private bool isError = true;
    [ObservableProperty] private bool isDirty;
    [ObservableProperty] private string desktopIntegrationError = "";
    [ObservableProperty] private bool isDesktopIntegrationBusy;

    /// <summary>The Save button says there is something to lose: any persisted field was edited
    /// since the dialog opened or the last successful Save.</summary>
    public string SaveText => IsDirty
        ? Loc.T("Settings_SaveDirty")
        : Loc.T("Settings_Save");

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(SaveText));

    /// <summary>True while the dialog's fields are being loaded or rebuilt from a catalog answer,
    /// so those writes never mark the dialog dirty.</summary>
    bool loading;
    bool isSaving;
    bool disposed;
    bool themePreviewed;
    bool languagePreviewed;
    bool suppressRollbackOnDispose;
    ThemeMode savedTheme;
    string savedUiLanguage;
    bool hotkeySuspendedByDialog;
    string? suspendedGlobalHotkey;
    string? suspendedContextHotkey;
    string? lastSoundModel;
    string? lastSoundProvider;
    ProviderRow? lastSoundRow;

    public sealed class ThemeChoice(ThemeMode value, string labelKey) : LocChoice<ThemeMode>(value, labelKey);

    public static IReadOnlyList<ThemeChoice> ThemeChoices { get; } =
    [
        new(ThemeMode.System, "Settings_Display_Theme_System"),
        new(ThemeMode.Light, "Settings_Display_Theme_Light"),
        new(ThemeMode.Dark, "Settings_Display_Theme_Dark"),
    ];

    public sealed class UiLanguageChoice(string code, string? labelKey, string? fixedLabel = null)
        : LocChoice<string>(code, labelKey, fixedLabel)
    {
        public string Code => Value;
    }

    public static IReadOnlyList<UiLanguageChoice> UiLanguageChoices { get; } =
    [
        new(Loc.SystemCode, "Settings_Display_Language_System"),
        .. Loc.Supported.Select(o => new UiLanguageChoice(o.Code, null, o.NativeName)),
    ];

    public sealed class QuickTranslateActionChoice(QuickTranslateAction value, string labelKey)
        : LocChoice<QuickTranslateAction>(value, labelKey);

    public static IReadOnlyList<QuickTranslateActionChoice> QuickTranslateActionChoices { get; } =
    [
        new(QuickTranslateAction.ShowPopup, "Settings_Display_QuickAction_Popup"),
        new(QuickTranslateAction.PasteResult, "Settings_Display_QuickAction_Paste"),
    ];

    public sealed class SecretProtectionLevelChoice(SecretProtectionLevel value, string labelKey)
        : LocChoice<SecretProtectionLevel>(value, labelKey);

    public static IReadOnlyList<SecretProtectionLevelChoice> SecretProtectionLevelChoices { get; } =
    [
        new(SecretProtectionLevel.Standard, "Settings_Security_Level_Standard"),
        new(SecretProtectionLevel.Strict, "Settings_Security_Level_Strict"),
        new(SecretProtectionLevel.Off, "Settings_Security_Level_Off"),
    ];

    public sealed class QualityTierChoice(QualityTier value, string labelKey)
        : LocChoice<QualityTier>(value, labelKey);

    public static IReadOnlyList<QualityTierChoice> QuickTierChoices { get; } =
    [
        new(QualityTier.Basic, "Tier_Basic"),
        new(QualityTier.Standard, "Tier_Standard"),
        new(QualityTier.Best, "Tier_Best"),
    ];

    public sealed class InsightExplanationLanguageChoice(InsightExplanationLanguage value, string labelKey)
        : LocChoice<InsightExplanationLanguage>(value, labelKey);

    public static IReadOnlyList<InsightExplanationLanguageChoice> InsightExplanationLanguageChoices { get; } =
    [
        new(InsightExplanationLanguage.Ui, "Settings_Translation_Insights_LangUi"),
        new(InsightExplanationLanguage.Source, "Settings_Translation_Insights_LangSource"),
        new(InsightExplanationLanguage.Target, "Settings_Translation_Insights_LangTarget"),
        new(InsightExplanationLanguage.English, "Settings_Translation_Insights_LangEnglish"),
    ];

    public IReadOnlyList<LangItem> QuickTargetLangChoices { get; }
    public IReadOnlyList<LangItem> QuickFallbackLangChoices { get; }
    public ObservableCollection<QuickPresetChoice> QuickPresetChoices { get; }

    public bool IsExactFidelity => Temperature == 0.0m;
    public bool IsBalancedFidelity => Temperature == 0.2m;
    public bool IsNaturalFidelity => Temperature == 0.6m;
    public bool IsCreativeFidelity => Temperature == 1.0m;

    public bool ShowHighCreativityWarning => (Temperature ?? 0.2m) > 1.0m;

    public bool ShowEffortOverridesFidelity =>
        !string.IsNullOrWhiteSpace(Slots.ReasoningEffort) ||
        !string.IsNullOrWhiteSpace(Slots.BasicEffort) ||
        !string.IsNullOrWhiteSpace(Slots.StandardEffort) ||
        !string.IsNullOrWhiteSpace(Slots.BestEffort);

    partial void OnTemperatureChanged(decimal? value)
    {
        OnPropertyChanged(nameof(IsExactFidelity));
        OnPropertyChanged(nameof(IsBalancedFidelity));
        OnPropertyChanged(nameof(IsNaturalFidelity));
        OnPropertyChanged(nameof(IsCreativeFidelity));
        OnPropertyChanged(nameof(ShowHighCreativityWarning));
    }

    public bool AnySecretProtectionEnabled => QuickTranslateProtectSecrets || ProtectSecretsInMainWindow;

    public bool IsSecretDetectionActive =>
        AnySecretProtectionEnabled && SelectedSecretProtectionLevel?.Value != SecretProtectionLevel.Off;

    partial void OnQuickTranslateProtectSecretsChanged(bool value)
    {
        OnPropertyChanged(nameof(AnySecretProtectionEnabled));
        OnPropertyChanged(nameof(IsSecretDetectionActive));
    }

    partial void OnProtectSecretsInMainWindowChanged(bool value)
    {
        OnPropertyChanged(nameof(AnySecretProtectionEnabled));
        OnPropertyChanged(nameof(IsSecretDetectionActive));
    }

    partial void OnSelectedSecretProtectionLevelChanged(SecretProtectionLevelChoice value) =>
        OnPropertyChanged(nameof(IsSecretDetectionActive));

    [RelayCommand] void SelectExactFidelity() => SelectFidelity(0.0m);
    [RelayCommand] void SelectBalancedFidelity() => SelectFidelity(0.2m);
    [RelayCommand] void SelectNaturalFidelity() => SelectFidelity(0.6m);
    [RelayCommand] void SelectCreativeFidelity() => SelectFidelity(1.0m);

    void SelectFidelity(decimal value)
    {
        Temperature = value;
        // A toggle button writes IsChecked locally when clicked, so republish even if the value did not change.
        OnPropertyChanged(nameof(IsExactFidelity));
        OnPropertyChanged(nameof(IsBalancedFidelity));
        OnPropertyChanged(nameof(IsNaturalFidelity));
        OnPropertyChanged(nameof(IsCreativeFidelity));
    }

    partial void OnLimitMaxTokensChanged(bool value)
    {
        if (!loading && value && (MaxTokens ?? 0m) <= 0m)
            MaxTokens = 4096;
    }

    partial void OnChunkLongInputChanged(bool value)
    {
        if (!loading && value && (ChunkThreshold ?? 0m) < 500m)
            ChunkThreshold = TextChunker.LongInputThreshold;
    }

    // the persisted fields of this VM; Error/IsError/IsDirty/SettingsTab and the URL hints are not edits
    static readonly HashSet<string> EditableProperties = new(StringComparer.Ordinal)
    {
        nameof(SpeechUrl), nameof(SoundVoice), nameof(SoundUrl), nameof(SpeechPricePerMinute),
        nameof(SoundPricePerMChars), nameof(CacheSound), nameof(SoundCacheEntries), nameof(Transliteration),
        nameof(TransliterationMaxChars), nameof(SidebarWidth), nameof(SelectedTheme), nameof(SelectedUiLanguage), nameof(TransliterationOnSource),
        nameof(TransliterationOnUiLanguage),
        nameof(SaveExtras), nameof(AlternativesCount), nameof(AutoInsights), nameof(AutoInsightsMaxChars),
        nameof(InsightsMaxWords), nameof(InsightsVariantsPerWord), nameof(SelectedInsightExplanationLanguage),
        nameof(Temperature), nameof(LimitMaxTokens), nameof(MaxTokens),
        nameof(ChunkLongInput), nameof(ChunkThreshold), nameof(LocalChunkThreshold),
        nameof(TranslateOnlyChangedCloud), nameof(TranslateOnlyChangedLocal), nameof(ProxyUrl),
        nameof(GlobalHotkeyEnabled), nameof(GlobalHotkey), nameof(ContextHotkey), nameof(DoubleCopyEnabled), nameof(QuickTranslateProtectSecrets),
        nameof(ProtectSecretsInMainWindow), nameof(SelectedSecretProtectionLevel), nameof(SkipSecretCheckForLocalProviders),
        nameof(SelectedQuickTranslateAction), nameof(QuickTranslatePinByDefault),
        nameof(SelectedQuickTargetLang), nameof(SelectedQuickFallbackLang), nameof(SelectedQuickPreset), nameof(SelectedQuickTier),
        nameof(ShowTrayIcon), nameof(MinimizeToTray), nameof(StartInTray),
    };

    // the persisted slot pickers on the Models and Quick Translate tabs, plus the insights one on Translation (EffortHint and friends are computed, not edits)
    static readonly HashSet<string> EditableSlotProperties = new(StringComparer.Ordinal)
    {
        nameof(SlotsViewModel.BasicModel), nameof(SlotsViewModel.StandardModel), nameof(SlotsViewModel.BestModel),
        nameof(SlotsViewModel.QuickTranslateModel),
        nameof(SlotsViewModel.BasicProvider), nameof(SlotsViewModel.StandardProvider), nameof(SlotsViewModel.BestProvider),
        nameof(SlotsViewModel.QuickTranslateProvider),
        nameof(SlotsViewModel.SpeechProvider), nameof(SlotsViewModel.SoundProvider),
        nameof(SlotsViewModel.SpeechModel), nameof(SlotsViewModel.SoundModel),
        nameof(SlotsViewModel.ReasoningEffort), nameof(SlotsViewModel.BasicEffort),
        nameof(SlotsViewModel.StandardEffort), nameof(SlotsViewModel.BestEffort),
        nameof(SlotsViewModel.QuickTranslateEffort),
        nameof(SlotsViewModel.InsightsModel), nameof(SlotsViewModel.InsightsProvider), nameof(SlotsViewModel.InsightsEffort),
    };

    /// <summary>Any edit to a persisted field updates the dirty state against the baseline memento.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!loading && e.PropertyName is { } name && EditableProperties.Contains(name))
        {
            if (hotkeySuspendedByDialog && name is nameof(GlobalHotkey) or nameof(ContextHotkey))
                return;
            RefreshDirty();
        }
    }

    /// <summary>Provider-row edits arrive through these callbacks; catalog answers do not.</summary>
    void MarkDirty() => RefreshDirty();

    void RefreshDirty()
    {
        if (loading || baseline is null) return;
        IsDirty = CaptureSnapshot() != baseline;
        ClearFooterError();
    }

    /// <summary>Builds a temporary guarded HttpClient when the draft ProxyUrl differs from the saved one,
    /// so provider Test / Reload works behind a newly entered proxy before Save.</summary>
    internal HttpClient? CreateProxyOverrideHttpClient(out string? proxyError)
    {
        proxyError = null;
        var draft = ProxyUrl?.Trim() ?? "";
        var saved = settingsService.Settings.ProxyUrl?.Trim() ?? "";
        if (string.Equals(draft, saved, StringComparison.Ordinal))
            return null;
        if (draft.Length > 0 && !ProviderHttp.TryParseProxyUri(draft, out _))
        {
            proxyError = Loc.T("Validation_ProxyInvalid");
            return null;
        }
        return AppServices.CreateHttpClientForProxy(draft);
    }

    /// <summary>One footer status line: red only when <paramref name="error"/> (the default - a
    /// refusal or a failed action), muted hint color for confirmations like a saved export.</summary>
    public void Say(string message, bool error = true)
    {
        Error = message;
        IsError = error;
    }

    void ClearFooterError()
    {
        if (IsError && !string.IsNullOrEmpty(Error))
            Say("");
    }

    /// <summary>The providers tab: the rows, their listings and the reload that fills the pickers.</summary>
    public ProvidersViewModel Providers { get; }

    /// <summary>The models tab: the per-slot routing and the reasoning efforts.</summary>
    public SlotsViewModel Slots { get; }

    /// <summary>The profiles tab: the named data directories and the switch / create actions.</summary>
    public ProfilesViewModel Profiles { get; }

    /// <summary>The presets tab: rename, reorder, import and export of the named option bundles.</summary>
    public PresetsViewModel Presets { get; }

    /// <summary>The glossary tab: structured terminology rules per profile and language pair.</summary>
    public GlossaryViewModel Glossary { get; }

    /// <summary>The about tab: the build, its links and the update check.</summary>
    public AboutViewModel About { get; }

    /// <summary>Voices the selected speech model publishes, else the OpenAI-compatible names.</summary>
    public BatchObservableCollection<string> SoundVoices { get; } = [];

    /// <summary>One custom HTTP header row in the Network &amp; headers section.</summary>
    public sealed partial class CustomHeaderRow : Observable
    {
        readonly SettingsViewModel owner;

        internal CustomHeaderRow(SettingsViewModel owner, string? name, string? value)
        {
            this.owner = owner;
            this.name = name;
            this.value = value;
        }

        [ObservableProperty] private string? name;
        [ObservableProperty] private string? value;

        partial void OnNameChanged(string? value) => owner.MarkDirty();
        partial void OnValueChanged(string? value) => owner.MarkDirty();

        [RelayCommand]
        void Remove() => owner.RemoveCustomHeader(this);
    }

    public ObservableCollection<CustomHeaderRow> CustomHeaders { get; } = [];

    /// <summary>One auto-detect language routing rule row: when detected source matches Source, route to Target.</summary>
    public sealed partial class LanguageRouteRuleRow : Observable
    {
        readonly SettingsViewModel owner;
        bool adjusting;

        internal LanguageRouteRuleRow(SettingsViewModel owner, LangItem? source, LangItem? target, bool enabled = true)
        {
            this.owner = owner;
            this.source = source;
            this.target = target;
            this.enabled = enabled;
        }

        public IReadOnlyList<LangItem> SourceLanguages => owner.RouteRuleSourceLanguages;
        public IReadOnlyList<LangItem> TargetLanguages => owner.RouteRuleLanguages;

        [ObservableProperty] private bool enabled;
        [ObservableProperty] private LangItem? source;
        [ObservableProperty] private LangItem? target;

        partial void OnEnabledChanged(bool value) => owner.MarkDirty();

        partial void OnSourceChanged(LangItem? oldValue, LangItem? newValue)
        {
            if (!adjusting && newValue is not null && Target is not null &&
                string.Equals(newValue.Iso, Target.Iso, StringComparison.OrdinalIgnoreCase))
            {
                adjusting = true;
                try
                {
                    var swap = oldValue is not null &&
                               !string.Equals(oldValue.Iso, newValue.Iso, StringComparison.OrdinalIgnoreCase) &&
                               !string.Equals(oldValue.Iso, AppSettings.AnyOtherLanguageIso, StringComparison.OrdinalIgnoreCase)
                        ? TargetLanguages.FirstOrDefault(l => string.Equals(l.Iso, oldValue.Iso, StringComparison.OrdinalIgnoreCase))
                        : null;
                    Target = swap ?? PickPreferredLanguage(TargetLanguages, excludeIso: newValue.Iso, owner.settingsService.Settings.FavoriteLanguages);
                }
                finally { adjusting = false; }
            }
            owner.MarkDirty();
        }

        partial void OnTargetChanged(LangItem? oldValue, LangItem? newValue)
        {
            if (!adjusting && newValue is not null && Source is not null &&
                string.Equals(newValue.Iso, Source.Iso, StringComparison.OrdinalIgnoreCase))
            {
                adjusting = true;
                try
                {
                    var swap = oldValue is not null &&
                               !string.Equals(oldValue.Iso, newValue.Iso, StringComparison.OrdinalIgnoreCase)
                        ? SourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, oldValue.Iso, StringComparison.OrdinalIgnoreCase))
                        : null;
                    Source = swap ?? PickPreferredLanguage(SourceLanguages, excludeIso: newValue.Iso, owner.settingsService.Settings.FavoriteLanguages);
                }
                finally { adjusting = false; }
            }
            owner.MarkDirty();
        }

        internal void RefreshLanguages()
        {
            var srcIso = Source?.Iso;
            var tgtIso = Target?.Iso;
            OnPropertyChanged(nameof(SourceLanguages));
            OnPropertyChanged(nameof(TargetLanguages));
            adjusting = true;
            try
            {
                if (srcIso is not null)
                    Source = SourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, srcIso, StringComparison.OrdinalIgnoreCase)) ?? Source;
                if (tgtIso is not null)
                    Target = TargetLanguages.FirstOrDefault(l => string.Equals(l.Iso, tgtIso, StringComparison.OrdinalIgnoreCase)) ?? Target;
            }
            finally { adjusting = false; }
        }

        [RelayCommand]
        void Remove() => owner.RemoveLanguageRouteRule(this);
    }

    [ObservableProperty] private bool languageRulesInQuickTranslate = true;
    [ObservableProperty] private bool languageRulesInMainWindow = true;
    public bool AnyLanguageRulesEnabled => LanguageRulesInQuickTranslate || LanguageRulesInMainWindow;

    partial void OnLanguageRulesInQuickTranslateChanged(bool value)
    {
        OnPropertyChanged(nameof(AnyLanguageRulesEnabled));
        MarkDirty();
    }

    partial void OnLanguageRulesInMainWindowChanged(bool value)
    {
        OnPropertyChanged(nameof(AnyLanguageRulesEnabled));
        MarkDirty();
    }

    public IReadOnlyList<LangItem> RouteRuleSourceLanguages { get; private set; } = [];
    public IReadOnlyList<LangItem> RouteRuleLanguages { get; private set; } = [];
    public ObservableCollection<LanguageRouteRuleRow> LanguageRouteRules { get; } = [];

    /// <summary>Stand-in for a provider that publishes no voice list: the OpenAI names.</summary>
    static readonly string[] FallbackVoices = ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer", "verse"];

    /// <summary>No provider on file: the dialog presents itself as first-run setup.</summary>
    public bool IsFirstRun { get; }

    /// <summary>True when the Experimental tab is visible: exclusively in Hakata Midnight builds, after first-run setup.</summary>
    public bool ShowExperimentalTab => About.IsBeta && !IsFirstRun;

    public string WindowTitle => IsFirstRun ? Loc.T("Settings_Title_FirstRun") : Loc.T("Settings_Title");
    public string CancelText => IsFirstRun ? Loc.T("Settings_Cancel_FirstRun") : Loc.T("Settings_Cancel");

    /// <summary>The dialog owns no window reference: it asks whoever wired it up to close.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Raised when the About tab discovers, clears, or ignores an available update.</summary>
    internal event Action<UpdateResponse?>? DiscoveredUpdateChanged;

    /// <summary>Raised when a save applied the new settings live but could not persist them: the header
    /// model label is stale until republished the way RefreshProviderLabel does after a successful write.</summary>
    public event Action? LabelRefreshRequested;

    LinuxDesktopCapabilities CurrentCapabilities
    {
        get
        {
            if (getCapabilities is not null)
                return getCapabilities();
            var caps = LinuxSession.CurrentCapabilities;
            if (IsMacOs && macOsPermissions is not null)
            {
                var accGranted = macOsPermissionsSnapshot.Accessibility.State == MacOsPermissionState.Granted;
                return caps with
                {
                    DisplayServer = LinuxDisplayServer.None,
                    GlobalShortcutsSupported = true,
                    CanMonitorDoubleCopy = true,
                    CanSynthesizeInput = accGranted,
                    TrayWatcherAvailable = true,
                };
            }
            return caps;
        }
    }

    public bool IsMacOs => isMacOsOverride ?? OperatingSystem.IsMacOS();
    public bool IsNotMacOs => !IsMacOs;

    public MacOsPermissionSnapshot MacOsPermissions => macOsPermissionsSnapshot;
    public MacOsPermissionStatus AccessibilityPermission => macOsPermissionsSnapshot.Accessibility;
    public MacOsPermissionStatus MicrophonePermission => macOsPermissionsSnapshot.Microphone;
    public MacOsPermissionStatus KeychainPermission => macOsPermissionsSnapshot.Keychain;

    public string AccessibilityStateLabel => FormatPermissionState(AccessibilityPermission);
    public string MicrophoneStateLabel => FormatPermissionState(MicrophonePermission);
    public string KeychainStateLabel => FormatPermissionState(KeychainPermission);

    public bool IsAccessibilityGranted => AccessibilityPermission.State == MacOsPermissionState.Granted;
    public bool CanRequestAccessibility => AccessibilityPermission.CanRequestInline;
    public bool CanOpenAccessibilitySettings => AccessibilityPermission.CanOpenSettings;
    public bool IsMicrophoneGranted => MicrophonePermission.State == MacOsPermissionState.Granted;
    public bool CanRequestMicrophone => MicrophonePermission.CanRequestInline;
    public bool CanOpenMicrophoneSettings => MicrophonePermission.CanOpenSettings;
    public string MicrophonePermissionDetail => ResolveMicrophonePermissionDetail(MicrophonePermission);
    public bool HasMicrophonePermissionDetail => !string.IsNullOrEmpty(MicrophonePermissionDetail);
    public bool IsKeychainGranted => KeychainPermission.State == MacOsPermissionState.Granted;
    public string KeychainStatusDetail => ResolveKeychainStatusDetail(KeychainPermission);

    string? globalHotkeyDisplayDraft;
    bool settingGlobalHotkeyDisplay;
    string? contextHotkeyDisplayDraft;
    bool settingContextHotkeyDisplay;

    string FormatHotkeyDisplay(string? draft, string canonical) =>
        draft ?? (IsMacOs ? GlobalHotkeyParser.FormatDisplay(canonical, isMacOs: true) : canonical);

    void SetHotkeyDisplay(
        string? value,
        string currentCanonical,
        Action<string> setCanonical,
        ref string? draft,
        ref bool setting,
        string displayPropertyName)
    {
        var raw = value ?? "";
        var parsedCanonical = IsMacOs && GlobalHotkeyParser.TryParse(raw, out var binding, out _) && binding is not null
            ? binding.Canonical
            : raw;
        if (string.Equals(FormatHotkeyDisplay(draft, currentCanonical), raw, StringComparison.Ordinal) &&
            string.Equals(currentCanonical, parsedCanonical, StringComparison.Ordinal))
            return;

        setting = true;
        try
        {
            draft = raw;
            setCanonical(parsedCanonical);
        }
        finally
        {
            setting = false;
        }
        OnPropertyChanged(displayPropertyName);
    }

    void CommitHotkeyDisplay(ref string? draft, string displayPropertyName)
    {
        if (draft is null)
            return;
        draft = null;
        OnPropertyChanged(displayPropertyName);
    }

    void HandleCanonicalHotkeyChanged(ref string? draft, bool setting, string displayPropertyName)
    {
        if (!setting)
            draft = null;
        OnPropertyChanged(displayPropertyName);
    }

    public string GlobalHotkeyDisplay
    {
        get => FormatHotkeyDisplay(globalHotkeyDisplayDraft, GlobalHotkey);
        set => SetHotkeyDisplay(value, GlobalHotkey, v => GlobalHotkey = v, ref globalHotkeyDisplayDraft, ref settingGlobalHotkeyDisplay, nameof(GlobalHotkeyDisplay));
    }

    internal void CommitGlobalHotkeyDisplay() =>
        CommitHotkeyDisplay(ref globalHotkeyDisplayDraft, nameof(GlobalHotkeyDisplay));

    partial void OnGlobalHotkeyChanged(string value) =>
        HandleCanonicalHotkeyChanged(ref globalHotkeyDisplayDraft, settingGlobalHotkeyDisplay, nameof(GlobalHotkeyDisplay));

    public string ContextHotkeyDisplay
    {
        get => FormatHotkeyDisplay(contextHotkeyDisplayDraft, ContextHotkey);
        set => SetHotkeyDisplay(value, ContextHotkey, v => ContextHotkey = v, ref contextHotkeyDisplayDraft, ref settingContextHotkeyDisplay, nameof(ContextHotkeyDisplay));
    }

    internal void CommitContextHotkeyDisplay() =>
        CommitHotkeyDisplay(ref contextHotkeyDisplayDraft, nameof(ContextHotkeyDisplay));

    partial void OnContextHotkeyChanged(string value) =>
        HandleCanonicalHotkeyChanged(ref contextHotkeyDisplayDraft, settingContextHotkeyDisplay, nameof(ContextHotkeyDisplay));

    [RelayCommand]
    void ClearContextHotkey() => ContextHotkey = "";

    public string ShortcutDescription => IsMacOs
        ? Loc.T("Settings_Display_Shortcut_Desc_MacOs")
        : Loc.T("Settings_Display_Shortcut_Desc");
    public string ShortcutPlaceholder => IsMacOs
        ? Loc.T("Settings_Display_Shortcut_Placeholder_MacOs")
        : Loc.T("Settings_Display_Shortcut_Placeholder");
    public string DoubleCopyTitle => IsMacOs
        ? Loc.T("Settings_Display_DoubleCopy_Title_MacOs")
        : Loc.T("Settings_Display_DoubleCopy_Title");
    public string DoubleCopyDesc => IsMacOs
        ? Loc.T("Settings_Display_DoubleCopy_Desc_MacOs")
        : Loc.T("Settings_Display_DoubleCopy_Desc");
    public string DoubleCopyTip => IsMacOs
        ? Loc.T("Settings_Display_DoubleCopy_Tip_MacOs")
        : Loc.T("Settings_Display_DoubleCopy_Tip");
    public string TraySectionHeader => IsMacOs
        ? Loc.T("Settings_Display_Tray_Header_MacOs")
        : Loc.T("Settings_Display_Tray_Header");
    public string ShowTrayTitle => IsMacOs
        ? Loc.T("Settings_Display_ShowTray_Title_MacOs")
        : Loc.T("Settings_Display_ShowTray_Title");
    public string ShowTrayDesc => IsMacOs
        ? Loc.T("Settings_Display_ShowTray_Desc_MacOs")
        : Loc.T("Settings_Display_ShowTray_Desc");
    public string ShowTrayTip => IsMacOs
        ? Loc.T("Settings_Display_ShowTray_Tip_MacOs")
        : Loc.T("Settings_Display_ShowTray_Tip");
    public string MinimizeToTrayTitle => IsMacOs
        ? Loc.T("Settings_Display_MinToTray_Title_MacOs")
        : Loc.T("Settings_Display_MinToTray_Title");
    public string MinimizeToTrayDesc => IsMacOs
        ? Loc.T("Settings_Display_MinToTray_Desc_MacOs")
        : Loc.T("Settings_Display_MinToTray_Desc");
    public string MinimizeToTrayTip => IsMacOs
        ? Loc.T("Settings_Display_MinToTray_Tip_MacOs")
        : Loc.T("Settings_Display_MinToTray_Tip");
    public string StartInTrayTitle => IsMacOs
        ? Loc.T("Settings_Display_StartInTray_Title_MacOs")
        : Loc.T("Settings_Display_StartInTray_Title");
    public string StartInTrayDesc => IsMacOs
        ? Loc.T("Settings_Display_StartInTray_Desc_MacOs")
        : Loc.T("Settings_Display_StartInTray_Desc");
    public string StartInTrayTip => IsMacOs
        ? Loc.T("Settings_Display_StartInTray_Tip_MacOs")
        : Loc.T("Settings_Display_StartInTray_Tip");

    internal static bool ComputeShowPlatformHotkeyNotice(LinuxDesktopCapabilities caps) =>
        !caps.GlobalShortcutsSupported || !caps.CanMonitorDoubleCopy || !caps.CanSynthesizeInput;

    internal static string ResolvePlatformHotkeyNoticeText(LinuxDesktopCapabilities caps)
    {
        if (!ComputeShowPlatformHotkeyNotice(caps))
            return "";

        if (caps.DisplayServer == LinuxDisplayServer.Wayland)
        {
            if (!caps.GlobalShortcutsSupported)
                return Loc.T("Settings_Quick_WaylandPortalNotice");
            if (!caps.CanMonitorDoubleCopy)
                return Loc.T("Settings_Quick_WaylandNoDataControlNotice");
            if (!caps.CanSynthesizeInput)
                return Loc.T("Settings_Quick_WaylandLimitedPasteNotice");
        }

        if (caps.DisplayServer is LinuxDisplayServer.X11 or LinuxDisplayServer.Headless)
            return Loc.T("Settings_Quick_LinuxNonWaylandNotice");

        return Loc.T("Settings_Quick_MacOsNotice");
    }

    internal static string ResolveDesktopIntegrationNoticeText(LinuxDesktopIntegrationStatus status, LinuxDesktopCapabilities caps)
    {
        if (status.NeedsNewLogin && !caps.ShellExtensionAvailable)
            return Loc.T("Settings_Quick_ShellExtension_NoticeNewLogin");

        var text = status.IsInstalled
            ? Loc.T("Settings_Quick_DesktopIntegration_NoticeInstalled")
            : Loc.T("Settings_Quick_DesktopIntegration_NoticeMissing");
        return status.NeedsShellExtension
            ? $"{text}\n\n{Loc.T("Settings_Quick_ShellExtension_NoticeMissing")}"
            : text;
    }

    public bool IsGlobalHotkeySupported => CurrentCapabilities.GlobalShortcutsSupported;
    public bool IsDoubleCopySupported => CurrentCapabilities.CanMonitorDoubleCopy;
    public bool IsQuickTriggerSupported => IsGlobalHotkeySupported || IsDoubleCopySupported;
    public bool ShowPlatformHotkeyNotice => ComputeShowPlatformHotkeyNotice(CurrentCapabilities);
    public bool ShowWindowsOnlyHotkeyNotice => ShowPlatformHotkeyNotice;
    public string PlatformHotkeyNoticeText => ResolvePlatformHotkeyNoticeText(CurrentCapabilities);
    public bool ShowTrayHostNotice =>
        CurrentCapabilities.DisplayServer is LinuxDisplayServer.Wayland or LinuxDisplayServer.X11 &&
        !CurrentCapabilities.TrayWatcherAvailable;
    public string TrayHostNoticeText => Loc.T("Settings_Display_TrayHostMissingNotice");
    public bool CanEditGlobalHotkey => IsGlobalHotkeySupported && GlobalHotkeyEnabled;
    public string? HotkeyRegistrationError =>
        hotkeyService is { IsWaylandDesktopIntegrationMissing: true } ? null : hotkeyService?.RegistrationError;
    public bool HasHotkeyRegistrationError => !string.IsNullOrEmpty(HotkeyRegistrationError);

    public bool ShowWaylandDesktopIntegration => CurrentCapabilities.DisplayServer == LinuxDisplayServer.Wayland;
    public bool IsDesktopIntegrationInstalled => desktopIntegrationStatus.IsInstalled;
    public bool IsDesktopIntegrationManaged => desktopIntegrationStatus.IsManagedByHakata;
    public bool CanInstallDesktopIntegration =>
        ShowWaylandDesktopIntegration &&
        !IsDesktopIntegrationBusy &&
        (!IsDesktopIntegrationInstalled ||
         (IsDesktopIntegrationManaged && desktopIntegrationStatus.NeedsExecRefresh) ||
         desktopIntegrationStatus.NeedsShellExtension);
    public bool CanRemoveDesktopIntegration =>
        ShowWaylandDesktopIntegration &&
        !IsDesktopIntegrationBusy &&
        IsDesktopIntegrationInstalled &&
        IsDesktopIntegrationManaged;
    public string DesktopIntegrationStatusText => !IsDesktopIntegrationInstalled
        ? Loc.T("Settings_Quick_DesktopIntegration_StatusMissing")
        : IsDesktopIntegrationManaged
            ? Loc.T("Settings_Quick_DesktopIntegration_StatusInstalled")
            : Loc.T("Settings_Quick_DesktopIntegration_StatusExternal");
    public string DesktopIntegrationNoticeText =>
        ResolveDesktopIntegrationNoticeText(desktopIntegrationStatus, CurrentCapabilities);
    public bool HasDesktopIntegrationError => !string.IsNullOrEmpty(DesktopIntegrationError);

    partial void OnDesktopIntegrationErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasDesktopIntegrationError));

    partial void OnIsDesktopIntegrationBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstallDesktopIntegration));
        OnPropertyChanged(nameof(CanRemoveDesktopIntegration));
    }

    partial void OnGlobalHotkeyEnabledChanged(bool value) => OnPropertyChanged(nameof(CanEditGlobalHotkey));
    partial void OnSelectedQuickTierChanged(QualityTierChoice value) => Slots?.OnQuickTranslateFallbackChanged();

    internal void SuspendGlobalHotkey()
    {
        if (!hotkeySuspendedByDialog)
        {
            suspendedGlobalHotkey = GlobalHotkey;
            suspendedContextHotkey = ContextHotkey;
            hotkeySuspendedByDialog = true;
        }
        hotkeyService?.SuspendHotkey();
    }

    internal void ResumeGlobalHotkey()
    {
        if (!hotkeySuspendedByDialog) return;
        hotkeySuspendedByDialog = false;
        suspendedGlobalHotkey = null;
        suspendedContextHotkey = null;
        hotkeyService?.ResumeHotkey();
        RefreshDirty();
    }

    void OnHotkeyRegistrationStatusChanged(string? _)
    {
        OnPropertyChanged(nameof(HotkeyRegistrationError));
        OnPropertyChanged(nameof(HasHotkeyRegistrationError));
    }

    public SettingsViewModel(SettingsService settingsService)
        : this(settingsService, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, ownsHttp: true,
            themeApplier: null, profileSwitcher: null, languageApplier: null, hotkeyService: null,
            getCapabilities: null, macOsPermissions: null, isMacOsOverride: null, desktopIntegration: null) { }

    public SettingsViewModel(SettingsService settingsService, HttpClient http,
        IThemeApplier? themeApplier = null, IProfileSwitcher? profileSwitcher = null,
        ILanguageApplier? languageApplier = null, GlobalHotkeyService? hotkeyService = null,
        Func<LinuxDesktopCapabilities>? getCapabilities = null,
        IMacOsPermissionService? macOsPermissions = null,
        bool? isMacOsOverride = null,
        ILinuxDesktopIntegration? desktopIntegration = null)
        : this(settingsService, http, ownsHttp: false, themeApplier, profileSwitcher, languageApplier,
            hotkeyService, getCapabilities, macOsPermissions, isMacOsOverride, desktopIntegration) { }

    internal SettingsViewModel(SettingsService settingsService, HttpClient http, AppMetadata metadata)
        : this(settingsService, http, ownsHttp: false, themeApplier: null, profileSwitcher: null,
            languageApplier: null, hotkeyService: null, getCapabilities: null, macOsPermissions: null,
            isMacOsOverride: null, desktopIntegration: null, appMetadata: metadata) { }

    SettingsViewModel(SettingsService settingsService, HttpClient http, bool ownsHttp,
        IThemeApplier? themeApplier, IProfileSwitcher? profileSwitcher, ILanguageApplier? languageApplier,
        GlobalHotkeyService? hotkeyService, Func<LinuxDesktopCapabilities>? getCapabilities,
        IMacOsPermissionService? macOsPermissions, bool? isMacOsOverride,
        ILinuxDesktopIntegration? desktopIntegration, AppMetadata? appMetadata = null)
    {
        loading = true;
        this.settingsService = settingsService;
        this.http = http;
        this.ownsHttp = ownsHttp;
        this.themeApplier = themeApplier;
        this.languageApplier = languageApplier;
        this.hotkeyService = hotkeyService;
        this.getCapabilities = getCapabilities;
        this.macOsPermissions = macOsPermissions;
        this.desktopIntegration = desktopIntegration ?? new LinuxDesktopIntegration();
        this.isMacOsOverride = isMacOsOverride;
        desktopIntegrationStatus = this.desktopIntegration.GetStatus();
        macOsPermissionsSnapshot = macOsPermissions is not null
            ? macOsPermissions.GetSnapshot()
            : CreateDefaultMacOsSnapshot();
        if (macOsPermissions is not null)
        {
            var weakSelf = new WeakReference<SettingsViewModel>(this);
            Action<MacOsPermissionSnapshot>? snapshotHandler = null;
            snapshotHandler = snapshot =>
            {
                if (weakSelf.TryGetTarget(out var self))
                    self.OnMacOsPermissionSnapshotChanged(snapshot);
                else
                    macOsPermissions.SnapshotChanged -= snapshotHandler;
            };
            macOsSnapshotHandler = snapshotHandler;
            macOsPermissions.SnapshotChanged += snapshotHandler;
        }
        if (hotkeyService is not null)
        {
            var weakSelf = new WeakReference<SettingsViewModel>(this);
            Action<string?>? handler = null;
            handler = _ =>
            {
                if (weakSelf.TryGetTarget(out var self))
                    self.OnHotkeyRegistrationStatusChanged(null);
                else
                    hotkeyService.RegistrationStatusChanged -= handler;
            };
            hotkeyStatusHandler = handler;
            hotkeyService.RegistrationStatusChanged += handler;
        }
        {
            var weakSelf = new WeakReference<SettingsViewModel>(this);
            Action<LinuxDesktopCapabilities>? capHandler = null;
            capHandler = _ =>
            {
                if (weakSelf.TryGetTarget(out var self))
                    self.OnLinuxCapabilitiesChanged();
                else
                    LinuxSession.CapabilitiesChanged -= capHandler;
            };
            capabilitiesChangedHandler = capHandler;
            LinuxSession.CapabilitiesChanged += capHandler;
        }
        var settings = settingsService.Settings;
        savedTheme = settings.Theme;
        savedUiLanguage = settings.UiLanguage;
        speechUrl = settings.SpeechUrl;
        soundVoice = settings.SoundVoice;
        soundUrl = settings.SoundUrl;
        speechPricePerMinute = (decimal)settings.SpeechPricePerMinute;
        soundPricePerMChars = (decimal)settings.SoundPricePerMChars;
        cacheSound = settings.CacheSound;
        soundCacheEntries = settings.SoundCacheEntries;
        transliteration = settings.Transliteration;
        transliterationMaxChars = settings.TransliterationMaxChars;
        transliterationOnSource = settings.TransliterationOnSource;
        transliterationOnUiLanguage = settings.TransliterationOnUiLanguage;
        saveExtras = settings.SaveExtras;
        alternativesCount = settings.Options.AlternativesCount;
        autoInsights = settings.AutoInsights;
        autoInsightsMaxChars = settings.AutoInsightsMaxChars;
        insightsMaxWords = Math.Clamp(settings.InsightsMaxWords, AppSettings.MinInsightsMaxWords, AppSettings.MaxInsightsMaxWords);
        insightsVariantsPerWord = Math.Clamp(settings.InsightsVariantsPerWord, AppSettings.MinInsightsVariantsPerWord, AppSettings.MaxInsightsVariantsPerWord);
        selectedInsightExplanationLanguage = InsightExplanationLanguageChoices.FirstOrDefault(c => c.Value == settings.InsightsExplanationLanguage)
            ?? InsightExplanationLanguageChoices[0];
        temperature = Math.Round((decimal)Math.Clamp(settings.Temperature, 0.0, 2.0), 2);
        limitMaxTokens = settings.MaxTokens > 0;
        maxTokens = Math.Max(0, settings.MaxTokens);
        chunkLongInput = settings.ChunkThreshold > 0;
        chunkThreshold = settings.ChunkThreshold > 0 ? Math.Max(500, settings.ChunkThreshold) : TextChunker.LongInputThreshold;
        localChunkThreshold = settings.LocalChunkThreshold;
        translateOnlyChangedCloud = settings.TranslateOnlyChangedCloud;
        translateOnlyChangedLocal = settings.TranslateOnlyChangedLocal;
        proxyUrl = settings.ProxyUrl;
        foreach (var header in settings.CustomHeaders ?? [])
            CustomHeaders.Add(new CustomHeaderRow(this, header.Name, header.Value));
        CustomHeaders.CollectionChanged += (_, _) => MarkDirty();
        languageRulesInQuickTranslate = settings.LanguageRulesInQuickTranslate;
        languageRulesInMainWindow = settings.LanguageRulesInMainWindow;
        RouteRuleLanguages = LanguageCatalog.Build([], includeAuto: false, settings.FavoriteLanguages);
        RouteRuleSourceLanguages = BuildRouteRuleSourceLanguages(RouteRuleLanguages);
        foreach (var rule in settings.LanguageRouteRules ?? [])
        {
            if (rule is null) continue;
            var src = RouteRuleSourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, rule.SourceIso, StringComparison.OrdinalIgnoreCase));
            var tgt = RouteRuleLanguages.FirstOrDefault(l => string.Equals(l.Iso, rule.TargetIso, StringComparison.OrdinalIgnoreCase));
            if (src is not null && tgt is not null && !string.Equals(src.Iso, tgt.Iso, StringComparison.OrdinalIgnoreCase))
                LanguageRouteRules.Add(new LanguageRouteRuleRow(this, src, tgt, rule.Enabled));
        }
        LanguageRouteRules.CollectionChanged += (_, _) => MarkDirty();
        modelsAdvancedExpanded = limitMaxTokens || (temperature is not (0.0m or 0.2m or 0.6m or 1.0m));
        networkAdvancedExpanded = !string.IsNullOrWhiteSpace(proxyUrl) || CustomHeaders.Count > 0;
        sidebarWidth = (decimal)settings.SidebarWidth;
        selectedTheme = ThemeChoices.FirstOrDefault(t => t.Value == settings.Theme) ?? ThemeChoices[0];
        selectedUiLanguage = ResolveUiLanguageChoice(settings.UiLanguage);
        globalHotkeyEnabled = settings.GlobalHotkeyEnabled;
        globalHotkey = string.IsNullOrWhiteSpace(settings.GlobalHotkey) ? AppSettings.DefaultGlobalHotkey : settings.GlobalHotkey;
        contextHotkey = settings.ContextHotkey;
        doubleCopyEnabled = settings.DoubleCopyEnabled;
        quickTranslateProtectSecrets = settings.QuickTranslateProtectSecrets;
        protectSecretsInMainWindow = settings.ProtectSecretsInMainWindow;
        selectedSecretProtectionLevel = SecretProtectionLevelChoices.FirstOrDefault(c => c.Value == settings.SecretProtectionLevel)
            ?? SecretProtectionLevelChoices[0];
        skipSecretCheckForLocalProviders = settings.SkipSecretCheckForLocalProviders;
        selectedQuickTranslateAction = QuickTranslateActionChoices.FirstOrDefault(a => a.Value == settings.QuickTranslateAction) ?? QuickTranslateActionChoices[0];
        quickTranslatePinByDefault = settings.QuickTranslatePinByDefault;
        var langs = LanguageCatalog.Build([], includeAuto: false, settings.FavoriteLanguages);
        QuickTargetLangChoices = [new LangItem("", "Follow main window", "Settings_Display_QuickTargetFollow"), .. langs];
        QuickFallbackLangChoices = [new LangItem("", "Auto (English / history)", "Settings_Display_QuickFallbackAuto"), .. langs];
        QuickPresetChoices = new(QuickTranslatePresets.BuildChoices(settings));
        selectedQuickTargetLang = QuickTargetLangChoices.FirstOrDefault(l => string.Equals(l.Iso, settings.QuickTranslateTargetLang, StringComparison.OrdinalIgnoreCase))
            ?? QuickTargetLangChoices[0];
        selectedQuickFallbackLang = QuickFallbackLangChoices.FirstOrDefault(l => string.Equals(l.Iso, settings.QuickTranslateFallbackLang, StringComparison.OrdinalIgnoreCase))
            ?? QuickFallbackLangChoices[0];
        selectedQuickPreset = QuickTranslatePresets.ResolveChoice(QuickPresetChoices, settings.QuickTranslatePresetId);
        selectedQuickTier = QuickTierChoices.FirstOrDefault(t => t.Value == settings.QuickTranslateTier) ?? QuickTierChoices[1];
        showTrayIcon = settings.ShowTrayIcon;
        minimizeToTray = settings.MinimizeToTray;
        startInTray = settings.StartInTray;
        Providers = new ProvidersViewModel(this, http, settings);
        Slots = new SlotsViewModel(this, settings);
        Profiles = new ProfilesViewModel(refresh: false, profileSwitcher);
        Presets = new PresetsViewModel(settingsService, null, m => Say(m), manageOnly: true, onSaved: ClearFooterError);
        Presets.Items.CollectionChanged += (_, _) => RefreshQuickPresetChoices();
        Presets.PresetCommitted += RefreshQuickPresetChoices;
        Glossary = new GlossaryViewModel(settingsService, m => Say(m), onSaved: ClearFooterError);
        var metadata = appMetadata ?? new AppMetadata();
        var initialUpdate = metadata.APILink.Length > 0 &&
                            settingsService.DiscoveredUpdate is { } discovered &&
                            !AboutViewModel.IsSameTag(discovered.Tag, settings.IgnoredUpdateTag)
            ? discovered
            : null;
        About = new AboutViewModel(
            metadata,
            new UpdateService(metadata, http, settings: settings),
            settings,
            initialUpdate,
            SyncDiscoveredUpdate,
            SaveUpdateChannel);
        IsFirstRun = !settings.HasProvider;
        // first run is provider setup and the About/Experimental tabs are hidden then, so it always opens on Providers
        var tab = IsFirstRun ? 0 : Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
        // ExperimentalTab is hidden outside Hakata Midnight; map index 10 to AboutTab (which held index 10 before ExperimentalTab existed).
        if (!ShowExperimentalTab && tab == AppSettings.ExperimentalTabIndex)
            tab = AppSettings.AboutTabIndex;
        settingsTab = tab;
        // slot picker and update-toggle edits mark the dialog dirty; profiles and presets act and
        // persist immediately, so they never do
        Slots.PropertyChanged += (_, e) =>
        {
            if (!loading && e.PropertyName is { } n && EditableSlotProperties.Contains(n)) RefreshDirty();
            if (e.PropertyName is nameof(SlotsViewModel.ReasoningEffort) or nameof(SlotsViewModel.BasicEffort)
                or nameof(SlotsViewModel.StandardEffort) or nameof(SlotsViewModel.BestEffort))
                OnPropertyChanged(nameof(ShowEffortOverridesFidelity));
        };
        About.PropertyChanged += (_, e) =>
        {
            if (!loading && e.PropertyName is nameof(AboutViewModel.AutoCheck) or nameof(AboutViewModel.ShowNotesAfterUpdate)
                or nameof(AboutViewModel.SelectedLogLevel))
                RefreshDirty();
        };
        RefreshSoundVoices(); // seeds the voice picker before the catalog answers
        if (Providers.HasLoadedAnyCatalog)
        {
            Slots.OnCatalogsLoaded(reportStatus: false);
            RefreshSoundVoices();
        }
        settingsService.FavoriteModelsChanged += OnFavoriteModelsChanged;
        settingsService.Saved += OnExternalSettingsSaved;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        // no catalog fetch on open (#0081): it lagged the dialog, and the Refresh button or a
        // connection-field edit loads the pickers on demand
        loading = false;
        baseline = CaptureSnapshot();
    }

    void SyncDiscoveredUpdate(UpdateResponse? found)
    {
        settingsService.DiscoveredUpdate = found;
        DiscoveredUpdateChanged?.Invoke(found);
    }

    internal static UiLanguageChoice ResolveUiLanguageChoice(string? code)
    {
        var normalized = string.IsNullOrWhiteSpace(code) ? Loc.SystemCode : code.Trim();
        return UiLanguageChoices.FirstOrDefault(c => string.Equals(c.Code, normalized, StringComparison.OrdinalIgnoreCase))
            ?? UiLanguageChoices[0];
    }

    partial void OnSelectedThemeChanged(ThemeChoice value)
    {
        if (!loading && value is not null)
        {
            themePreviewed = true;
            themeApplier?.Apply(value.Value);
        }
    }

    partial void OnSelectedUiLanguageChanged(UiLanguageChoice value)
    {
        if (!loading && value is not null)
        {
            languagePreviewed = true;
            languageApplier?.Apply(value.Code);
        }
    }

    internal void SuppressRollbackOnDispose() => suppressRollbackOnDispose = true;

    void RevertPreviewedAppearance()
    {
        if (themePreviewed)
        {
            themePreviewed = false;
            settingsService.Settings.Theme = savedTheme;
            themeApplier?.Apply(savedTheme);
        }
        if (languagePreviewed)
        {
            languagePreviewed = false;
            settingsService.Settings.UiLanguage = savedUiLanguage;
            languageApplier?.Apply(savedUiLanguage);
        }
    }

    void OnLanguageChanged()
    {
        Notify(nameof(WindowTitle), nameof(CancelText), nameof(SaveText),
            nameof(SpeechUrlHint), nameof(SoundUrlHint),
            nameof(PlatformHotkeyNoticeText), nameof(TrayHostNoticeText),
            nameof(DesktopIntegrationStatusText), nameof(DesktopIntegrationNoticeText),
            nameof(ShortcutDescription), nameof(ShortcutPlaceholder),
            nameof(DoubleCopyTitle), nameof(DoubleCopyDesc), nameof(DoubleCopyTip),
            nameof(TraySectionHeader), nameof(ShowTrayTitle), nameof(ShowTrayDesc), nameof(ShowTrayTip),
            nameof(MinimizeToTrayTitle), nameof(MinimizeToTrayDesc), nameof(MinimizeToTrayTip),
            nameof(StartInTrayTitle), nameof(StartInTrayDesc), nameof(StartInTrayTip),
            nameof(AccessibilityStateLabel), nameof(MicrophoneStateLabel), nameof(KeychainStateLabel),
            nameof(MicrophonePermissionDetail), nameof(KeychainStatusDetail));
        RefreshQuickPresetChoices();
        foreach (var row in LanguageRouteRules)
            row.RefreshLanguages();
    }

    static MacOsPermissionSnapshot CreateDefaultMacOsSnapshot() => new(
        new MacOsPermissionStatus(MacOsPermissionKind.Accessibility, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        new MacOsPermissionStatus(MacOsPermissionKind.Microphone, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        new MacOsPermissionStatus(MacOsPermissionKind.Keychain, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        IsPackagedBundle: false,
        HasMicUsageDescription: false);

    internal static string FormatPermissionState(MacOsPermissionStatus status) => status.State switch
    {
        MacOsPermissionState.Granted => Loc.T("MacOs_Perm_State_Granted"),
        MacOsPermissionState.Denied => Loc.T("MacOs_Perm_State_Denied"),
        MacOsPermissionState.Restricted => Loc.T("MacOs_Perm_State_Restricted"),
        MacOsPermissionState.NotDetermined => Loc.T("MacOs_Perm_State_NotDetermined"),
        _ => Loc.T("MacOs_Perm_State_Unavailable"),
    };

    internal static string ResolveMicrophonePermissionDetail(MacOsPermissionStatus status) => status.State switch
    {
        MacOsPermissionState.Denied => Loc.T("Settings_MacOs_Microphone_Detail_Denied"),
        MacOsPermissionState.Restricted => Loc.T("Settings_MacOs_Microphone_Detail_Restricted"),
        MacOsPermissionState.Unavailable when string.Equals(status.DetailCode, "missing-mic-usage-description", StringComparison.Ordinal) =>
            Loc.T("Settings_MacOs_Microphone_Detail_MissingUsage"),
        MacOsPermissionState.Unavailable when !string.Equals(status.DetailCode, "not-macos", StringComparison.Ordinal) =>
            Loc.T("Settings_MacOs_Microphone_Detail_Unavailable"),
        _ => "",
    };

    internal static string ResolveKeychainStatusDetail(MacOsPermissionStatus status) => status.State switch
    {
        MacOsPermissionState.Granted => Loc.T("Settings_MacOs_Keychain_Detail_Granted"),
        MacOsPermissionState.Denied => Loc.T("Settings_MacOs_Keychain_Detail_Denied"),
        _ => Loc.T("Settings_MacOs_Keychain_Detail_Unavailable"),
    };

    void OnMacOsPermissionSnapshotChanged(MacOsPermissionSnapshot snapshot)
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (!disposed)
                ApplyMacOsSnapshot(snapshot);
        });
    }

    void ApplyMacOsSnapshot(MacOsPermissionSnapshot snapshot)
    {
        macOsPermissionsSnapshot = snapshot;
        Notify(
            nameof(MacOsPermissions),
            nameof(AccessibilityPermission),
            nameof(MicrophonePermission),
            nameof(KeychainPermission),
            nameof(AccessibilityStateLabel),
            nameof(MicrophoneStateLabel),
            nameof(KeychainStateLabel),
            nameof(IsAccessibilityGranted),
            nameof(CanRequestAccessibility),
            nameof(CanOpenAccessibilitySettings),
            nameof(IsMicrophoneGranted),
            nameof(CanRequestMicrophone),
            nameof(CanOpenMicrophoneSettings),
            nameof(MicrophonePermissionDetail),
            nameof(HasMicrophonePermissionDetail),
            nameof(IsKeychainGranted),
            nameof(KeychainStatusDetail),
            nameof(IsGlobalHotkeySupported),
            nameof(IsDoubleCopySupported),
            nameof(IsQuickTriggerSupported),
            nameof(CanEditGlobalHotkey),
            nameof(ShowPlatformHotkeyNotice),
            nameof(ShowWindowsOnlyHotkeyNotice),
            nameof(PlatformHotkeyNoticeText));
    }

    [RelayCommand]
    void RefreshPermissions()
    {
        if (disposed || macOsPermissions is null) return;
        ApplyMacOsSnapshot(macOsPermissions.GetSnapshot());
    }

    [RelayCommand]
    async System.Threading.Tasks.Task RequestAccessibilityAsync()
    {
        if (disposed || macOsPermissions is null) return;
        _ = await macOsPermissions.RequestAsync(MacOsPermissionKind.Accessibility);
        if (!disposed)
            UiThread.PostOrRun(() => { if (!disposed) RefreshPermissions(); });
    }

    [RelayCommand]
    async System.Threading.Tasks.Task RequestMicrophoneAsync()
    {
        if (disposed || macOsPermissions is null) return;
        _ = await macOsPermissions.RequestAsync(MacOsPermissionKind.Microphone);
        if (!disposed)
            UiThread.PostOrRun(() => { if (!disposed) RefreshPermissions(); });
    }

    [RelayCommand]
    void OpenPrivacyPane(MacOsPermissionKind kind)
    {
        if (disposed) return;
        macOsPermissions?.OpenSystemSettings(kind);
    }

    void OnLinuxCapabilitiesChanged()
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (disposed) return;
            Notify(
                nameof(IsGlobalHotkeySupported),
                nameof(IsDoubleCopySupported),
                nameof(IsQuickTriggerSupported),
                nameof(CanEditGlobalHotkey),
                nameof(ShowPlatformHotkeyNotice),
                nameof(ShowWindowsOnlyHotkeyNotice),
                nameof(PlatformHotkeyNoticeText),
                nameof(ShowTrayHostNotice),
                nameof(ShowWaylandDesktopIntegration),
                nameof(CanInstallDesktopIntegration),
                nameof(CanRemoveDesktopIntegration),
                nameof(DesktopIntegrationNoticeText));
        });
    }

    public void RefreshDesktopIntegrationStatus()
    {
        if (disposed) return;
        desktopIntegrationStatus = desktopIntegration.GetStatus();
        Notify(
            nameof(IsDesktopIntegrationInstalled),
            nameof(IsDesktopIntegrationManaged),
            nameof(CanInstallDesktopIntegration),
            nameof(CanRemoveDesktopIntegration),
            nameof(DesktopIntegrationStatusText),
            nameof(DesktopIntegrationNoticeText));
    }

    [RelayCommand]
    async System.Threading.Tasks.Task InstallDesktopIntegrationAsync()
    {
        if (disposed || IsDesktopIntegrationBusy) return;
        IsDesktopIntegrationBusy = true;
        DesktopIntegrationError = "";
        try
        {
            var result = desktopIntegration.Install();
            desktopIntegrationStatus = result.Status;
            RefreshDesktopIntegrationStatus();
            if (!result.Success)
            {
                DesktopIntegrationError = Loc.T(
                    "Settings_Quick_DesktopIntegration_InstallFailed",
                    result.ErrorMessage ?? "");
                return;
            }

            if (hotkeyService is not null)
                _ = await hotkeyService.TriggerWaylandPortalRegistrationAsync(GlobalHotkey);

            if (!disposed)
            {
                RefreshDesktopIntegrationStatus();
                OnHotkeyRegistrationStatusChanged(null);
            }
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                RefreshDesktopIntegrationStatus();
                DesktopIntegrationError = Loc.T("Settings_Quick_DesktopIntegration_InstallFailed", ex.Message);
            }
        }
        finally
        {
            if (!disposed)
                IsDesktopIntegrationBusy = false;
        }
    }

    [RelayCommand]
    async System.Threading.Tasks.Task RemoveDesktopIntegrationAsync()
    {
        if (disposed || IsDesktopIntegrationBusy) return;
        IsDesktopIntegrationBusy = true;
        DesktopIntegrationError = "";
        try
        {
            var result = desktopIntegration.Remove();
            desktopIntegrationStatus = result.Status;
            RefreshDesktopIntegrationStatus();
            if (!result.Success)
            {
                DesktopIntegrationError = Loc.T(
                    "Settings_Quick_DesktopIntegration_RemoveFailed",
                    result.ErrorMessage ?? "");
                return;
            }

            if (hotkeyService is not null)
                await hotkeyService.CloseWaylandPortalSessionAsync();

            if (!disposed)
            {
                RefreshDesktopIntegrationStatus();
                OnHotkeyRegistrationStatusChanged(null);
            }
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                RefreshDesktopIntegrationStatus();
                DesktopIntegrationError = Loc.T("Settings_Quick_DesktopIntegration_RemoveFailed", ex.Message);
            }
        }
        finally
        {
            if (!disposed)
                IsDesktopIntegrationBusy = false;
        }
    }

    void RefreshQuickPresetChoices()
    {
        var prevId = SelectedQuickPreset?.Id ?? settingsService.Settings.QuickTranslatePresetId;
        var prevLoading = loading;
        loading = true;
        try
        {
            CollectionSync.InPlace(QuickPresetChoices, QuickTranslatePresets.BuildChoices(settingsService.Settings));
            SelectedQuickPreset = QuickTranslatePresets.ResolveChoice(QuickPresetChoices, prevId);
        }
        finally
        {
            loading = prevLoading;
        }
        if (!loading && baseline is not null)
        {
            if (baseline.QuickPresetId.Length > 0 &&
                !QuickPresetChoices.Any(c => string.Equals(c.Id, baseline.QuickPresetId, StringComparison.Ordinal)))
            {
                baseline = baseline with { QuickPresetId = "" };
            }
            RefreshDirty();
        }
    }

    public IReadOnlyList<string> FavoriteModels => settingsService.Settings.FavoriteModels.ToList();

    void OnFavoriteModelsChanged() => OnPropertyChanged(nameof(FavoriteModels));

    void OnExternalSettingsSaved()
    {
        if (disposed || isSaving) return;
        UiThread.PostOrRun(() =>
        {
            if (disposed || loading || isSaving || baseline is null) return;

            var live = settingsService.Settings;
            var liveTargetMatch = QuickTargetLangChoices.FirstOrDefault(l =>
                    string.Equals(l.Iso, live.QuickTranslateTargetLang, StringComparison.OrdinalIgnoreCase))
                ?? QuickTargetLangChoices[0];


            var liveHotkey = string.IsNullOrWhiteSpace(live.GlobalHotkey)
                ? AppSettings.DefaultGlobalHotkey
                : live.GlobalHotkey;

            var currentTargetIso = SelectedQuickTargetLang?.Iso ?? "";
            var syncTarget = string.Equals(currentTargetIso, baseline.QuickTargetLangIso, StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(currentTargetIso, liveTargetMatch.Iso, StringComparison.OrdinalIgnoreCase);
            var syncAutoInsights = AutoInsights == baseline.AutoInsights && AutoInsights != live.AutoInsights;
            var syncGlobalHotkey = !hotkeySuspendedByDialog &&
                                   string.Equals(GlobalHotkey, baseline.GlobalHotkey, StringComparison.Ordinal) &&
                                   !string.Equals(GlobalHotkey, liveHotkey, StringComparison.Ordinal);
            var syncContextHotkey = !hotkeySuspendedByDialog &&
                                    ContextHotkey == baseline.ContextHotkey && ContextHotkey != live.ContextHotkey;
            if (!syncTarget && !syncAutoInsights && !syncGlobalHotkey && !syncContextHotkey) return;

            loading = true;
            try
            {
                if (syncTarget)
                {
                    baseline = baseline with { QuickTargetLangIso = liveTargetMatch.Iso };
                    SelectedQuickTargetLang = liveTargetMatch;
                }
                if (syncAutoInsights)
                {
                    baseline = baseline with { AutoInsights = live.AutoInsights };
                    AutoInsights = live.AutoInsights;
                }
                if (syncGlobalHotkey)
                {
                    baseline = baseline with { GlobalHotkey = liveHotkey };
                    GlobalHotkey = liveHotkey;
                }
                if (syncContextHotkey)
                {
                    baseline = baseline with { ContextHotkey = live.ContextHotkey };
                    ContextHotkey = live.ContextHotkey;
                }
            }
            finally
            {
                loading = false;
            }
            RefreshDirty();
        });
    }

    [RelayCommand]
    void ToggleFavoriteModel(string? modelId) =>
        settingsService.ToggleFavoriteModel(modelId, msg => Say(msg), out _);

    // ---- callbacks from the providers tab ---------------------------------

    /// <summary>A row was added or removed: the pickers and effort lists read the list.</summary>
    internal void OnProvidersChanged()
    {
        MarkDirty();
        Slots.OnProvidersChanged();
        OnPropertyChanged(nameof(SpeechUrlHint));
        OnPropertyChanged(nameof(SoundUrlHint));
    }

    /// <summary>A row's extra-models line changed: the pickers widen, the slot labels follow.</summary>
    internal void OnExtraModelsChanged() { MarkDirty(); Slots.OnExtraModelsChanged(); }

    /// <summary>A row was renamed: the slots store names, so the rename carries them.</summary>
    internal void OnProviderRenamed(string? oldName, string? newName) { MarkDirty(); Slots.OnProviderRenamed(oldName, newName); }

    /// <summary>A row was removed: clear any slot explicitly bound to it (and implicit default models when primary is deleted).</summary>
    internal void OnProviderRemoved(string? removedName, bool wasPrimary = false) { MarkDirty(); Slots.OnProviderRemoved(removedName, wasPrimary); }

    /// <summary>The speech provider changed: the speech URL hint names the new endpoint.</summary>
    internal void OnSpeechProviderChanged() { MarkDirty(); OnPropertyChanged(nameof(SpeechUrlHint)); }

    /// <summary>The sound provider changed: the sound URL hint names the new endpoint.</summary>
    internal void OnSoundProviderChanged() { MarkDirty(); OnPropertyChanged(nameof(SoundUrlHint)); }

    /// <summary>A connection field changed: the speech URL hints name the provider's endpoint.</summary>
    internal void OnConnectionChanged()
    {
        MarkDirty();
        OnPropertyChanged(nameof(SpeechUrlHint));
        OnPropertyChanged(nameof(SoundUrlHint));
    }

    /// <summary>A row's default model changed: the efforts and prices read the model a slot sends to.</summary>
    internal void OnDefaultModelChanged() { MarkDirty(); Slots.OnDefaultModelChanged(); }
    internal void OnPriceChanged() => MarkDirty();

    /// <summary>The listings answered: rebuild the slots, then the voice picker, and preserve any active footer error.</summary>
    internal void OnCatalogsLoaded(bool preserveCleanBaseline = false, bool reportPriceStatus = true)
    {
        var wasDirty = IsDirty;
        loading = true; // a catalog answer rebuilds pickers, it is not a user edit
        try
        {
            Slots.OnCatalogsLoaded(reportStatus: reportPriceStatus);
            RefreshSoundVoices();
        }
        finally { loading = false; }
        if (!wasDirty || preserveCleanBaseline)
        {
            baseline = CaptureSnapshot();
            if (preserveCleanBaseline) RefreshDirty();
        }
        if (!IsError) Say("");
    }

    // bounds for the sidebar width input; the main window's splitter clamps to the same consts
    public decimal SidebarWidthMin => (decimal)AppSettings.MinSidebarWidth;
    public decimal SidebarWidthMax => (decimal)AppSettings.MaxSidebarWidth;

    /// <summary>Display tab: put the history sidebar width field back to the default.</summary>
    [RelayCommand]
    void ResetSidebarWidth() => SidebarWidth = (decimal)AppSettings.DefaultSidebarWidth;

    /// <summary>Models tab: put the translation temperature back to the default (0.2).</summary>
    [RelayCommand]
    void ResetTemperature() => Temperature = 0.2m;

    [RelayCommand]
    void AddCustomHeader() => CustomHeaders.Add(new CustomHeaderRow(this, "", ""));

    internal void RemoveCustomHeader(CustomHeaderRow row) => CustomHeaders.Remove(row);

    static IReadOnlyList<LangItem> BuildRouteRuleSourceLanguages(IReadOnlyList<LangItem> concrete)
    {
        var list = new List<LangItem>(concrete.Count + 1)
        {
            new(AppSettings.AnyOtherLanguageIso, Loc.T("Settings_Translation_AnyOtherLanguage"), "Settings_Translation_AnyOtherLanguage"),
        };
        list.AddRange(concrete);
        return list;
    }

    static readonly string[] CommonRuleLanguages = ["en", "ja", "de", "fr", "es", "zh", "ru"];

    static LangItem? PickPreferredLanguage(
        IReadOnlyList<LangItem> languages,
        string? excludeIso = null,
        IReadOnlyCollection<string>? favorites = null,
        HashSet<string>? usedSources = null)
    {
        bool Eligible(LangItem l) =>
            !string.Equals(l.Iso, AppSettings.AnyOtherLanguageIso, StringComparison.OrdinalIgnoreCase) &&
            (excludeIso is null || !string.Equals(l.Iso, excludeIso, StringComparison.OrdinalIgnoreCase)) &&
            (usedSources is null || !usedSources.Contains(l.Iso));

        if (favorites is { Count: > 0 })
        {
            foreach (var fav in favorites)
            {
                var match = languages.FirstOrDefault(l => string.Equals(l.Iso, fav, StringComparison.OrdinalIgnoreCase) && Eligible(l));
                if (match is not null) return match;
            }
        }
        foreach (var iso in CommonRuleLanguages)
        {
            var match = languages.FirstOrDefault(l => string.Equals(l.Iso, iso, StringComparison.OrdinalIgnoreCase) && Eligible(l));
            if (match is not null) return match;
        }
        return languages.FirstOrDefault(Eligible) ?? languages.FirstOrDefault(l =>
            excludeIso is null || !string.Equals(l.Iso, excludeIso, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    void AddLanguageRouteRule()
    {
        if (RouteRuleLanguages.Count < 2) return;
        var usedSources = new HashSet<string>(
            LanguageRouteRules.Where(r => r.Source is not null).Select(r => r.Source!.Iso),
            StringComparer.OrdinalIgnoreCase);
        var defaultSourceIso = settingsService.Settings.SourceLang;
        var defaultTargetIso = string.IsNullOrWhiteSpace(settingsService.Settings.TargetLang) ? "en" : settingsService.Settings.TargetLang;
        LangItem? src = null;
        if (!string.IsNullOrWhiteSpace(defaultSourceIso) &&
            !string.Equals(defaultSourceIso, "auto", StringComparison.OrdinalIgnoreCase) &&
            !usedSources.Contains(defaultSourceIso))
        {
            src = RouteRuleLanguages.FirstOrDefault(l => string.Equals(l.Iso, defaultSourceIso, StringComparison.OrdinalIgnoreCase));
        }
        src ??= PickPreferredLanguage(RouteRuleLanguages, excludeIso: null, settingsService.Settings.FavoriteLanguages, usedSources)
                ?? RouteRuleSourceLanguages.FirstOrDefault(l => !usedSources.Contains(l.Iso))
                ?? PickPreferredLanguage(RouteRuleLanguages, excludeIso: null, settingsService.Settings.FavoriteLanguages)
                ?? RouteRuleLanguages[0];
        var tgt = RouteRuleLanguages.FirstOrDefault(l =>
                      string.Equals(l.Iso, defaultTargetIso, StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(l.Iso, src.Iso, StringComparison.OrdinalIgnoreCase))
                  ?? PickPreferredLanguage(RouteRuleLanguages, excludeIso: src.Iso, settingsService.Settings.FavoriteLanguages)
                  ?? RouteRuleLanguages.FirstOrDefault(l => !string.Equals(l.Iso, src.Iso, StringComparison.OrdinalIgnoreCase))
                  ?? RouteRuleLanguages[1];
        LanguageRouteRules.Add(new LanguageRouteRuleRow(this, src, tgt));
    }

    internal void RemoveLanguageRouteRule(LanguageRouteRuleRow row) => LanguageRouteRules.Remove(row);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        settingsService.Saved -= OnExternalSettingsSaved;
        if (hotkeySuspendedByDialog)
            ResumeGlobalHotkey();
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (capabilitiesChangedHandler is not null)
            LinuxSession.CapabilitiesChanged -= capabilitiesChangedHandler;
        if (macOsPermissions is not null && macOsSnapshotHandler is not null)
            macOsPermissions.SnapshotChanged -= macOsSnapshotHandler;
        if (hotkeyService is not null && hotkeyStatusHandler is not null)
            hotkeyService.RegistrationStatusChanged -= hotkeyStatusHandler;
        if (!suppressRollbackOnDispose)
            RevertPreviewedAppearance();
        settingsService.FavoriteModelsChanged -= OnFavoriteModelsChanged;
        Providers.CancelPending();
        About.Dispose();
        Glossary.Dispose();
        if (ownsHttp) http.Dispose();
    }
}
