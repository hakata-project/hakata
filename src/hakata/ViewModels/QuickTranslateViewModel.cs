using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Material.Icons;

namespace Hakata.ViewModels;

/// <summary>
/// Compact popup translator triggered by a global hotkey or double-copy.
/// Keeps its own default target language, fallback pair, preset ("заготовка"), and quality tier
/// independent from MainWindow, while streaming via <see cref="TranslationCoordinator"/>.
/// </summary>
public sealed partial class QuickTranslateViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    readonly TranslationCoordinator coordinator;
    readonly History? history;
    int run;
    bool disposed;
    bool suppressAutoRetranslate;
    bool skipMismatchOnce;
    string detectedIso = "";
    string lastSourceIso = "auto";
    string lastTargetIso = "en";
    HistoryEntry? lastEntry;
    string? targetAppName;
    string? allowedSecretText;
    string? safeMaskedSource;
    SecretDetection? currentSecretDetection;
    string? lastScannedSource;
    SecretProtectionLevel lastScannedLevel;
    bool lastScannedProtected;
    SecretDetection? lastScannedDetection;

    sealed class SameLanguageException(string iso) : Exception
    {
        public string Iso { get; } = iso;
    }

    AppSettings settings => settingsService.Settings;

    public List<LangItem> SourceLanguages { get; private set; }
    public List<LangItem> TargetLanguages { get; private set; }
    public IReadOnlyList<QuickPresetChoice> PresetChoices { get; }

    [ObservableProperty] private LangItem? sourceSelected;
    [ObservableProperty] private LangItem? targetSelected;
    [ObservableProperty] private QuickPresetChoice selectedPreset;
    [ObservableProperty] private QualityTier tier;
    [ObservableProperty] private string sourceText = "";
    [ObservableProperty] private string outputText = "";
    [ObservableProperty] private string detected = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private bool isError;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isInserting;
    [ObservableProperty] private bool hasSecretWarning;
    [ObservableProperty] private string secretWarningText = "";
    [ObservableProperty] private bool isSecretBlocked;
    [ObservableProperty] private bool canMaskSecret;
    [ObservableProperty] private IntPtr targetWindow;

    public string DetectedBadgeText => string.IsNullOrEmpty(Detected) ? "" : Loc.T("Quick_DetectedBadge", Detected);
    public bool HasOutput => !string.IsNullOrWhiteSpace(OutputText);
    public bool CanOpenInMain => !string.IsNullOrWhiteSpace(SourceText) || HasOutput;
    public bool CanInsert => HasOutput && TargetWindow != IntPtr.Zero;
    public string PasteTip => !string.IsNullOrWhiteSpace(targetAppName)
        ? Loc.T("VM_Quick_PasteIntoApp", targetAppName)
        : Loc.T("VM_Quick_PasteIntoActive");
    public bool CanSwap
    {
        get
        {
            var from = EffectiveSwapSource();
            return from.Length > 0 && from != "auto" && FindByIso(TargetLanguages, from) is not null;
        }
    }
    public string LanguageSummary => Loc.T("VM_Quick_LanguageSummary",
        SourceSelected?.DisplayName ?? Loc.T("Language_Detect"),
        TargetSelected?.DisplayName ?? Languages.NameOf("en"));
    public bool IsBasicTier => Tier == QualityTier.Basic;
    public bool IsStandardTier => Tier == QualityTier.Standard;
    public bool IsBestTier => Tier == QualityTier.Best;
    public bool IsTargetPinned =>
        TargetSelected is not null &&
        string.Equals(settings.QuickTranslateTargetLang, TargetSelected.Iso, StringComparison.OrdinalIgnoreCase);
    public MaterialIconKind PinTargetIcon => IsTargetPinned ? MaterialIconKind.Pin : MaterialIconKind.PinOutline;
    public string PinTargetTip => IsTargetPinned
        ? Loc.T("VM_Quick_PinTargetPinned", TargetSelected?.DisplayName)
        : Loc.T("VM_Quick_PinTargetUnpinned", TargetSelected?.DisplayName ?? Loc.T("VM_Quick_LanguageFallback"));
    public bool CanFavoriteTarget => TargetSelected is { } t && Languages.IsKnown(t.Iso);
    public bool IsTargetFavorite =>
        TargetSelected is { } t &&
        settings.FavoriteLanguages.Any(f => string.Equals(f, t.Iso, StringComparison.OrdinalIgnoreCase));
    public MaterialIconKind TargetFavoriteIcon => IsTargetFavorite ? MaterialIconKind.Star : MaterialIconKind.StarOutline;
    public string TargetFavoriteTip => IsTargetFavorite
        ? Loc.T("VM_Quick_RemoveFavoriteTarget", TargetSelected?.DisplayName)
        : Loc.T("VM_Quick_AddFavoriteTarget", TargetSelected?.DisplayName ?? Loc.T("VM_Quick_LanguageFallback"));
    public string ModelLabel => settings.HasProvider
        ? (settings.Route(Tier).Model is { Length: > 0 } m ? m : Loc.T("VM_Quick_NoModel"))
        : Loc.T("VM_Quick_NoProvider");

    public event EventHandler? CloseRequested;
    public event EventHandler? ActivateRequested;
    public event EventHandler? TriggerLoaded;
    public event EventHandler? SourceFocusRequested;
    public event Action<string>? CopyRequested;
    public event Action<IntPtr, string>? InsertRequested;
    public Func<IntPtr, string, Task<bool>>? InsertAsync { get; set; }
    public event Action<string, string, string, HistoryEntry?>? OpenInMainRequested;

    public QuickTranslateViewModel(SettingsService settingsService, TranslationCoordinator coordinator, History? history = null)
    {
        this.settingsService = settingsService;
        this.coordinator = coordinator;
        this.history = history;
        SourceLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: false, settings.FavoriteLanguages);
        PresetChoices = QuickTranslatePresets.BuildChoices(settings);
        settingsService.FavoriteLanguagesChanged += OnFavoriteLanguagesChanged;
        settingsService.Saved += OnSettingsSaved;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        sourceSelected = FindByIso(SourceLanguages, "auto") ?? SourceLanguages[0];
        targetSelected = FindByIso(TargetLanguages, QuickTranslatePresets.ResolveDefaultTargetIso(settings)) ?? TargetLanguages[0];
        lastSourceIso = sourceSelected.Iso;
        lastTargetIso = targetSelected.Iso;
        selectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, settings.QuickTranslatePresetId);
        tier = settings.QuickTranslateTier;
        status = Loc.T("VM_Quick_EnterTextPrompt");
    }

    void OnLanguageChanged()
    {
        if (disposed) return;
        SetDetectedIso(detectedIso);
        if (HasSecretWarning)
            RefreshSecretDetection();
        Notify(nameof(DetectedBadgeText), nameof(PasteTip), nameof(LanguageSummary),
            nameof(PinTargetTip), nameof(TargetFavoriteTip), nameof(ModelLabel));
    }

    partial void OnDetectedChanged(string value) => OnPropertyChanged(nameof(DetectedBadgeText));

    static LangItem? FindByIso(List<LangItem> items, string iso) =>
        items.FirstOrDefault(l => string.Equals(l.Iso, iso, StringComparison.OrdinalIgnoreCase));

    partial void OnOutputTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(CanOpenInMain));
        OnPropertyChanged(nameof(CanInsert));
    }

    partial void OnTargetWindowChanged(IntPtr value)
    {
        targetAppName = OperatingSystem.IsWindows() ? Win32Input.TryGetWindowAppName(value) : null;
        OnPropertyChanged(nameof(CanInsert));
        OnPropertyChanged(nameof(PasteTip));
    }

    partial void OnSourceTextChanged(string value)
    {
        lastEntry = null;
        SetDetectedIso("");
        OnPropertyChanged(nameof(CanOpenInMain));

        var trimmed = (value ?? "").Trim();
        if (safeMaskedSource is not null && !string.Equals(trimmed, safeMaskedSource, StringComparison.Ordinal))
            safeMaskedSource = null;

        var wasBlocked = IsSecretBlocked;
        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            if (IsBusy)
            {
                run++;
                coordinator.Cancel();
                IsBusy = false;
            }
            if (!suppressAutoRetranslate)
            {
                OutputText = "";
                Status = SecretPausedStatus;
                IsError = false;
            }
        }
        else if (wasBlocked && !suppressAutoRetranslate && string.Equals(Status, SecretPausedStatus, StringComparison.Ordinal))
        {
            Status = "";
            IsError = false;
        }
    }

    static string SecretPausedStatus => Loc.T("VM_Translate_SecretPaused");

    void RefreshSecretDetection(bool ignoreSafeMask = false)
    {
        var source = SourceText ?? "";
        var trimmed = source.Trim();
        if (!ignoreSafeMask && !string.IsNullOrEmpty(safeMaskedSource) &&
            string.Equals(trimmed, safeMaskedSource, StringComparison.Ordinal))
        {
            allowedSecretText = null;
            currentSecretDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
            return;
        }
        var routeUrl = settings.Route(Tier).BaseUrl;
        var sourceIso = SourceSelected?.Iso ?? "auto";
        var mayUseBasic = Tier != QualityTier.Basic &&
            (sourceIso == "auto" ||
             (!skipMismatchOnce && LocalLanguageDetector.CheckScriptAndDetect(trimmed, sourceIso, out _)));
        var protect = mayUseBasic
            ? settings.ShouldProtectSecrets(isQuickTranslate: true, routeUrl, settings.Route(QualityTier.Basic).BaseUrl)
            : settings.ShouldProtectSecrets(isQuickTranslate: true, routeUrl);
        if (!protect || trimmed.Length == 0)
        {
            allowedSecretText = null;
            currentSecretDetection = null;
            lastScannedSource = source;
            lastScannedProtected = protect;
            lastScannedLevel = settings.SecretProtectionLevel;
            lastScannedDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
            return;
        }

        var options = settings.BuildSecretGuardOptions();
        SecretDetection? detection;
        if (lastScannedProtected &&
            lastScannedLevel == options.Level &&
            string.Equals(lastScannedSource, source, StringComparison.Ordinal))
        {
            detection = lastScannedDetection;
        }
        else
        {
            detection = SecretGuard.Detect(source, options);
            lastScannedSource = source;
            lastScannedProtected = true;
            lastScannedLevel = options.Level;
            lastScannedDetection = detection;
        }

        if (detection is null)
        {
            allowedSecretText = null;
            currentSecretDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
            return;
        }

        var allowed = string.Equals(allowedSecretText, trimmed, StringComparison.Ordinal);
        if (!allowed)
            allowedSecretText = null;

        var hasSurroundingText = SecretGuard.HasTranslatableTextOutsideSpans(source, detection);
        currentSecretDetection = detection;
        HasSecretWarning = true;
        IsSecretBlocked = !allowed;
        CanMaskSecret = !allowed && detection.CanMask && hasSurroundingText;

        if (detection.IsIncomplete && detection.Spans is not { Count: > 0 })
        {
            SecretWarningText = allowed
                ? Loc.T("VM_Translate_SecretIncompleteAllowed")
                : Loc.T("VM_Translate_SecretIncompleteBlocked");
            return;
        }

        var label = detection.FormatSummary();
        SecretWarningText = allowed
            ? Loc.T("VM_Translate_SecretDetectedAllowed", label)
            : hasSurroundingText
                ? Loc.T("VM_Translate_SecretDetectedBlocked", label)
                : Loc.T("VM_Translate_SecretDetectedOnly", label);
    }

    void RunTranslate()
    {
        if (!string.IsNullOrEmpty(safeMaskedSource) &&
            string.Equals(SourceText?.Trim(), safeMaskedSource, StringComparison.Ordinal))
        {
            _ = RunActionGuardedAsync(MaskAndRestoreTranslateAsync);
            return;
        }
        _ = RunActionGuardedAsync(TranslateAsync);
    }

    static async Task RunActionGuardedAsync(Func<Task<bool>> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
    }

    partial void OnSourceSelectedChanged(LangItem? value)
    {
        lastEntry = null;
        if (!suppressAutoRetranslate && value is { Iso: not "auto" } &&
            TargetSelected is { } tgt &&
            string.Equals(value.Iso, tgt.Iso, StringComparison.OrdinalIgnoreCase) &&
            lastSourceIso != "auto" &&
            !string.Equals(lastSourceIso, value.Iso, StringComparison.OrdinalIgnoreCase) &&
            FindByIso(TargetLanguages, lastSourceIso) is not null)
        {
            SetTargetSelection(lastSourceIso);
        }
        if (value is not null)
            lastSourceIso = value.Iso;
        OnPropertyChanged(nameof(CanSwap));
        OnPropertyChanged(nameof(LanguageSummary));
        if (!suppressAutoRetranslate && !disposed && !string.IsNullOrWhiteSpace(SourceText) && !IsSecretBlocked)
            RunTranslate();
    }

    partial void OnTargetSelectedChanged(LangItem? value)
    {
        lastEntry = null;
        if (!suppressAutoRetranslate && value is not null &&
            SourceSelected is { Iso: not "auto" } src &&
            string.Equals(value.Iso, src.Iso, StringComparison.OrdinalIgnoreCase) &&
            lastTargetIso != "auto" &&
            !string.Equals(lastTargetIso, value.Iso, StringComparison.OrdinalIgnoreCase) &&
            FindByIso(SourceLanguages, lastTargetIso) is { } nextSrc)
        {
            suppressAutoRetranslate = true;
            try
            {
                SourceSelected = nextSrc;
                lastSourceIso = nextSrc.Iso;
            }
            finally
            {
                suppressAutoRetranslate = false;
            }
        }
        if (value is not null)
            lastTargetIso = value.Iso;
        OnPropertyChanged(nameof(LanguageSummary));
        OnPropertyChanged(nameof(IsTargetPinned));
        OnPropertyChanged(nameof(PinTargetIcon));
        OnPropertyChanged(nameof(PinTargetTip));
        NotifyTargetFavoriteState();
        if (!suppressAutoRetranslate && !disposed && !string.IsNullOrWhiteSpace(SourceText) && !IsSecretBlocked)
            RunTranslate();
    }

    partial void OnSelectedPresetChanged(QuickPresetChoice value)
    {
        lastEntry = null;
        if (!suppressAutoRetranslate && !disposed && !string.IsNullOrWhiteSpace(SourceText) && !IsSecretBlocked)
            RunTranslate();
    }

    partial void OnTierChanged(QualityTier value)
    {
        lastEntry = null;
        OnPropertyChanged(nameof(IsBasicTier));
        OnPropertyChanged(nameof(IsStandardTier));
        OnPropertyChanged(nameof(IsBestTier));
        OnPropertyChanged(nameof(ModelLabel));
        if (!suppressAutoRetranslate && !disposed && !string.IsNullOrWhiteSpace(SourceText) && !IsSecretBlocked)
            RunTranslate();
    }

    public void LoadTrigger(string text, IntPtr targetWindow)
    {
        if (disposed) return;
        TargetWindow = targetWindow;
        lastEntry = null;
        safeMaskedSource = null;
        allowedSecretText = null;
        suppressAutoRetranslate = true;
        try
        {
            SourceLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: true, settings.FavoriteLanguages);
            TargetLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: false, settings.FavoriteLanguages);
            OnPropertyChanged(nameof(SourceLanguages));
            OnPropertyChanged(nameof(TargetLanguages));
            SourceSelected = FindByIso(SourceLanguages, "auto") ?? SourceLanguages[0];
            TargetSelected = FindByIso(TargetLanguages, QuickTranslatePresets.ResolveDefaultTargetIso(settings)) ?? TargetLanguages[0];
            lastSourceIso = SourceSelected.Iso;
            lastTargetIso = TargetSelected.Iso;
            SelectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, settings.QuickTranslatePresetId);
            Tier = settings.QuickTranslateTier;
            SourceText = text ?? "";
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        NotifyTargetFavoriteState();
        OutputText = "";
        SetDetectedIso("");
        Status = "";
        IsError = false;
        OnPropertyChanged(nameof(ModelLabel));
        TriggerLoaded?.Invoke(this, EventArgs.Empty);

        if (IsSecretBlocked)
            Status = SecretPausedStatus;
        else if (!string.IsNullOrWhiteSpace(SourceText))
            RunTranslate();
        else
            Status = Loc.T("VM_Quick_EnterTextPrompt");
    }

    [RelayCommand]
    void SelectPreset(QuickPresetChoice? choice)
    {
        if (choice is not null)
            SelectedPreset = choice;
    }

    [RelayCommand] void SelectBasicTier() => SelectTier(QualityTier.Basic);
    [RelayCommand] void SelectStandardTier() => SelectTier(QualityTier.Standard);
    [RelayCommand] void SelectBestTier() => SelectTier(QualityTier.Best);

    void SelectTier(QualityTier value)
    {
        Tier = value;
        // A toggle button writes IsChecked locally when clicked, so republish even if the tier did not change.
        OnPropertyChanged(nameof(IsBasicTier));
        OnPropertyChanged(nameof(IsStandardTier));
        OnPropertyChanged(nameof(IsBestTier));
    }

    [RelayCommand]
    void TogglePinTarget()
    {
        if (disposed || TargetSelected is null) return;
        var next = IsTargetPinned ? "" : TargetSelected.Iso;
        var failed = false;
        settingsService.TryMutate(s => s.QuickTranslateTargetLang = next, Loc.T("VM_Quick_SaveTargetFailed"), msg =>
        {
            if (!string.IsNullOrEmpty(msg))
            {
                failed = true;
                Status = msg;
                IsError = true;
            }
        });
        OnPropertyChanged(nameof(IsTargetPinned));
        OnPropertyChanged(nameof(PinTargetIcon));
        OnPropertyChanged(nameof(PinTargetTip));
        if (failed) return;

        Status = IsTargetPinned
            ? Loc.T("VM_Quick_TargetPinned", TargetSelected.DisplayName)
            : Loc.T("VM_Quick_TargetUnpinned");
        IsError = false;
    }

    [RelayCommand(CanExecute = nameof(CanFavoriteTarget))]
    void ToggleTargetFavorite() => ToggleFavoriteIso(TargetSelected?.Iso);

    [RelayCommand]
    void ToggleFavoriteIso(string? iso)
    {
        if (disposed || Languages.CanonicalIso(iso) is not { } canonical) return;
        var added = settingsService.ToggleFavoriteLanguage(canonical, msg =>
        {
            if (!string.IsNullOrEmpty(msg))
            {
                Status = msg;
                IsError = true;
            }
        }, out var saveFailed);
        if (added is null || saveFailed) return;

        Status = added.Value
            ? Loc.T("VM_Translate_AddedFavoriteLanguage", LanguageNames.Label(canonical))
            : Loc.T("VM_Translate_RemovedFavoriteLanguage", LanguageNames.Label(canonical));
        IsError = false;
    }

    void OnSettingsSaved()
    {
        if (disposed) return;
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!disposed) RefreshSecretDetection();
            });
            return;
        }
        RefreshSecretDetection();
    }

    void OnFavoriteLanguagesChanged()
    {
        if (disposed) return;
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!disposed) RefreshLanguageCatalogs();
            });
            return;
        }
        RefreshLanguageCatalogs();
    }

    void RefreshLanguageCatalogs()
    {
        var prevSourceIso = SourceSelected?.Iso ?? "auto";
        var prevTargetIso = TargetSelected?.Iso ?? QuickTranslatePresets.ResolveDefaultTargetIso(settings);

        SourceLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(history?.Entries ?? [], includeAuto: false, settings.FavoriteLanguages);
        OnPropertyChanged(nameof(SourceLanguages));
        OnPropertyChanged(nameof(TargetLanguages));

        suppressAutoRetranslate = true;
        try
        {
            SourceSelected = FindByIso(SourceLanguages, prevSourceIso) ?? SourceLanguages[0];
            TargetSelected = FindByIso(TargetLanguages, prevTargetIso) ?? TargetLanguages[0];
            lastSourceIso = SourceSelected.Iso;
            lastTargetIso = TargetSelected.Iso;
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        NotifyTargetFavoriteState();
        OnPropertyChanged(nameof(CanSwap));
        LockDetectedCommand.NotifyCanExecuteChanged();
    }

    void NotifyTargetFavoriteState()
    {
        OnPropertyChanged(nameof(CanFavoriteTarget));
        OnPropertyChanged(nameof(IsTargetFavorite));
        OnPropertyChanged(nameof(TargetFavoriteIcon));
        OnPropertyChanged(nameof(TargetFavoriteTip));
        ToggleTargetFavoriteCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public async Task<bool> TranslateAsync()
    {
        if (disposed) return false;
        var text = SourceText?.Trim() ?? "";
        if (text.Length == 0)
        {
            if (IsBusy)
            {
                run++;
                coordinator.Cancel();
                IsBusy = false;
            }
            Status = Loc.T("VM_Quick_NothingToTranslate");
            IsError = false;
            return false;
        }
        if (!string.IsNullOrEmpty(safeMaskedSource) && string.Equals(text, safeMaskedSource, StringComparison.Ordinal))
            return await MaskAndRestoreTranslateAsync();

        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            if (IsBusy)
            {
                run++;
                coordinator.Cancel();
                IsBusy = false;
            }
            OutputText = "";
            SetDetectedIso("");
            Status = SecretPausedStatus;
            IsError = false;
            return false;
        }

        var saveToHistory = !HasSecretWarning;
        return await TranslateCoreAsync(
            textToSend: text,
            detectionText: text,
            saveToHistory: saveToHistory,
            transformOutput: null,
            runningStatus: Loc.T("VM_Translate_Translating"),
            formatSuccessStatus: outcome => outcome.Truncated
                ? Loc.T("VM_Quick_DoneTruncated", outcome.Elapsed.TotalSeconds)
                : Loc.T("VM_Quick_Done", outcome.Elapsed.TotalSeconds));
    }

    internal bool HasExplicitSkipStatus { get; private set; }

    async Task<bool> TranslateCoreAsync(
        string textToSend,
        string detectionText,
        bool saveToHistory,
        Func<string, string>? transformOutput,
        string runningStatus,
        Func<TranslationOutcome, string> formatSuccessStatus)
    {
        if (!settings.HasProvider)
        {
            if (IsBusy)
            {
                run++;
                coordinator.Cancel();
                IsBusy = false;
            }
            Status = Loc.T("VM_Quick_NoProviderConfigured");
            IsError = true;
            return false;
        }

        var myRun = ++run;
        lastEntry = null;
        HasExplicitSkipStatus = false;
        IsBusy = true;
        IsError = false;
        Status = runningStatus;
        OutputText = "";
        SetDetectedIso("");

        try
        {
            var from = SourceSelected?.Iso ?? "auto";
            var to = TargetSelected?.Iso ?? "en";
            if (from != "auto" && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            {
                coordinator.Cancel();
                Status = Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(from));
                HasExplicitSkipStatus = true;
                IsError = false;
                return false;
            }
            var skipMismatch = skipMismatchOnce;
            skipMismatchOnce = false;
            string? mismatchedFrom = null;

            // If the user left a fixed source language whose script cannot represent the input
            // (e.g. Russian selected while Japanese text is entered), auto-detect in the same pass.
            // Skip the extra LLM detect call completely when local detection identifies the language.
            string? localIso = null;
            if (!skipMismatch && from != "auto")
            {
                if (LocalLanguageDetector.CheckScriptAndDetect(detectionText, from, out var mismatchDet))
                {
                    mismatchedFrom = from;
                    from = "auto";
                    suppressAutoRetranslate = true;
                    try
                    {
                        if (FindByIso(SourceLanguages, "auto") is { } autoItem)
                            SourceSelected = autoItem;
                    }
                    finally
                    {
                        suppressAutoRetranslate = false;
                    }
                    Status = Loc.T("VM_Quick_AutoDetecting", LanguageNames.Label(mismatchedFrom));
                    localIso = mismatchDet?.Iso;
                }
            }
            else if (from == "auto")
            {
                localIso = LocalLanguageDetector.DetectUnambiguous(detectionText);
            }

            if (from == "auto" && localIso is not null)
            {
                from = localIso;
                SetDetectedIso(localIso);
                if (string.Equals(localIso, to, StringComparison.OrdinalIgnoreCase))
                {
                    var smartTarget = mismatchedFrom is not null && !string.Equals(mismatchedFrom, localIso, StringComparison.OrdinalIgnoreCase)
                        ? mismatchedFrom
                        : QuickTranslatePresets.ResolveFallbackTargetIso(localIso, to, settings, history?.Entries);
                    if (smartTarget is null)
                    {
                        coordinator.Cancel();
                        Status = Loc.T("VM_Quick_AlreadyInLanguage", LanguageNames.Label(localIso));
                        HasExplicitSkipStatus = true;
                        IsError = false;
                        return false;
                    }
                    to = smartTarget;
                    SetTargetSelection(smartTarget);
                }
            }

            var outcome = await coordinator.TranslateAsync(
                textToSend,
                from,
                to,
                Tier,
                partial =>
                {
                    if (myRun != run || disposed) return;
                    OutputText = transformOutput is not null ? transformOutput(partial) : partial;
                },
                lang =>
                {
                    if (myRun != run || disposed) return;
                    SetDetectedIso(lang);
                },
                resolveTarget: detectedIso =>
                {
                    if (myRun != run || disposed)
                        throw new OperationCanceledException();
                    if (!string.Equals(detectedIso, to, StringComparison.OrdinalIgnoreCase))
                        return to;
                    var smartTarget = mismatchedFrom is not null && !string.Equals(mismatchedFrom, detectedIso, StringComparison.OrdinalIgnoreCase)
                        ? mismatchedFrom
                        : QuickTranslatePresets.ResolveFallbackTargetIso(detectedIso, to, settings, history?.Entries);
                    if (smartTarget is null)
                        throw new SameLanguageException(detectedIso);
                    to = smartTarget;
                    SetTargetSelection(smartTarget);
                    return smartTarget;
                },
                optionsOverride: SelectedPreset?.Options ?? PresetChoices[0].Options,
                saveToHistory: saveToHistory);

            if (myRun != run || disposed) return false;
            lastEntry = saveToHistory ? outcome.Entry : null;
            OutputText = transformOutput is not null ? transformOutput(outcome.Entry.Output) : outcome.Entry.Output;
            Status = formatSuccessStatus(outcome);
            IsError = false;
            return !string.IsNullOrWhiteSpace(OutputText);
        }
        catch (SameLanguageException ex)
        {
            if (myRun == run && !disposed)
            {
                Status = Loc.T("VM_Quick_AlreadyInLanguage", LanguageNames.Label(ex.Iso));
                HasExplicitSkipStatus = true;
                IsError = false;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            if (myRun == run && !disposed)
            {
                Status = Loc.T("VM_Translate_Cancelled");
                HasExplicitSkipStatus = true;
                IsError = false;
            }
            return false;
        }
        catch (Exception ex)
        {
            if (myRun == run && !disposed)
            {
                Status = ProviderErrors.StatusMessage(ex, Loc.T("VM_Quick_TranslationFailed"),
                    ProviderErrors.SafeUrl(() => settings.Route(Tier).BaseUrl));
                IsError = true;
            }
            return false;
        }
        finally
        {
            if (myRun == run && !disposed)
                IsBusy = false;
        }
    }

    void SetTargetSelection(string targetIso)
    {
        suppressAutoRetranslate = true;
        try
        {
            if (FindByIso(TargetLanguages, targetIso) is { } tgt)
            {
                TargetSelected = tgt;
                lastTargetIso = tgt.Iso;
            }
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
    }

    public bool CanLockDetected =>
        detectedIso.Length > 0 &&
        detectedIso != "auto" &&
        SourceSelected?.Iso == "auto" &&
        FindByIso(SourceLanguages, detectedIso) is not null;

    [RelayCommand(CanExecute = nameof(CanLockDetected))]
    void LockDetected()
    {
        if (disposed || !CanLockDetected) return;
        var iso = detectedIso;
        var src = FindByIso(SourceLanguages, iso);
        if (src is null) return;
        SetDetectedIso("");
        suppressAutoRetranslate = true;
        try
        {
            SourceSelected = src;
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        Status = Loc.T("VM_Translate_SourceSetTo", src.DisplayName);
    }

    string EffectiveSwapSource() =>
        SourceSelected is { Iso: not "auto" } src ? src.Iso : detectedIso;

    void SetDetectedIso(string iso)
    {
        detectedIso = iso;
        Detected = iso.Length > 0 ? LanguageNames.Label(iso) : "";
        OnPropertyChanged(nameof(CanSwap));
        LockDetectedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    void Swap()
    {
        if (disposed) return;
        var from = EffectiveSwapSource();
        if (from.Length == 0 || from == "auto" || TargetSelected is null) return;
        var newTarget = FindByIso(TargetLanguages, from);
        var newSource = FindByIso(SourceLanguages, TargetSelected.Iso);
        if (newSource is null || newTarget is null) return;

        SetDetectedIso("");
        suppressAutoRetranslate = true;
        try
        {
            SourceSelected = newSource;
            TargetSelected = newTarget;
            lastSourceIso = newSource.Iso;
            lastTargetIso = newTarget.Iso;
        }
        finally
        {
            suppressAutoRetranslate = false;
        }

        if (!string.IsNullOrWhiteSpace(SourceText) && !IsSecretBlocked)
        {
            skipMismatchOnce = true;
            RunTranslate();
        }
    }

    [RelayCommand]
    void ClearSource()
    {
        if (disposed) return;
        if (IsBusy)
        {
            run++;
            coordinator.Cancel();
            IsBusy = false;
        }
        allowedSecretText = null;
        safeMaskedSource = null;
        currentSecretDetection = null;
        SourceText = "";
        OutputText = "";
        SetDetectedIso("");
        Status = Loc.T("VM_Quick_Cleared");
        IsError = false;
        SourceFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    Task<bool> MaskAndTranslateAsync()
    {
        if (disposed) return Task.FromResult(false);
        var source = SourceText ?? "";
        if (string.IsNullOrWhiteSpace(source)) return Task.FromResult(false);

        var masked = SecretGuard.Mask(source, currentSecretDetection, settings.BuildSecretGuardOptions());
        allowedSecretText = null;
        safeMaskedSource = null;
        SourceText = masked;
        RefreshSecretDetection();
        if (IsSecretBlocked)
            return Task.FromResult(false);
        return TranslateAsync();
    }

    [RelayCommand]
    async Task<bool> MaskAndRestoreTranslateAsync()
    {
        if (disposed) return false;
        var source = SourceText ?? "";
        if (string.IsNullOrWhiteSpace(source)) return false;

        RefreshSecretDetection(ignoreSafeMask: true);
        if (currentSecretDetection is not { CanMask: true })
        {
            if (safeMaskedSource is not null)
            {
                safeMaskedSource = null;
                RefreshSecretDetection();
                if (!IsSecretBlocked)
                    return await TranslateAsync();
            }
            return false;
        }

        var session = SecretGuard.MaskForRoundTrip(source, currentSecretDetection, settings.BuildSecretGuardOptions());
        if (session.Entries.Count == 0 || !session.HasTranslatableText)
        {
            Status = Loc.T("VM_Translate_OnlySecrets");
            IsError = false;
            return false;
        }

        var detectionText = StripSecretPlaceholders(session.MaskedText);
        var ok = await TranslateCoreAsync(
            textToSend: session.MaskedText.Trim(),
            detectionText: detectionText.Length > 0 ? detectionText : session.MaskedText.Trim(),
            saveToHistory: false,
            transformOutput: session.Restore,
            runningStatus: Loc.T("VM_Translate_TranslatingSafely"),
            formatSuccessStatus: outcome => Loc.T("VM_Quick_DoneSafe", outcome.Elapsed.TotalSeconds));

        if (ok && !disposed)
        {
            safeMaskedSource = source.Trim();
            currentSecretDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
        }
        return ok;
    }

    static string StripSecretPlaceholders(string maskedText)
    {
        var start = maskedText.IndexOf("⟪SECRET_", StringComparison.Ordinal);
        if (start < 0) return maskedText.Trim();
        var sb = new System.Text.StringBuilder(maskedText.Length);
        var cursor = 0;
        while (cursor < maskedText.Length)
        {
            var tokenStart = maskedText.IndexOf("⟪SECRET_", cursor, StringComparison.Ordinal);
            if (tokenStart < 0)
            {
                sb.Append(maskedText, cursor, maskedText.Length - cursor);
                break;
            }
            var tokenEnd = maskedText.IndexOf('⟫', tokenStart);
            if (tokenEnd < 0)
            {
                sb.Append(maskedText, cursor, maskedText.Length - cursor);
                break;
            }
            sb.Append(maskedText, cursor, tokenStart - cursor);
            sb.Append(' ');
            cursor = tokenEnd + 1;
        }
        return sb.ToString().Trim();
    }

    [RelayCommand]
    Task<bool> TranslateAnywayAsync()
    {
        if (disposed) return Task.FromResult(false);
        var trimmed = SourceText?.Trim() ?? "";
        if (trimmed.Length == 0) return Task.FromResult(false);
        safeMaskedSource = null;
        allowedSecretText = trimmed;
        RefreshSecretDetection();
        return TranslateAsync();
    }

    [RelayCommand]
    void CloseWindow() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    void Cancel()
    {
        if (IsBusy) coordinator.Cancel();
        else CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void Copy()
    {
        if (!HasOutput) return;
        CopyRequested?.Invoke(OutputText);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    async Task Insert()
    {
        if (!HasOutput || disposed) return;
        var hwnd = TargetWindow;
        var text = OutputText;

        if (InsertAsync is { } insertAsync)
        {
            IsInserting = true;
            Status = Loc.T("VM_Quick_Pasting");
            IsError = false;
            bool ok;
            try
            {
                ok = await insertAsync(hwnd, text);
            }
            catch (Exception ex)
            {
                Program.LogCrash(ex);
                ok = false;
            }
            finally
            {
                IsInserting = false;
            }

            if (disposed) return;
            if (ok)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Status = Loc.T("VM_Quick_PasteFailed");
                IsError = true;
                ActivateRequested?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
        InsertRequested?.Invoke(hwnd, text);
    }

    [RelayCommand]
    void OpenInMain()
    {
        var matchingEntry = lastEntry is not null &&
                            string.Equals(lastEntry.Source, SourceText?.Trim(), StringComparison.Ordinal) &&
                            string.Equals(lastEntry.Output, OutputText, StringComparison.Ordinal)
            ? lastEntry
            : null;
        OpenInMainRequested?.Invoke(
            SourceText ?? "",
            SourceSelected?.Iso ?? "auto",
            TargetSelected?.Iso ?? "en",
            matchingEntry);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        settingsService.FavoriteLanguagesChanged -= OnFavoriteLanguagesChanged;
        settingsService.Saved -= OnSettingsSaved;
        if (IsBusy) coordinator.Cancel();
    }
}
