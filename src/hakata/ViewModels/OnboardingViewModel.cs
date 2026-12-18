using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan LocalDetectTimeout = TimeSpan.FromMilliseconds(450);
    static readonly TimeSpan AutoProbeDelay = TimeSpan.FromMilliseconds(500);

    readonly SettingsService settingsService;
    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly IThemeApplier? themeApplier;
    readonly ILanguageApplier? languageApplier;
    CancellationTokenSource? probeCts;
    CancellationTokenSource? localDetectCts;
    CancellationTokenSource? sampleCts;
    bool disposed;
    bool applyingPreset;
    bool draftDirty;
    bool draftSkipped;
    bool localScanStarted;
    bool syncingTargetLang;
    bool userPickedTargetLang;

    /// <summary>One hand-entered optional model id on Step 2, matching <see cref="ProviderRow.ExtraModelRow"/>.</summary>
    public sealed partial class ExtraModelRow : Observable
    {
        readonly OnboardingViewModel owner;

        internal ExtraModelRow(OnboardingViewModel owner, string? id)
        {
            this.owner = owner;
            this.id = id;
        }

        [ObservableProperty] private string? id;

        public ObservableCollection<string> Models => owner.Models;

        partial void OnIdChanged(string? value) => owner.OnExtraModelEdited();

        [RelayCommand]
        void Remove() => owner.RemoveExtraModel(this);
    }

    /// <summary>A provider already queued on Step 2 when the user adds more than one.</summary>
    public sealed class AddedProviderItem
    {
        internal AddedProviderItem(ProviderConfig config) => Config = config;

        public ProviderConfig Config { get; }

        public string DisplayLabel
        {
            get
            {
                var name = Config.Name.Trim();
                var model = Config.Model.Trim();
                return name.Length > 0 && model.Length > 0 ? $"{name} · {model}"
                    : name.Length > 0 ? name
                    : Config.BaseUrl.Trim();
            }
        }
    }

    /// <summary>One selectable provider preset card on Step 2.</summary>
    public sealed partial class ProviderPreset : Observable
    {
        readonly string? labelKey;
        readonly string fixedLabel;

        internal ProviderPreset(
            string id,
            string defaultName,
            string baseUrl,
            string suggestedModel,
            MaterialIconKind icon,
            bool isLocal = false,
            string? labelKey = null,
            string? apiKeyUrl = null)
        {
            Id = id;
            DefaultName = defaultName;
            BaseUrl = baseUrl;
            SuggestedModel = suggestedModel;
            Icon = icon;
            IsLocal = isLocal;
            ApiKeyUrl = apiKeyUrl;
            this.labelKey = labelKey;
            fixedLabel = defaultName;
        }

        public string Id { get; }
        public string DefaultName { get; }
        public string BaseUrl { get; }
        public string SuggestedModel { get; }
        public MaterialIconKind Icon { get; }
        public bool IsLocal { get; }
        public string? ApiKeyUrl { get; }
        public string Label => labelKey is not null ? Loc.T(labelKey) : fixedLabel;

        [ObservableProperty] private bool isSelected;
        [ObservableProperty] private bool isDetected;

        internal void RefreshLocalized()
        {
            if (labelKey is not null) OnPropertyChanged(nameof(Label));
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
    public string KeyPlaceholder => SelectedPreset.IsLocal || SecretGuard.IsLocalEndpoint(BaseUrl)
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

    public string GlobalHotkeyTitle => Loc.T("Onboarding_Prefs_HotkeyTitle",
        string.IsNullOrWhiteSpace(settingsService.Settings.GlobalHotkey)
            ? AppSettings.DefaultGlobalHotkey
            : settingsService.Settings.GlobalHotkey);

    public IReadOnlyList<string> HotkeyKeycaps { get; }

    public bool HasSampleOutput => !string.IsNullOrEmpty(SampleOutput);
    public bool HasSampleError => !string.IsNullOrEmpty(SampleError);
    public bool ShowSampleTranslating => SampleRunning && !HasSampleOutput;
    public bool ShowSamplePlaceholder => !HasSampleOutput && !HasSampleError && !SampleRunning;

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
            var name = first.Name.Trim();
            var m = first.Model.Trim();
            var label = name.Length > 0 && m.Length > 0 ? $"{name} · {m}"
                : name.Length > 0 ? name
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
        ILanguageApplier? languageApplier = null)
    {
        this.settingsService = settingsService;
        ownsHttp = http is null;
        this.http = http ?? new HttpClient();
        this.themeApplier = themeApplier;
        this.languageApplier = languageApplier;

        var settings = settingsService.Settings;

        selectedUiLanguage = ResolveUiLanguageChoice(settings.UiLanguage);
        selectedTheme = SettingsViewModel.ThemeChoices.FirstOrDefault(t => t.Value == settings.Theme)
            ?? SettingsViewModel.ThemeChoices[0];

        Presets =
        [
            new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-6.2-sol", MaterialIconKind.CreationOutline,
                apiKeyUrl: "https://platform.openai.com/api-keys"),
            new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "google/gemini-3.8-flash", MaterialIconKind.Routes,
                apiKeyUrl: "https://openrouter.ai/keys"),
            new("gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.8-flash", MaterialIconKind.AutoAwesome,
                apiKeyUrl: "https://aistudio.google.com/apikey"),
            new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-flash", MaterialIconKind.CompassOutline,
                apiKeyUrl: "https://platform.deepseek.com/api_keys"),
            new("ollama", "Ollama", "http://localhost:11434/v1", "gemma4:12b", MaterialIconKind.Laptop,
                isLocal: true, labelKey: "Onboarding_Provider_PresetOllama"),
            new("lmstudio", "LM Studio", "http://localhost:1234/v1", "", MaterialIconKind.Laptop,
                isLocal: true, labelKey: "Onboarding_Provider_PresetLmStudio"),
            new("custom", "", "", "", MaterialIconKind.TuneVariant,
                isLocal: false, labelKey: "Onboarding_Provider_PresetCustom"),
        ];

        selectedPreset = Presets[0];
        ApplyPreset(selectedPreset, markDirty: false);
        AddedProviders.CollectionChanged += (_, _) =>
            Notify(nameof(HasAddedProviders), nameof(CanSkipStep), nameof(HasConfiguredProvider), nameof(ReadySummaryText));
        ExtraModels.CollectionChanged += (_, _) =>
        {
            if (!applyingPreset) draftDirty = true;
            OnPropertyChanged(nameof(ExtraModelsHeader));
        };

        TargetLangChoices = LanguageCatalog.Build([], includeAuto: false, settings.FavoriteLanguages);
        selectedTargetLang = TargetLangChoices.FirstOrDefault(l =>
                string.Equals(l.Iso, settings.TargetLang, StringComparison.OrdinalIgnoreCase))
            ?? TargetLangChoices.FirstOrDefault(l => string.Equals(l.Iso, "en", StringComparison.OrdinalIgnoreCase))
            ?? TargetLangChoices[0];

        if (string.Equals(settings.TargetLang, "en", StringComparison.OrdinalIgnoreCase))
            SyncTargetLangToUiLanguage(settings.UiLanguage);

        globalHotkeyEnabled = settings.GlobalHotkeyEnabled;
        doubleCopyEnabled = settings.DoubleCopyEnabled;
        selectedQuickTranslateAction = SettingsViewModel.QuickTranslateActionChoices.FirstOrDefault(a => a.Value == settings.QuickTranslateAction)
            ?? SettingsViewModel.QuickTranslateActionChoices[0];

        var hotkeyText = string.IsNullOrWhiteSpace(settings.GlobalHotkey)
            ? AppSettings.DefaultGlobalHotkey
            : settings.GlobalHotkey;
        HotkeyKeycaps = hotkeyText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
    }

    static SettingsViewModel.UiLanguageChoice ResolveUiLanguageChoice(string? code)
    {
        var normalized = string.IsNullOrWhiteSpace(code) ? Loc.SystemCode : code.Trim();
        return SettingsViewModel.UiLanguageChoices.FirstOrDefault(c =>
                   string.Equals(c.Code, normalized, StringComparison.OrdinalIgnoreCase))
               ?? SettingsViewModel.UiLanguageChoices[0];
    }

    void RefreshLocalized()
    {
        foreach (var preset in Presets) preset.RefreshLocalized();
        Notify(
            nameof(StepIndicatorText),
            nameof(PrimaryButtonText),
            nameof(KeyPlaceholder),
            nameof(HttpWarn),
            nameof(HasHttpWarn),
            nameof(GlobalHotkeyTitle),
            nameof(ReadySummaryText),
            nameof(ExtraModelsHeader));
    }

    partial void OnStepChanged(int value)
    {
        CancelProbe();
        CancelSample();
        ValidationError = "";
        Notify(
            nameof(IsWelcomeStep),
            nameof(IsProviderStep),
            nameof(IsPreferencesStep),
            nameof(CanGoBack),
            nameof(CanSkipStep),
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
        SampleOutput = "";
        SampleError = "";
        SampleErrorDetail = "";
        OnPropertyChanged(nameof(SampleSourceText));
    }

    partial void OnSampleOutputChanged(string value) =>
        Notify(nameof(HasSampleOutput), nameof(ShowSampleTranslating), nameof(ShowSamplePlaceholder));

    partial void OnSampleErrorChanged(string value) =>
        Notify(nameof(HasSampleError), nameof(ShowSamplePlaceholder));

    partial void OnSampleRunningChanged(bool value) =>
        Notify(nameof(ShowSampleTranslating), nameof(ShowSamplePlaceholder));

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
            QueueAutoProbe();
        }
        ValidationError = "";
        Notify(nameof(KeyPlaceholder), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText));
    }

    partial void OnProviderNameChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
        }
        ValidationError = "";
        OnPropertyChanged(nameof(ReadySummaryText));
    }

    partial void OnApiKeyChanged(string value)
    {
        if (!applyingPreset)
        {
            draftDirty = true;
            draftSkipped = false;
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
        if (preset is null) return;
        SelectedPreset = preset;
        ApplyPreset(preset, markDirty: true);
    }

    void ApplyPreset(ProviderPreset preset, bool markDirty)
    {
        CancelProbe();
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
            draftDirty = markDirty;
            draftSkipped = false;
        }
        finally
        {
            applyingPreset = false;
        }
        Notify(nameof(KeyPlaceholder), nameof(HasApiKeyUrl), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText));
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
            settingsService.SetCachedCatalogs(preset.BaseUrl, "", new SettingsService.CachedCatalogs(
                catalog, Array.Empty<ModelListing>(), Array.Empty<ModelListing>(), DateTimeOffset.UtcNow));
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Ignore shell launch errors
        }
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
            var route = previewSettings.Route(QualityTier.Standard);
            var reqUrl = ProviderErrors.SafeUrl(() => ProviderUrls.Endpoint(route.BaseUrl));
            SampleError = ProviderErrors.StatusMessage(ex, Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':'), reqUrl);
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
        if (!SettingsValidator.IsHttp(url)) return;
        var isLocal = SelectedPreset.IsLocal || SecretGuard.IsLocalEndpoint(url);
        if (!isLocal && string.IsNullOrWhiteSpace(ApiKey)) return;
        _ = RunProbeAsync(AutoProbeDelay);
    }

    [RelayCommand]
    void AddAnotherProvider()
    {
        ValidationError = "";
        var error = ValidateProviderStep();
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        AddedProviders.Add(new AddedProviderItem(BuildDraftConfig()));

        // Pick the next preset not yet in AddedProviders so adding a second provider feels effortless
        var nextPreset = Presets.FirstOrDefault(p =>
                p.Id != "custom" &&
                !AddedProviders.Any(a => ProviderConfig.SameName(a.Config.Name, p.DefaultName)))
            ?? Presets[^1];

        applyingPreset = true;
        try
        {
            ApiKey = "";
            SelectedPreset = nextPreset;
        }
        finally
        {
            applyingPreset = false;
        }
        ApplyPreset(nextPreset, markDirty: false);
    }

    [RelayCommand]
    void RemoveAddedProvider(AddedProviderItem? item)
    {
        if (item is null) return;
        AddedProviders.Remove(item);
        ValidationError = "";
    }

    [RelayCommand]
    void EditAddedProvider(AddedProviderItem? item)
    {
        if (item is null) return;
        var index = AddedProviders.IndexOf(item);
        if (index < 0) return;

        // Preserve a valid current draft before loading the clicked chip into the form
        ProviderConfig? stashed = null;
        if (draftDirty && ValidateProviderStep() is null)
            stashed = BuildDraftConfig();

        AddedProviders.RemoveAt(index);
        if (stashed is not null)
            AddedProviders.Add(new AddedProviderItem(stashed));

        var match = Presets.FirstOrDefault(p =>
                p.BaseUrl.Length > 0 &&
                string.Equals(p.BaseUrl, item.Config.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? Presets[^1];

        CancelProbe();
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
                ExtraModels.Add(new ExtraModelRow(this, extra));
            ExtraModelsExpanded = ExtraModels.Count > 0;
            draftDirty = true;
            draftSkipped = false;
        }
        finally
        {
            applyingPreset = false;
        }
        Notify(nameof(KeyPlaceholder), nameof(HasApiKeyUrl), nameof(HttpWarn), nameof(HasHttpWarn), nameof(HasConfiguredProvider), nameof(ReadySummaryText));
    }

    [RelayCommand]
    void AddExtraModel()
    {
        ExtraModelsExpanded = true;
        ExtraModels.Add(new ExtraModelRow(this, ""));
    }

    internal void RemoveExtraModel(ExtraModelRow row) => ExtraModels.Remove(row);

    internal void OnExtraModelEdited()
    {
        if (!applyingPreset) draftDirty = true;
        ValidationError = "";
    }

    [RelayCommand]
    void ToggleKey() => ShowKey = !ShowKey;

    [RelayCommand]
    Task TestConnectionAsync() => RunProbeAsync(TimeSpan.Zero);

    async Task RunProbeAsync(TimeSpan delay)
    {
        ValidationError = "";
        var url = BaseUrl.Trim();
        if (url.Length == 0)
        {
            if (delay == TimeSpan.Zero)
                ValidationError = Loc.T("Validation_ProviderMissingBaseUrl");
            return;
        }
        if (!SettingsValidator.IsHttp(url))
        {
            if (delay == TimeSpan.Zero)
            {
                var label = string.IsNullOrWhiteSpace(ProviderName) ? url : ProviderName.Trim();
                ValidationError = Loc.T("Validation_ProviderInvalidBaseUrl", label);
            }
            return;
        }

        CancelProbe();
        var cts = new CancellationTokenSource();
        probeCts = cts;
        var key = ApiKey.Trim();
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cts.Token);
            if (disposed || cts.IsCancellationRequested) return;

            TestingConnection = true;
            ConnectionSucceeded = false;
            ConnectionStatusDetail = "";
            ConnectionStatus = Loc.T("Onboarding_Provider_Testing");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeoutCts.CancelAfter(RequestTimeout);
            var catalog = await CatalogApi.ListModelCatalogAsync(http, url, key, timeoutCts.Token);
            if (disposed || cts.IsCancellationRequested) return;

            settingsService.SetCachedCatalogs(url, key, new SettingsService.CachedCatalogs(
                catalog, Array.Empty<ModelListing>(), Array.Empty<ModelListing>(), DateTimeOffset.UtcNow));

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
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || disposed)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            ConnectionSucceeded = false;
            ConnectionStatus = Loc.T("Onboarding_Provider_Timeout");
        }
        catch (Exception ex)
        {
            ConnectionSucceeded = false;
            var requestUrl = ProviderErrors.SafeUrl(() => ProviderUrls.ModelsUrl(url));
            ConnectionStatus = ProviderErrors.StatusMessage(ex, Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':'), requestUrl);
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
        string? picked = null;
        var suggested = SelectedPreset.SuggestedModel;
        if (!string.IsNullOrWhiteSpace(suggested))
            picked = catalog.FirstOrDefault(m => string.Equals(m.Id, suggested, StringComparison.OrdinalIgnoreCase))?.Id;
        picked ??= current.Length == 0 ? catalog[0].Id : null;
        if (picked is null) return;

        applyingPreset = true;
        try { Model = picked; }
        finally { applyingPreset = false; }
    }

    [RelayCommand]
    void Back()
    {
        if (Step > 0) Step--;
    }

    [RelayCommand]
    void Next()
    {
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

    string? ValidateProviderStep()
    {
        var url = BaseUrl.Trim();
        var name = ProviderName.Trim();
        var key = ApiKey.Trim();
        var mod = Model.Trim();

        if (url.Length == 0)
        {
            return key.Length > 0 || mod.Length > 0
                ? Loc.T("Validation_ProviderMissingBaseUrl")
                : Loc.T("Onboarding_Provider_KeyRequired");
        }
        if (name.Length == 0)
            return Loc.T("Validation_ProviderMissingName");
        if (!SettingsValidator.IsHttp(url))
            return Loc.T("Validation_ProviderInvalidBaseUrl", name);
        if (AddedProviders.Any(p => ProviderConfig.SameName(p.Config.Name, name)))
            return Loc.T("Validation_ProviderDuplicateName", name);
        if (key.Length == 0 && !SelectedPreset.IsLocal && !SecretGuard.IsLocalEndpoint(url))
            return Loc.T("Onboarding_Provider_KeyRequired");
        return null;
    }

    ProviderConfig BuildDraftConfig() => new()
    {
        Name = ProviderName.Trim() is { Length: > 0 } name ? name : "Provider 1",
        BaseUrl = BaseUrl.Trim(),
        ApiKey = ApiKey.Trim(),
        Model = Model.Trim(),
        ExtraModels = ProviderRow.ParseIds(ExtraModels.Select(r => r.Id)),
    };

    List<ProviderConfig> CollectConfiguredProviders()
    {
        var list = AddedProviders.Select(p => p.Config).ToList();
        var includeDraft = !draftSkipped && (list.Count == 0 || draftDirty) && ValidateProviderStep() is null;
        if (includeDraft)
            list.Add(BuildDraftConfig());
        return list;
    }

    void Finish()
    {
        CancelProbe();
        var settings = settingsService.Settings;
        ApplyAppearanceTo(settings);

        var configured = CollectConfiguredProviders();
        if (configured.Count > 0)
        {
            settings.Providers.Clear();
            settings.Providers.AddRange(configured);
        }

        if (SelectedTargetLang is { Iso.Length: > 0 } target)
            settings.TargetLang = target.Iso;

        settings.GlobalHotkeyEnabled = GlobalHotkeyEnabled;
        settings.DoubleCopyEnabled = DoubleCopyEnabled;
        if (SelectedQuickTranslateAction is not null)
            settings.QuickTranslateAction = SelectedQuickTranslateAction.Value;
        settings.OnboardingCompleted = true;

        settingsService.Save();
        Completed = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void Skip()
    {
        if (Step != 1) return;
        CancelProbe();
        ValidationError = "";
        draftSkipped = true;
        draftDirty = false;
        Step = 2;
    }

    /// <summary>Called when the user closes the window via the OS titlebar or Escape.</summary>
    internal void MarkDismissed()
    {
        if (Completed || settingsService.Settings.OnboardingCompleted) return;
        var settings = settingsService.Settings;
        ApplyAppearanceTo(settings);
        settings.OnboardingCompleted = true;
        settingsService.Save();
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
        CancelProbe();
        CancelLocalDetect();
        CancelSample();
        if (ownsHttp) http.Dispose();
    }
}
