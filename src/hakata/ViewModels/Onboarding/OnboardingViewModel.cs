using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// First-run onboarding wizard: appearance &amp; welcome, quick provider setup with presets and live
/// connection test, and default translation / Quick Translate preferences.
/// </summary>
public sealed partial class OnboardingViewModel : Observable, IDisposable
{
    public const int TotalSteps = 3;
    static readonly TimeSpan LocalDetectTimeout = TimeSpan.FromMilliseconds(450);
    static readonly TimeSpan AutoProbeDelay = TimeSpan.FromMilliseconds(500);

    readonly SettingsService settingsService;
    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly IThemeApplier? themeApplier;
    readonly ILanguageApplier? languageApplier;
    readonly Func<LinuxDesktopCapabilities>? getCapabilities;
    readonly IMacOsPermissionService? macOsPermissions;
    readonly GlobalHotkeyService? hotkeyService;
    readonly ILinuxDesktopIntegration desktopIntegration;
    readonly bool? isMacOsOverride;
    readonly Action<LinuxDesktopCapabilities>? capabilitiesChangedHandler;
    readonly Action<MacOsPermissionSnapshot>? macOsSnapshotHandler;
    MacOsPermissionSnapshot macOsPermissionsSnapshot;
    LinuxDesktopIntegrationStatus desktopIntegrationStatus;
    CancellationTokenSource? probeCts;
    CancellationTokenSource? localDetectCts;
    CancellationTokenSource? sampleCts;
    readonly bool isRerun;
    readonly string initialUiLanguage;
    readonly ThemeMode initialTheme;
    bool disposed;
    bool appearanceReverted;
    bool suppressRollbackOnDispose;
    bool applyingPreset;
    bool draftDirty;
    bool draftSkipped;
    bool providersEdited;
    int? editingIndex;
    ProviderConfig? editingOriginal;
    string? editingOriginalName;
    Dictionary<string, ModelPrice>? draftModelPrices;
    bool localScanStarted;
    bool syncingTargetLang;
    bool userPickedTargetLang;

    /// <summary>A provider already queued on Step 2 when the user adds more than one.</summary>
    public sealed class AddedProviderItem
    {
        internal AddedProviderItem(ProviderConfig config, string? originalName = null)
        {
            Config = config;
            OriginalName = originalName;
        }

        public ProviderConfig Config { get; }
        internal string? OriginalName { get; }

        public string DisplayLabel =>
            Config.Name.Trim().Length > 0
                ? ProviderPresetCatalog.FormatLabel(Config.Name, Config.Model)
                : Config.BaseUrl.Trim();
    }

    /// <summary>One selectable provider preset card on Step 2.</summary>
    public sealed partial class ProviderPreset : Observable
    {
        readonly Services.ProviderPreset preset;

        internal ProviderPreset(Services.ProviderPreset preset) => this.preset = preset;

        public string Id => preset.Id;
        public string DefaultName => preset.Name;
        public string BaseUrl => preset.BaseUrl;
        public string SuggestedModel => preset.SuggestedModel;
        public MaterialIconKind Icon => preset.Icon;
        public bool IsLocal => preset.IsLocal;
        public string? ApiKeyUrl => preset.ApiKeyUrl;
        public string Label => preset.Label;

        [ObservableProperty] private bool isSelected;
        [ObservableProperty] private bool isDetected;

        internal void RefreshLocalized()
        {
            if (preset.LabelKey is not null) OnPropertyChanged(nameof(Label));
        }
    }

    [ObservableProperty] private int step;
    [ObservableProperty] private SettingsViewModel.UiLanguageChoice selectedUiLanguage;
    [ObservableProperty] private SettingsViewModel.ThemeChoice selectedTheme;

    [ObservableProperty] private ProviderPreset selectedPreset;
    [ObservableProperty] private string providerName = "";
    [ObservableProperty] private string baseUrl = "";
    [ObservableProperty] private string apiKey = "";
    [ObservableProperty] private string model = "";
    [ObservableProperty] private bool extraModelsExpanded;
    [ObservableProperty] private bool showKey;
    [ObservableProperty] private bool testingConnection;
    [ObservableProperty] private string connectionStatus = "";
    [ObservableProperty] private string connectionStatusDetail = "";
    [ObservableProperty] private bool connectionSucceeded;
    [ObservableProperty] private string validationError = "";

    [ObservableProperty] private LangItem selectedTargetLang;
    [ObservableProperty] private bool globalHotkeyEnabled;
    [ObservableProperty] private bool doubleCopyEnabled;
    [ObservableProperty] private SettingsViewModel.QuickTranslateActionChoice selectedQuickTranslateAction;

    [ObservableProperty] private string sampleOutput = "";
    [ObservableProperty] private string sampleError = "";
    [ObservableProperty] private string sampleErrorDetail = "";
    [ObservableProperty] private bool sampleRunning;
    [ObservableProperty] private bool isAdvancing;
    [ObservableProperty] private string desktopIntegrationError = "";
    [ObservableProperty] private bool isDesktopIntegrationBusy;

    /// <summary>True when the user completed the wizard (as opposed to skipping or cancelling).</summary>
    public bool Completed { get; private set; }

    public event EventHandler? CloseRequested;

    public IReadOnlyList<ProviderPreset> Presets { get; }
    public ObservableCollection<AddedProviderItem> AddedProviders { get; } = [];
    public ObservableCollection<string> Models { get; } = [];
    public ObservableCollection<ExtraModelRow> ExtraModels { get; } = [];
    public IReadOnlyList<LangItem> TargetLangChoices { get; }

    public bool HasAddedProviders => AddedProviders.Count > 0;
    public string ExtraModelsHeader => ExtraModels.Count == 0
        ? Loc.T("SettingsVM_ProviderRow_AdditionalModels")
        : Loc.T("SettingsVM_ProviderRow_AdditionalModelsCount", ExtraModels.Count);

    public bool IsWelcomeStep => Step == 0;
    public bool IsProviderStep => Step == 1;
    public bool IsPreferencesStep => Step == 2;
    public bool CanGoBack => Step > 0;
    public bool CanSkipStep => Step == 1 && !HasAddedProviders;
    public bool CanDiscardDraft => Step == 1 && HasAddedProviders && draftDirty;
    public bool IsBusyAdvancing => IsAdvancing;
    public bool CanNavigate => !IsAdvancing;
    public bool CanTestOrAddProvider => !TestingConnection && !IsAdvancing;
    public bool HasUnsavedProgress =>
        !Completed && (providersEdited || draftDirty ||
            (!isRerun && (AddedProviders.Count > 0 || !string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(Model))));

    bool IsCurrentEndpointLocal => string.IsNullOrWhiteSpace(BaseUrl)
        ? SelectedPreset.IsLocal
        : SecretGuard.IsLocalEndpoint(BaseUrl);

    public string ApiKeyFieldLabel => IsCurrentEndpointLocal
        ? Loc.T("Settings_Providers_ApiKey_Label")
        : Loc.T("Onboarding_Provider_ApiKeyRequiredLabel");

    public bool IsStep0Active => Step == 0;
    public bool IsStep1Active => Step == 1;
    public bool IsStep2Active => Step == 2;
    public bool IsStep0Done => Step > 0;
    public bool IsStep1Done => Step > 1;

    public string StepIndicatorText => Loc.T("Onboarding_StepIndicator", Step + 1, TotalSteps);

    public string PrimaryButtonText => Step switch
    {
        0 => Loc.T("Onboarding_Action_GetStarted"),
        1 => Loc.T("Onboarding_Action_Continue"),
        _ => Loc.T("Onboarding_Action_Finish"),
    };

    public MaterialIconKind KeyIcon => ShowKey ? MaterialIconKind.VisibilityOff : MaterialIconKind.Visibility;
    public bool HasApiKeyUrl => !string.IsNullOrEmpty(SelectedPreset.ApiKeyUrl);
    public string KeyPlaceholder => IsCurrentEndpointLocal
        ? Loc.T("Onboarding_Provider_KeyPlaceholderLocal")
        : Loc.T("Onboarding_Provider_KeyPlaceholderCloud");

    public bool HasConnectionStatus => !string.IsNullOrEmpty(ConnectionStatus);
    public bool ConnectionFailed => HasConnectionStatus && !ConnectionSucceeded;
    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);
    public string HttpWarn =>
        BaseUrl.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
        !SecretGuard.IsLocalEndpoint(BaseUrl)
            ? Loc.T("SettingsVM_ProviderRow_HttpWarn")
            : "";
    public bool HasHttpWarn => !string.IsNullOrEmpty(HttpWarn);

    LinuxDesktopCapabilities CurrentCapabilities
    {
        get
        {
            if (getCapabilities is not null)
                return getCapabilities();
            var caps = LinuxSession.CurrentCapabilities;
            if (IsMacOs && macOsPermissions is not null)
            {
                return caps with
                {
                    DisplayServer = LinuxDisplayServer.None,
                    GlobalShortcutsSupported = true,
                    CanMonitorDoubleCopy = true,
                    CanSynthesizeInput = macOsPermissionsSnapshot.Accessibility.State == MacOsPermissionState.Granted,
                    TrayWatcherAvailable = true,
                };
            }
            return caps;
        }
    }

    public bool IsMacOs => isMacOsOverride ?? OperatingSystem.IsMacOS();
    public MacOsPermissionSnapshot MacOsPermissions => macOsPermissionsSnapshot;
    public MacOsPermissionStatus AccessibilityPermission => macOsPermissionsSnapshot.Accessibility;
    public MacOsPermissionStatus InputMonitoringPermission => macOsPermissionsSnapshot.InputMonitoring;
    public MacOsPermissionStatus MicrophonePermission => macOsPermissionsSnapshot.Microphone;
    public string AccessibilityStateLabel => SettingsViewModel.FormatPermissionState(AccessibilityPermission);
    public string InputMonitoringStateLabel => SettingsViewModel.FormatPermissionState(InputMonitoringPermission);
    public string MicrophoneStateLabel => SettingsViewModel.FormatPermissionState(MicrophonePermission);
    public bool IsAccessibilityGranted => AccessibilityPermission.State == MacOsPermissionState.Granted;
    public bool CanRequestAccessibility => AccessibilityPermission.CanRequestInline;
    public bool CanOpenAccessibilitySettings => AccessibilityPermission.CanOpenSettings;
    public bool IsInputMonitoringGranted => InputMonitoringPermission.State == MacOsPermissionState.Granted;
    public bool CanRequestInputMonitoring => InputMonitoringPermission.CanRequestInline;
    public bool CanOpenInputMonitoringSettings => InputMonitoringPermission.CanOpenSettings;
    public bool IsMicrophoneGranted => MicrophonePermission.State == MacOsPermissionState.Granted;
    public bool CanRequestMicrophone => MicrophonePermission.CanRequestInline;
    public bool CanOpenMicrophoneSettings => MicrophonePermission.CanOpenSettings;

    public string DoubleCopyTitle => IsMacOs
        ? Loc.T("Onboarding_Prefs_DoubleCopyTitle_MacOs")
        : Loc.T("Onboarding_Prefs_DoubleCopyTitle");
    public string DoubleCopyDesc => IsMacOs
        ? Loc.T("Onboarding_Prefs_DoubleCopyDesc_MacOs")
        : Loc.T("Onboarding_Prefs_DoubleCopyDesc");

    public bool IsGlobalHotkeySupported => CurrentCapabilities.GlobalShortcutsSupported;
    public bool IsDoubleCopySupported => CurrentCapabilities.CanMonitorDoubleCopy;
    public bool IsQuickTriggerSupported => IsGlobalHotkeySupported || IsDoubleCopySupported;
    public bool ShowPlatformHotkeyNotice => SettingsViewModel.ComputeShowPlatformHotkeyNotice(CurrentCapabilities);
    public bool ShowWindowsOnlyHotkeyNotice => ShowPlatformHotkeyNotice;
    public string PlatformHotkeyNoticeText => SettingsViewModel.ResolvePlatformHotkeyNoticeText(CurrentCapabilities);

    public bool IsDesktopIntegrationInstalled => desktopIntegrationStatus.IsInstalled;
    public bool ShowWaylandDesktopIntegration =>
        CurrentCapabilities.DisplayServer == LinuxDisplayServer.Wayland &&
        (!IsDesktopIntegrationInstalled ||
         desktopIntegrationStatus.NeedsShellExtension ||
         (desktopIntegrationStatus.NeedsNewLogin && !CurrentCapabilities.ShellExtensionAvailable));
    public bool CanInstallDesktopIntegration =>
        ShowWaylandDesktopIntegration &&
        !IsDesktopIntegrationBusy &&
        (!IsDesktopIntegrationInstalled || desktopIntegrationStatus.NeedsShellExtension);
    public string DesktopIntegrationNoticeText =>
        SettingsViewModel.ResolveDesktopIntegrationNoticeText(desktopIntegrationStatus, CurrentCapabilities);
    public bool HasDesktopIntegrationError => !string.IsNullOrEmpty(DesktopIntegrationError);

    partial void OnDesktopIntegrationErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasDesktopIntegrationError));

    partial void OnIsDesktopIntegrationBusyChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallDesktopIntegration));

    public string GlobalHotkeyTitle => Loc.T("Onboarding_Prefs_HotkeyTitle",
        GlobalHotkeyParser.FormatDisplay(
            string.IsNullOrWhiteSpace(settingsService.Settings.GlobalHotkey)
                ? AppSettings.DefaultGlobalHotkey
                : settingsService.Settings.GlobalHotkey,
            IsMacOs));

    public IReadOnlyList<string> HotkeyKeycaps { get; }

    public bool HasSampleOutput => !string.IsNullOrEmpty(SampleOutput);
    public bool HasSampleError => !string.IsNullOrEmpty(SampleError);
    public bool ShowSampleTranslating => SampleRunning && !HasSampleOutput;
    public bool ShowSamplePlaceholder => !HasSampleOutput && !HasSampleError && !SampleRunning;
    public string SampleButtonLabel => HasSampleError
        ? Loc.T("Footer_Retry")
        : Loc.T("Onboarding_Sample_TryButton");

    string SampleSourceLang =>
        SelectedTargetLang?.Iso is { Length: > 0 } iso &&
        (iso.Equals("en", StringComparison.OrdinalIgnoreCase) || iso.StartsWith("en_", StringComparison.OrdinalIgnoreCase))
            ? "ja"
            : "en";

    public string SampleSourceText => SampleSourceLang == "ja"
        ? "こんにちは、世界！Hakataへようこそ。"
        : "Hello! Hakata is ready to translate anything in seconds.";

    public bool HasConfiguredProvider => CollectConfiguredProviders().Count > 0;

    public string ReadySummaryText
    {
        get
        {
            var providers = CollectConfiguredProviders();
            if (providers.Count == 0)
                return Loc.T("Onboarding_Prefs_NoProviderNote");
            var first = providers[0];
            var label = first.Name.Trim().Length > 0
                ? ProviderPresetCatalog.FormatLabel(first.Name, first.Model)
                : first.BaseUrl.Trim();
            return providers.Count == 1
                ? Loc.T("Onboarding_Prefs_ReadyProvider", label)
                : Loc.T("Onboarding_Prefs_ReadyProvidersMore", label, providers.Count - 1);
        }
    }

    public OnboardingViewModel(
        SettingsService settingsService,
        HttpClient? http = null,
        IThemeApplier? themeApplier = null,
        ILanguageApplier? languageApplier = null,
        Func<LinuxDesktopCapabilities>? getCapabilities = null,
        IMacOsPermissionService? macOsPermissions = null,
        bool? isMacOsOverride = null,
        GlobalHotkeyService? hotkeyService = null,
        ILinuxDesktopIntegration? desktopIntegration = null)
    {
        this.settingsService = settingsService;
        ownsHttp = http is null;
        this.http = http ?? new HttpClient();
        this.themeApplier = themeApplier;
        this.languageApplier = languageApplier;
        this.getCapabilities = getCapabilities;
        this.macOsPermissions = macOsPermissions;
        this.hotkeyService = hotkeyService;
        this.desktopIntegration = desktopIntegration ?? new LinuxDesktopIntegration();
        this.isMacOsOverride = isMacOsOverride;
        desktopIntegrationStatus = this.desktopIntegration.GetStatus();
        macOsPermissionsSnapshot = macOsPermissions is not null
            ? macOsPermissions.GetSnapshot()
            : CreateDefaultMacOsSnapshot();

        var settings = settingsService.Settings;
        initialUiLanguage = settings.UiLanguage;
        initialTheme = settings.Theme;

        selectedUiLanguage = SettingsViewModel.ResolveUiLanguageChoice(settings.UiLanguage);
        selectedTheme = SettingsViewModel.ThemeChoices.FirstOrDefault(t => t.Value == settings.Theme)
            ?? SettingsViewModel.ThemeChoices[0];

        Presets = ProviderPresetCatalog.All.Select(p => new ProviderPreset(p)).ToList();

        // Re-running Setup Wizard from Settings must preserve existing providers instead of wiping them.
        foreach (var existing in settings.Providers)
        {
            if (!string.IsNullOrWhiteSpace(existing.BaseUrl))
                AddedProviders.Add(new AddedProviderItem(CloneProvider(existing), existing.Name?.Trim()));
        }
        isRerun = settings.OnboardingCompleted || AddedProviders.Count > 0;
        if (isRerun)
            userPickedTargetLang = true;

        selectedPreset = AddedProviders.Count > 0 ? PickNextUnusedPreset() : Presets[0];
        ApplyPreset(selectedPreset, markDirty: false);
        AddedProviders.CollectionChanged += (_, _) =>
            Notify(nameof(HasAddedProviders), nameof(CanSkipStep), nameof(HasConfiguredProvider), nameof(ReadySummaryText), nameof(CanDiscardDraft));
        ExtraModels.CollectionChanged += (_, _) =>
        {
            if (!applyingPreset)
            {
                draftDirty = true;
                draftSkipped = false;
                ClearSamplePreview();
            }
            Notify(nameof(ExtraModelsHeader), nameof(CanDiscardDraft));
        };

        TargetLangChoices = LanguageCatalog.Build([], includeAuto: false, settings.FavoriteLanguages);
        selectedTargetLang = TargetLangChoices.FirstOrDefault(l =>
                string.Equals(l.Iso, settings.TargetLang, StringComparison.OrdinalIgnoreCase))
            ?? TargetLangChoices.FirstOrDefault(l => string.Equals(l.Iso, "en", StringComparison.OrdinalIgnoreCase))
            ?? TargetLangChoices[0];

        if (!isRerun && string.Equals(settings.TargetLang, "en", StringComparison.OrdinalIgnoreCase))
            SyncTargetLangToUiLanguage(settings.UiLanguage);

        globalHotkeyEnabled = settings.GlobalHotkeyEnabled;
        doubleCopyEnabled = settings.DoubleCopyEnabled;
        selectedQuickTranslateAction = SettingsViewModel.QuickTranslateActionChoices.FirstOrDefault(a => a.Value == settings.QuickTranslateAction)
            ?? SettingsViewModel.QuickTranslateActionChoices[0];

        var hotkeyText = string.IsNullOrWhiteSpace(settings.GlobalHotkey)
            ? AppSettings.DefaultGlobalHotkey
            : settings.GlobalHotkey;
        var displayHotkey = GlobalHotkeyParser.FormatDisplay(hotkeyText, IsMacOs);
        HotkeyKeycaps = displayHotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
        if (macOsPermissions is not null)
        {
            var weakSelf = new WeakReference<OnboardingViewModel>(this);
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
        {
            var weakSelf = new WeakReference<OnboardingViewModel>(this);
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
                nameof(ShowPlatformHotkeyNotice),
                nameof(ShowWindowsOnlyHotkeyNotice),
                nameof(PlatformHotkeyNoticeText),
                nameof(ShowWaylandDesktopIntegration),
                nameof(CanInstallDesktopIntegration));
        });
    }

    public void RefreshDesktopIntegrationStatus()
    {
        if (disposed) return;
        desktopIntegrationStatus = desktopIntegration.GetStatus();
        Notify(
            nameof(IsDesktopIntegrationInstalled),
            nameof(ShowWaylandDesktopIntegration),
            nameof(CanInstallDesktopIntegration),
            nameof(DesktopIntegrationNoticeText));
    }

    [RelayCommand]
    async Task InstallDesktopIntegrationAsync()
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
            {
                var effectiveHotkey = string.IsNullOrWhiteSpace(settingsService.Settings.GlobalHotkey)
                    ? AppSettings.DefaultGlobalHotkey
                    : settingsService.Settings.GlobalHotkey;
                _ = await hotkeyService.TriggerWaylandPortalRegistrationAsync(effectiveHotkey);
            }

            if (!disposed)
                RefreshDesktopIntegrationStatus();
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

    void RefreshLocalized()
    {
        foreach (var preset in Presets) preset.RefreshLocalized();
        Notify(
            nameof(StepIndicatorText),
            nameof(PrimaryButtonText),
            nameof(KeyPlaceholder),
            nameof(ApiKeyFieldLabel),
            nameof(HttpWarn),
            nameof(HasHttpWarn),
            nameof(GlobalHotkeyTitle),
            nameof(DoubleCopyTitle),
            nameof(DoubleCopyDesc),
            nameof(PlatformHotkeyNoticeText),
            nameof(DesktopIntegrationNoticeText),
            nameof(AccessibilityStateLabel),
            nameof(InputMonitoringStateLabel),
            nameof(MicrophoneStateLabel),
            nameof(ReadySummaryText),
            nameof(ExtraModelsHeader),
            nameof(SampleButtonLabel));
    }

    static MacOsPermissionSnapshot CreateDefaultMacOsSnapshot() => new(
        new MacOsPermissionStatus(MacOsPermissionKind.Accessibility, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        new MacOsPermissionStatus(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        new MacOsPermissionStatus(MacOsPermissionKind.Microphone, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        new MacOsPermissionStatus(MacOsPermissionKind.Keychain, MacOsPermissionState.Unavailable, false, false, "not-macos"),
        IsPackagedBundle: false,
        HasMicUsageDescription: false);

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
            nameof(InputMonitoringPermission),
            nameof(MicrophonePermission),
            nameof(AccessibilityStateLabel),
            nameof(InputMonitoringStateLabel),
            nameof(MicrophoneStateLabel),
            nameof(IsAccessibilityGranted),
            nameof(CanRequestAccessibility),
            nameof(CanOpenAccessibilitySettings),
            nameof(IsInputMonitoringGranted),
            nameof(CanRequestInputMonitoring),
            nameof(CanOpenInputMonitoringSettings),
            nameof(IsMicrophoneGranted),
            nameof(CanRequestMicrophone),
            nameof(CanOpenMicrophoneSettings),
            nameof(IsGlobalHotkeySupported),
            nameof(IsDoubleCopySupported),
            nameof(IsQuickTriggerSupported),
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
    async Task RequestAccessibilityAsync()
    {
        if (disposed || macOsPermissions is null) return;
        _ = await macOsPermissions.RequestAsync(MacOsPermissionKind.Accessibility);
        if (!disposed)
            UiThread.PostOrRun(() => { if (!disposed) RefreshPermissions(); });
    }

    [RelayCommand]
    async Task RequestInputMonitoringAsync()
    {
        if (disposed || macOsPermissions is null) return;
        _ = await macOsPermissions.RequestAsync(MacOsPermissionKind.InputMonitoring);
        if (!disposed)
            UiThread.PostOrRun(() => { if (!disposed) RefreshPermissions(); });
    }

    [RelayCommand]
    async Task RequestMicrophoneAsync()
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

    partial void OnStepChanged(int value)
    {
        CancelProbe();
        ClearSamplePreview();
        ValidationError = "";
        Notify(
            nameof(IsWelcomeStep),
            nameof(IsProviderStep),
            nameof(IsPreferencesStep),
            nameof(CanGoBack),
            nameof(CanSkipStep),
            nameof(CanDiscardDraft),
            nameof(IsStep0Active),
            nameof(IsStep1Active),
            nameof(IsStep2Active),
            nameof(IsStep0Done),
            nameof(IsStep1Done),
            nameof(StepIndicatorText),
            nameof(PrimaryButtonText),
            nameof(HasConfiguredProvider),
            nameof(ReadySummaryText));
        if (value == 1 && !localScanStarted)
        {
            localScanStarted = true;
            _ = DetectLocalServersAsync();
        }
    }

    partial void OnSelectedUiLanguageChanged(SettingsViewModel.UiLanguageChoice value)
    {
        if (value is null) return;
        languageApplier?.Apply(value.Code);
        if (!userPickedTargetLang)
            SyncTargetLangToUiLanguage(value.Code);
    }

    partial void OnSelectedTargetLangChanged(LangItem value)
    {
        if (!syncingTargetLang)
            userPickedTargetLang = true;
        ClearSamplePreview();
        OnPropertyChanged(nameof(SampleSourceText));
    }

    partial void OnSampleOutputChanged(string value) =>
        Notify(nameof(HasSampleOutput), nameof(ShowSampleTranslating), nameof(ShowSamplePlaceholder));

    partial void OnSampleErrorChanged(string value) =>
        Notify(nameof(HasSampleError), nameof(ShowSamplePlaceholder), nameof(SampleButtonLabel));

    partial void OnSampleRunningChanged(bool value) =>
        Notify(nameof(ShowSampleTranslating), nameof(ShowSamplePlaceholder), nameof(SampleButtonLabel));

    partial void OnIsAdvancingChanged(bool value) =>
        Notify(nameof(IsBusyAdvancing), nameof(CanNavigate), nameof(CanTestOrAddProvider));

    partial void OnTestingConnectionChanged(bool value) =>
        OnPropertyChanged(nameof(CanTestOrAddProvider));

    void SyncTargetLangToUiLanguage(string? uiCode)
    {
        var effective = string.IsNullOrWhiteSpace(uiCode) || string.Equals(uiCode, Loc.SystemCode, StringComparison.OrdinalIgnoreCase)
            ? Loc.Instance.CurrentCode
            : uiCode.Trim();
        var mapped = effective.Replace('-', '_');
        var match = TargetLangChoices.FirstOrDefault(l => string.Equals(l.Iso, mapped, StringComparison.OrdinalIgnoreCase))
            ?? TargetLangChoices.FirstOrDefault(l =>
                effective.Length >= 2 && string.Equals(l.Iso, effective[..2], StringComparison.OrdinalIgnoreCase));
        if (match is null) return;
        syncingTargetLang = true;
        try { SelectedTargetLang = match; }
        finally { syncingTargetLang = false; }
    }

    partial void OnSelectedThemeChanged(SettingsViewModel.ThemeChoice value)
    {
        if (value is null) return;
        themeApplier?.Apply(value.Value);
    }

    partial void OnShowKeyChanged(bool value) => OnPropertyChanged(nameof(KeyIcon));

    partial void OnBaseUrlChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
            ConnectionSucceeded = false;
            ConnectionStatus = "";
            ConnectionStatusDetail = "";
            ClearSamplePreview();
            QueueAutoProbe();
        }
        ValidationError = "";
        Notify(nameof(KeyPlaceholder), nameof(ApiKeyFieldLabel), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText), nameof(CanDiscardDraft));
    }

    partial void OnProviderNameChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
            ClearSamplePreview();
        }
        ValidationError = "";
        Notify(nameof(ReadySummaryText), nameof(CanDiscardDraft));
    }

    partial void OnApiKeyChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
            ConnectionSucceeded = false;
            ConnectionStatus = "";
            ConnectionStatusDetail = "";
            ClearSamplePreview();
            OnPropertyChanged(nameof(CanDiscardDraft));
            QueueAutoProbe();
        }
        ValidationError = "";
    }

    partial void OnModelChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
            ClearSamplePreview();
            OnPropertyChanged(nameof(CanDiscardDraft));
        }
        ValidationError = "";
        OnPropertyChanged(nameof(ReadySummaryText));
    }

    partial void OnConnectionStatusChanged(string value) =>
        Notify(nameof(HasConnectionStatus), nameof(ConnectionFailed));

    partial void OnConnectionSucceededChanged(bool value) =>
        OnPropertyChanged(nameof(ConnectionFailed));

    partial void OnValidationErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasValidationError));

    [RelayCommand]
    void SelectPreset(ProviderPreset? preset)
    {
        if (IsAdvancing || preset is null) return;
        if (editingOriginal is not null)
            providersEdited = true;
        editingOriginal = null;
        editingOriginalName = null;
        SelectedPreset = preset;
        ApplyPreset(preset, markDirty: true);
    }

    void ApplyPreset(ProviderPreset preset, bool markDirty)
    {
        CancelProbe();
        ClearSamplePreview();
        applyingPreset = true;
        try
        {
            foreach (var p in Presets)
                p.IsSelected = ReferenceEquals(p, preset);
            ProviderName = preset.DefaultName;
            BaseUrl = preset.BaseUrl;
            // Never carry an API key across presets — switching from OpenAI to OpenRouter must not
            // auto-probe the new endpoint with the previous provider's key.
            ApiKey = "";
            Model = "";
            ConnectionStatus = "";
            ConnectionStatusDetail = "";
            ConnectionSucceeded = false;
            ValidationError = "";
            Models.Clear();
            ExtraModels.Clear();
            ExtraModelsExpanded = false;
            draftModelPrices = null;
            draftDirty = markDirty;
            draftSkipped = false;
            if (!markDirty)
            {
                editingIndex = null;
                editingOriginal = null;
                editingOriginalName = null;
            }
        }
        finally
        {
            applyingPreset = false;
        }
        Notify(nameof(KeyPlaceholder), nameof(ApiKeyFieldLabel), nameof(HasApiKeyUrl), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText), nameof(CanDiscardDraft));
        if (markDirty && preset.IsLocal && Step == 1)
            QueueAutoProbe();
    }

    /// <summary>Quietly pings local OpenAI-compatible servers (Ollama, LM Studio) so running instances get a badge.</summary>
    internal async Task DetectLocalServersAsync()
    {
        CancelLocalDetect();
        var cts = new CancellationTokenSource();
        localDetectCts = cts;
        try
        {
            var tasks = Presets.Where(p => p.IsLocal && !string.IsNullOrWhiteSpace(p.BaseUrl))
                .Select(p => ProbeLocalPresetAsync(p, cts.Token));
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(localDetectCts, cts))
                localDetectCts = null;
            cts.Dispose();
        }
    }

    async Task ProbeLocalPresetAsync(ProviderPreset preset, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(LocalDetectTimeout);
        try
        {
            var catalog = await CatalogApi.ListModelCatalogAsync(http, preset.BaseUrl, "", timeoutCts.Token);
            if (disposed || ct.IsCancellationRequested) return;
            preset.IsDetected = true;
            var existing = settingsService.GetCachedCatalogs(preset.BaseUrl, "");
            settingsService.SetCachedCatalogs(preset.BaseUrl, "", new CachedCatalogs(
                catalog,
                existing?.Speech ?? Array.Empty<ModelListing>(),
                existing?.Sound ?? Array.Empty<ModelListing>(),
                DateTimeOffset.UtcNow,
                HasAudio: existing?.HasAudio ?? false));
        }
        catch (Exception)
        {
            // Not running locally — ignore quietly
        }
    }

    [RelayCommand]
    void OpenApiKeyPage()
    {
        var url = SelectedPreset.ApiKeyUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!LinkGuard.IsFetchableLink(url, out var uri, requireHttps: true) || !LinkGuard.OpenExternal(uri.AbsoluteUri))
        {
            ValidationError = Loc.T("SettingsVM_About_OpenBrowserFailed", url);
            return;
        }
        ValidationError = "";
    }

    void ClearSamplePreview()
    {
        CancelSample();
        SampleOutput = "";
        SampleError = "";
        SampleErrorDetail = "";
    }

    [RelayCommand]
    async Task RunSampleTranslationAsync()
    {
        var providers = CollectConfiguredProviders();
        if (providers.Count == 0) return;

        CancelSample();
        var cts = new CancellationTokenSource();
        sampleCts = cts;
        SampleRunning = true;
        SampleOutput = "";
        SampleError = "";
        SampleErrorDetail = "";

        var previewSettings = new AppSettings
        {
            ProxyUrl = settingsService.Settings.ProxyUrl,
            CustomHeaders = settingsService.Settings.CustomHeaders,
        };
        previewSettings.Providers.AddRange(providers);

        var targetIso = SelectedTargetLang?.Iso is { Length: > 0 } iso ? iso : "en";
        var provider = new OpenAiCompatibleProvider(http, previewSettings);
        var sb = new StringBuilder();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            await foreach (var chunk in provider.TranslateAsync(
                SampleSourceText, SampleSourceLang, targetIso,
                new TranslationOptions(), QualityTier.Standard, timeoutCts.Token))
            {
                if (disposed || cts.IsCancellationRequested) return;
                sb.Append(chunk);
                SampleOutput = sb.ToString();
            }
            if (!disposed && !cts.IsCancellationRequested && sb.Length == 0)
                SampleError = Loc.T("Onboarding_Sample_EmptyResponse");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || disposed)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            SampleError = Loc.T("Onboarding_Provider_Timeout");
        }
        catch (Exception ex)
        {
            if (disposed || cts.IsCancellationRequested) return;
            var route = previewSettings.Route(QualityTier.Standard);
            var reqUrl = ProviderErrors.SafeUrl(() => ProviderUrls.Endpoint(route.BaseUrl));
            SampleError = ProviderErrors.StatusMessage(ex, Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':', '\uFF1A'), reqUrl);
            SampleErrorDetail = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(sampleCts, cts))
            {
                SampleRunning = false;
                sampleCts = null;
            }
            cts.Dispose();
        }
    }

    void QueueAutoProbe()
    {
        if (disposed || Step != 1) return;
        var url = BaseUrl.Trim();
        if (!SettingsValidator.IsHttp(url))
        {
            CancelProbe();
            return;
        }
        if (!IsCurrentEndpointLocal && string.IsNullOrWhiteSpace(ApiKey))
        {
            CancelProbe();
            return;
        }
        _ = TrackProbe(RunProbeAsync(AutoProbeDelay));
    }

    [RelayCommand]
    void AddAnotherProvider()
    {
        if (IsAdvancing) return;
        ValidationError = "";
        var error = ValidateProviderStep();
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        ApplySuggestedCloudModelIfEmpty();
        ClearSamplePreview();

        var insertAt = editingIndex is { } idx
            ? Math.Clamp(idx, 0, AddedProviders.Count)
            : AddedProviders.Count;
        AddedProviders.Insert(insertAt, new AddedProviderItem(BuildDraftConfig(), editingOriginalName));
        providersEdited = true;
        editingIndex = null;
        editingOriginal = null;
        editingOriginalName = null;

        // Pick the next preset not yet in AddedProviders so adding a second provider feels effortless
        var nextPreset = PickNextUnusedPreset();
        SelectedPreset = nextPreset;
        ApplyPreset(nextPreset, markDirty: false);
    }

    [RelayCommand]
    void RemoveAddedProvider(AddedProviderItem? item)
    {
        if (IsAdvancing || item is null) return;
        var removedIndex = AddedProviders.IndexOf(item);
        if (removedIndex < 0) return;
        AddedProviders.RemoveAt(removedIndex);
        if (editingIndex is { } ei && removedIndex < ei)
            editingIndex = ei - 1;
        providersEdited = true;
        ValidationError = "";
        ClearSamplePreview();
    }

    [RelayCommand]
    void EditAddedProvider(AddedProviderItem? item)
    {
        if (IsAdvancing || item is null) return;
        var index = AddedProviders.IndexOf(item);
        if (index < 0) return;

        // Preserve the current draft before loading the clicked chip into the form.
        // If an edited draft fails validation, refuse to switch chips instead of silently dropping it.
        ProviderConfig? stashed = null;
        string? stashedOriginalName = null;
        int? stashIndex = null;
        if (draftDirty)
        {
            var err = ValidateProviderStep();
            if (err is null)
            {
                ApplySuggestedCloudModelIfEmpty();
                stashed = BuildDraftConfig();
                stashedOriginalName = editingOriginalName;
                stashIndex = editingIndex;
            }
            else if (editingOriginal is not null && DraftMatchesConfig(editingOriginal))
            {
                stashed = editingOriginal;
                stashedOriginalName = editingOriginalName;
                stashIndex = editingIndex;
            }
            else
            {
                ValidationError = err;
                return;
            }
        }

        AddedProviders.RemoveAt(index);
        if (stashed is not null)
        {
            var insertAt = stashIndex is { } si ? Math.Clamp(si, 0, AddedProviders.Count) : AddedProviders.Count;
            AddedProviders.Insert(insertAt, new AddedProviderItem(stashed, stashedOriginalName));
            if (insertAt <= index)
                index++;
        }

        editingIndex = index;
        editingOriginal = CloneProvider(item.Config);
        editingOriginalName = item.OriginalName;

        var match = Presets.FirstOrDefault(p =>
                p.BaseUrl.Length > 0 &&
                string.Equals(p.BaseUrl, item.Config.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? Presets[^1];

        CancelProbe();
        ClearSamplePreview();
        applyingPreset = true;
        try
        {
            SelectedPreset = match;
            foreach (var p in Presets)
                p.IsSelected = ReferenceEquals(p, match);
            ProviderName = item.Config.Name;
            BaseUrl = item.Config.BaseUrl;
            ApiKey = item.Config.ApiKey;
            Model = item.Config.Model;
            ConnectionStatus = "";
            ConnectionStatusDetail = "";
            ConnectionSucceeded = false;
            ValidationError = "";
            Models.Clear();
            if (settingsService.GetCachedCatalogs(item.Config.BaseUrl.Trim(), item.Config.ApiKey.Trim()) is { } cached)
                CollectionSync.ReplaceIfChanged(Models, cached.Chat.Select(m => m.Id).ToList());
            ExtraModels.Clear();
            foreach (var extra in item.Config.ExtraModels ?? [])
                ExtraModels.Add(new ExtraModelRow(extra, Models, RemoveExtraModel, OnExtraModelEdited));
            ExtraModelsExpanded = ExtraModels.Count > 0;
            draftModelPrices = ClonePrices(item.Config.ModelPrices);
            draftDirty = true;
            draftSkipped = false;
        }
        finally
        {
            applyingPreset = false;
        }
        Notify(nameof(KeyPlaceholder), nameof(ApiKeyFieldLabel), nameof(HasApiKeyUrl), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText), nameof(CanDiscardDraft));
    }

    [RelayCommand]
    void AddExtraModel()
    {
        if (IsAdvancing) return;
        ExtraModelsExpanded = true;
        ExtraModels.Add(new ExtraModelRow("", Models, RemoveExtraModel, OnExtraModelEdited));
    }

    internal void RemoveExtraModel(ExtraModelRow row)
    {
        if (IsAdvancing) return;
        ExtraModels.Remove(row);
    }

    internal void OnExtraModelEdited()
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
            ClearSamplePreview();
        }
        ValidationError = "";
        OnPropertyChanged(nameof(CanDiscardDraft));
    }

    [RelayCommand]
    void ToggleKey() => ShowKey = !ShowKey;

    Task? activeProbeTask;

    [RelayCommand]
    Task TestConnectionAsync()
    {
        if (IsAdvancing) return Task.CompletedTask;
        return TrackProbe(RunProbeAsync(TimeSpan.Zero));
    }

    Task TrackProbe(Task task)
    {
        activeProbeTask = task;
        return task;
    }

    async Task RunProbeAsync(TimeSpan delay)
    {
        CancelProbe();
        ValidationError = "";
        var label = string.IsNullOrWhiteSpace(ProviderName) ? BaseUrl.Trim() : ProviderName.Trim();
        if (!ProviderProbeService.ValidateBaseUrl(BaseUrl, label, out var url, out var error))
        {
            ConnectionSucceeded = false;
            ConnectionStatus = "";
            ConnectionStatusDetail = "";
            if (delay == TimeSpan.Zero)
                ValidationError = error!;
            return;
        }

        var cts = new CancellationTokenSource();
        probeCts = cts;
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cts.Token);
            if (disposed || cts.IsCancellationRequested) return;

            TestingConnection = true;
            ConnectionSucceeded = false;
            ConnectionStatusDetail = "";
            ConnectionStatus = Loc.T("Onboarding_Provider_Testing");

            var result = await ProviderProbeService.ProbeAsync(
                http, settingsService, url, ApiKey, settingsService.Settings.CustomHeaders, includeAudio: false, ct: cts.Token);
            if (disposed || cts.IsCancellationRequested) return;

            if (!result.Succeeded)
            {
                ConnectionSucceeded = false;
                ConnectionStatus = result.TimedOut
                    ? Loc.T("Onboarding_Provider_Timeout")
                    : result.ErrorStatus ?? "";
                ConnectionStatusDetail = result.ErrorDetail ?? "";
                return;
            }

            var catalog = result.Chat!;
            CollectionSync.ReplaceIfChanged(Models, catalog.Select(m => m.Id).ToList());

            if (catalog.Count > 0)
            {
                PickBestModel(catalog);
                ConnectionSucceeded = true;
                ConnectionStatus = Loc.T("Onboarding_Provider_Connected", catalog.Count);
            }
            else
            {
                ConnectionSucceeded = true;
                ConnectionStatus = Loc.T("Onboarding_Provider_ConnectedNoModels");
            }
            if (delay == TimeSpan.Zero)
            {
                draftDirty = true;
                draftSkipped = false;
                ClearSamplePreview();
                Notify(nameof(CanDiscardDraft), nameof(HasConfiguredProvider), nameof(ReadySummaryText));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || disposed)
        {
            return;
        }
        catch (Exception ex)
        {
            if (disposed || cts.IsCancellationRequested) return;
            ConnectionSucceeded = false;
            ConnectionStatus = ProviderProbeService.FormatFailureStatus(url, ex);
            ConnectionStatusDetail = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(probeCts, cts))
            {
                TestingConnection = false;
                probeCts = null;
            }
            cts.Dispose();
        }
    }

    void PickBestModel(IReadOnlyList<ModelListing> catalog)
    {
        var current = Model.Trim();
        if (current.Length > 0 && catalog.Any(m => string.Equals(m.Id, current, StringComparison.OrdinalIgnoreCase)))
            return;
        var suggested = SelectedPreset.SuggestedModel;
        var picked = ProviderPresetCatalog.PickDefaultModel(catalog, suggested);
        // Preserve a custom typed model id when the preset's suggested model is absent from the catalog
        if (current.Length > 0 && !string.Equals(picked, suggested.Trim(), StringComparison.OrdinalIgnoreCase))
            return;
        if (picked is null) return;

        applyingPreset = true;
        try { Model = picked; }
        finally { applyingPreset = false; }
    }

    [RelayCommand]
    void Back()
    {
        if (IsAdvancing) return;
        if (Step > 0) Step--;
    }

    [RelayCommand]
    void DiscardDraft()
    {
        if (IsAdvancing || !CanDiscardDraft) return;
        CancelProbe();
        ClearSamplePreview();
        if (editingOriginal is not null)
        {
            var insertAt = editingIndex is { } idx ? Math.Clamp(idx, 0, AddedProviders.Count) : AddedProviders.Count;
            AddedProviders.Insert(insertAt, new AddedProviderItem(editingOriginal, editingOriginalName));
            editingOriginal = null;
            editingOriginalName = null;
            editingIndex = null;
        }
        var nextPreset = PickNextUnusedPreset();
        SelectedPreset = nextPreset;
        ApplyPreset(nextPreset, markDirty: false);
        draftSkipped = true;
        Step = 2;
    }

    [RelayCommand]
    async Task Next()
    {
        if (IsAdvancing) return;
        ValidationError = "";
        if (Step == 0)
        {
            Step = 1;
            return;
        }
        if (Step == 1)
        {
            if (AddedProviders.Count > 0 && !draftDirty)
            {
                draftSkipped = true;
                Step = 2;
                return;
            }
            // Wait for an in-flight connection probe instead of cancelling it and leaving Model blank.
            if (TestingConnection && activeProbeTask is { IsCompleted: false } pending)
            {
                IsAdvancing = true;
                try { await pending; }
                catch (Exception) { /* handled inside RunProbeAsync */ }
                finally { IsAdvancing = false; }
                if (disposed || Step != 1) return;
            }
            ApplySuggestedCloudModelIfEmpty();
            var error = ValidateProviderStep();
            if (error is not null)
            {
                ValidationError = error;
                return;
            }
            draftSkipped = false;
            Step = 2;
            return;
        }
        Finish();
    }

    void ApplySuggestedCloudModelIfEmpty()
    {
        if (!SelectedPreset.IsLocal &&
            !SecretGuard.IsLocalEndpoint(BaseUrl) &&
            string.IsNullOrWhiteSpace(Model) &&
            !string.IsNullOrWhiteSpace(SelectedPreset.SuggestedModel) &&
            string.Equals(BaseUrl.Trim(), SelectedPreset.BaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            applyingPreset = true;
            try { Model = SelectedPreset.SuggestedModel; }
            finally { applyingPreset = false; }
        }
    }

    string? ValidateProviderStep()
    {
        var url = BaseUrl.Trim();
        var name = ProviderName.Trim();
        var key = ApiKey.Trim();
        var mod = Model.Trim();

        if (url.Length == 0)
        {
            return key.Length > 0 || mod.Length > 0 ||
                   SelectedPreset.IsLocal ||
                   string.Equals(SelectedPreset.Id, "custom", StringComparison.Ordinal)
                ? Loc.T("Validation_ProviderMissingBaseUrl")
                : Loc.T("Onboarding_Provider_KeyRequired");
        }
        if (name.Length == 0)
            return Loc.T("Validation_ProviderMissingName");
        if (!SettingsValidator.IsHttp(url))
            return Loc.T("Validation_ProviderInvalidBaseUrl", name);
        if (AddedProviders.Any(p => ProviderConfig.SameName(p.Config.Name, name)))
            return Loc.T("Validation_ProviderDuplicateName", name);
        var isLocalUrl = SecretGuard.IsLocalEndpoint(url);
        var hadKeylessNonLocalOriginal = editingOriginal is { ApiKey.Length: 0 } orig &&
            !SecretGuard.IsLocalEndpoint(orig.BaseUrl);
        if (key.Length == 0 && !isLocalUrl && !ConnectionSucceeded && !hadKeylessNonLocalOriginal)
            return Loc.T("Onboarding_Provider_KeyRequired");
        var hasApplicableSuggestedModel = !SelectedPreset.IsLocal &&
            !string.IsNullOrWhiteSpace(SelectedPreset.SuggestedModel) &&
            string.Equals(url, SelectedPreset.BaseUrl, StringComparison.OrdinalIgnoreCase);
        if (mod.Length == 0 && !isLocalUrl && !hasApplicableSuggestedModel)
            return Loc.T("Validation_TierMissingModel", Loc.T("Settings_Providers_DefaultModel_Label"));
        return null;
    }

    ProviderPreset PickNextUnusedPreset() =>
        Presets.FirstOrDefault(p =>
            p.Id != "custom" &&
            !AddedProviders.Any(a => ProviderConfig.SameName(a.Config.Name, p.DefaultName)))
        ?? Presets[^1];

    static Dictionary<string, ModelPrice> ClonePrices(Dictionary<string, ModelPrice>? source)
    {
        var copy = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return copy;
        foreach (var (key, value) in source)
        {
            if (value is not null)
                copy[key] = new ModelPrice { Input = value.Input, Output = value.Output };
        }
        return copy;
    }

    static ProviderConfig CloneProvider(ProviderConfig src) => new()
    {
        Name = src.Name ?? "",
        BaseUrl = src.BaseUrl ?? "",
        ApiKey = src.ApiKey ?? "",
        Model = src.Model ?? "",
        ExtraModels = [.. src.ExtraModels ?? []],
        ModelPrices = ClonePrices(src.ModelPrices),
    };

    ProviderConfig BuildDraftConfig() => new()
    {
        Name = ProviderName.Trim() is { Length: > 0 } name ? name : "Provider 1",
        BaseUrl = BaseUrl.Trim(),
        ApiKey = ApiKey.Trim(),
        Model = Model.Trim(),
        ExtraModels = ProviderRow.ParseIds(ExtraModels.Select(r => r.Id)),
        ModelPrices = ClonePrices(draftModelPrices),
    };

    bool DraftMatchesConfig(ProviderConfig cfg) =>
        string.Equals(ProviderName.Trim(), (cfg.Name ?? "").Trim(), StringComparison.Ordinal) &&
        string.Equals(BaseUrl.Trim(), (cfg.BaseUrl ?? "").Trim(), StringComparison.Ordinal) &&
        string.Equals(ApiKey.Trim(), (cfg.ApiKey ?? "").Trim(), StringComparison.Ordinal) &&
        string.Equals(Model.Trim(), (cfg.Model ?? "").Trim(), StringComparison.Ordinal) &&
        ProviderRow.ParseIds(ExtraModels.Select(r => r.Id))
            .SequenceEqual(ProviderRow.ParseIds(cfg.ExtraModels), StringComparer.Ordinal);

    List<AddedProviderItem> CollectConfiguredProviderItems()
    {
        var list = AddedProviders.ToList();
        var includeDraft = !draftSkipped && (list.Count == 0 || draftDirty) && ValidateProviderStep() is null;
        if (includeDraft)
        {
            var insertAt = editingIndex is { } idx ? Math.Clamp(idx, 0, list.Count) : list.Count;
            list.Insert(insertAt, new AddedProviderItem(BuildDraftConfig(), editingOriginalName));
        }
        return list;
    }

    List<ProviderConfig> CollectConfiguredProviders() =>
        CollectConfiguredProviderItems().Select(p => p.Config).ToList();

    static void ReconcileSlot(
        ref string provider,
        ref string model,
        ref string? effort,
        IReadOnlyDictionary<string, string> renamed,
        IReadOnlyList<ProviderConfig> configured,
        bool primaryChanged)
    {
        var trimmed = provider?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            if (primaryChanged)
            {
                model = "";
                if (effort is not null) effort = "";
            }
            return;
        }
        if (renamed.TryGetValue(trimmed, out var nextName))
        {
            provider = nextName;
            return;
        }
        var existing = configured.FirstOrDefault(p => ProviderConfig.SameName(p.Name, trimmed));
        if (existing is not null)
        {
            provider = existing.Name;
            return;
        }
        provider = "";
        model = "";
        if (effort is not null) effort = "";
    }

    void Finish()
    {
        if (Completed || disposed) return;
        CancelProbe();
        var settings = settingsService.Settings;
        ApplyAppearanceTo(settings);

        var configuredItems = CollectConfiguredProviderItems();
        if (configuredItems.Count > 0 || providersEdited)
        {
            var oldPrimaryName = settings.Providers.FirstOrDefault()?.Name?.Trim() ?? "";
            var configured = configuredItems.Select(i => i.Config).ToList();
            var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in configuredItems)
            {
                var orig = item.OriginalName?.Trim() ?? "";
                var current = item.Config.Name?.Trim() ?? "";
                if (orig.Length > 0 && current.Length > 0 && !renamed.ContainsKey(orig))
                    renamed[orig] = current;
            }
            var primaryChanged = configured.Count == 0 ||
                (oldPrimaryName.Length > 0 &&
                 !ProviderConfig.SameName(oldPrimaryName, configuredItems[0].OriginalName?.Trim() ?? "") &&
                 !ProviderConfig.SameName(oldPrimaryName, configured[0].Name?.Trim() ?? ""));

            settings.Providers.Clear();
            if (configured.Count > 0)
                settings.Providers.AddRange(configured);

            var bp = settings.BasicProvider; var bm = settings.BasicModel; string? be = settings.BasicEffort;
            ReconcileSlot(ref bp, ref bm, ref be, renamed, configured, primaryChanged);
            settings.BasicProvider = bp; settings.BasicModel = bm; settings.BasicEffort = be!;

            var sp = settings.StandardProvider; var sm = settings.StandardModel; string? se = settings.StandardEffort;
            ReconcileSlot(ref sp, ref sm, ref se, renamed, configured, primaryChanged);
            settings.StandardProvider = sp; settings.StandardModel = sm; settings.StandardEffort = se!;

            var xp = settings.BestProvider; var xm = settings.BestModel; string? xe = settings.BestEffort;
            ReconcileSlot(ref xp, ref xm, ref xe, renamed, configured, primaryChanged);
            settings.BestProvider = xp; settings.BestModel = xm; settings.BestEffort = xe!;

            var qp = settings.QuickTranslateProvider; var qm = settings.QuickTranslateModel; string? qe = settings.QuickTranslateEffort;
            ReconcileSlot(ref qp, ref qm, ref qe, renamed, configured, primaryChanged);
            settings.QuickTranslateProvider = qp; settings.QuickTranslateModel = qm; settings.QuickTranslateEffort = qe!;

            var sttP = settings.SpeechProvider; var sttM = settings.SpeechModel; string? noEffort = null;
            ReconcileSlot(ref sttP, ref sttM, ref noEffort, renamed, configured, primaryChanged);
            settings.SpeechProvider = sttP; settings.SpeechModel = sttM;

            var ttsP = settings.SoundProvider; var ttsM = settings.SoundModel;
            ReconcileSlot(ref ttsP, ref ttsM, ref noEffort, renamed, configured, primaryChanged);
            settings.SoundProvider = ttsP; settings.SoundModel = ttsM;
        }

        if (SelectedTargetLang is { Iso.Length: > 0 } target)
            settings.TargetLang = target.Iso;

        settings.GlobalHotkeyEnabled = GlobalHotkeyEnabled;
        settings.DoubleCopyEnabled = DoubleCopyEnabled;
        if (SelectedQuickTranslateAction is not null)
            settings.QuickTranslateAction = SelectedQuickTranslateAction.Value;
        settings.OnboardingCompleted = true;

        try
        {
            settingsService.Save();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
        Completed = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void Skip()
    {
        if (IsAdvancing || Step != 1) return;
        CancelProbe();
        ClearSamplePreview();
        ValidationError = "";
        if (editingOriginal is not null)
        {
            var insertAt = editingIndex is { } idx ? Math.Clamp(idx, 0, AddedProviders.Count) : AddedProviders.Count;
            AddedProviders.Insert(insertAt, new AddedProviderItem(editingOriginal, editingOriginalName));
            editingOriginal = null;
            editingOriginalName = null;
            editingIndex = null;
            var nextPreset = PickNextUnusedPreset();
            SelectedPreset = nextPreset;
            ApplyPreset(nextPreset, markDirty: false);
        }
        draftSkipped = true;
        draftDirty = false;
        Step = 2;
    }

    /// <summary>Called when the user closes the window via the OS titlebar or Escape.</summary>
    internal void MarkDismissed(bool persistFirstRun = true)
    {
        if (Completed) return;
        if (!persistFirstRun || settingsService.Settings.OnboardingCompleted)
        {
            RevertAppearancePreview();
            return;
        }
        var settings = settingsService.Settings;
        ApplyAppearanceTo(settings);
        settings.OnboardingCompleted = true;
        try
        {
            settingsService.Save();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
    }

    public void SuppressRollbackOnDispose() => suppressRollbackOnDispose = true;

    void RevertAppearancePreview()
    {
        if (appearanceReverted || suppressRollbackOnDispose) return;
        appearanceReverted = true;
        languageApplier?.Apply(initialUiLanguage);
        themeApplier?.Apply(initialTheme);
    }

    void ApplyAppearanceTo(AppSettings settings)
    {
        if (SelectedUiLanguage is not null)
            settings.UiLanguage = SelectedUiLanguage.Code;
        if (SelectedTheme is not null)
            settings.Theme = SelectedTheme.Value;
    }

    void CancelProbe() => Cts.SafeCancel(probeCts);
    void CancelLocalDetect() => Cts.SafeCancel(localDetectCts);
    void CancelSample() => Cts.SafeCancel(sampleCts);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (capabilitiesChangedHandler is not null)
            LinuxSession.CapabilitiesChanged -= capabilitiesChangedHandler;
        if (macOsPermissions is not null && macOsSnapshotHandler is not null)
            macOsPermissions.SnapshotChanged -= macOsSnapshotHandler;
        if (!Completed && settingsService.Settings.OnboardingCompleted)
            RevertAppearancePreview();
        CancelProbe();
        CancelLocalDetect();
        CancelSample();
        if (ownsHttp) http.Dispose();
    }
}
