using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Material.Icons;

namespace Hakata.ViewModels;

public sealed record QuickModelChoice(string Provider, string Model, string Label, bool IsCurrent);

/// <summary>
/// Compact popup translator triggered by a global hotkey or double-copy.
/// Keeps its own default target language, fallback pair, preset ("заготовка"), and quality tier
/// independent from MainWindow, while streaming via <see cref="TranslationCoordinator"/>.
/// </summary>
public sealed partial class QuickTranslateViewModel : Observable, IDisposable, IInsightCardModel
{
    readonly SettingsService settingsService;
    readonly TranslationCoordinator coordinator;
    readonly bool ownsCoordinator;
    readonly History? history;
    readonly IMacOsPermissionService? macOsPermissions;
    int run;
    bool disposed;
    bool suppressAutoRetranslate;
    bool skipMismatchOnce;
    bool userPickedTargetManually;
    string? ruleBaseTargetIso;
    string detectedIso = "";
    string lastSourceIso = "auto";
    string lastTargetIso = "en";
    string? lastTranslatedSource;
    string? activeTranslateSource;
    ProviderRoute? sessionModelOverride;
    bool isPartialFailure;
    bool outputDirty;
    CancellationTokenSource? outputSaveCts;
    CancellationTokenSource? debounceCts;
    HistoryEntry? lastEntry;
    HistoryEntry? lastLineageEntry;
    string? targetAppName;
    long lastInsertedAt;
    readonly SecretGuardViewModel secretGuard;

    internal int AutoRetranslateDelayMs { get; set; } = 550;

    static readonly TimeSpan DoubleClickTime = TimeSpan.FromMilliseconds(500);

    const double MinLocalConfidence = 0.75;

    AppSettings settings => settingsService.Settings;

    public List<LangItem> SourceLanguages { get; private set; }
    public List<LangItem> TargetLanguages { get; private set; }
    public IReadOnlyList<QuickPresetChoice> PresetChoices { get; private set; }
    public ObservableCollection<QuickModelChoice> ModelChoices { get; } = [];
    public SpeakViewModel? Speak { get; }

    [ObservableProperty] private LangItem? sourceSelected;
    [ObservableProperty] private LangItem? targetSelected;
    [ObservableProperty] private QuickPresetChoice selectedPreset;
    [ObservableProperty] private QualityTier tier;
    [ObservableProperty] private bool useQuickModelOverride;
    [ObservableProperty] private string sourceText = "";
    [ObservableProperty] private string outputText = "";
    [ObservableProperty] private string translitTarget = "";
    [ObservableProperty] private string detected = "";
    [ObservableProperty] private string ruleBadgeText = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private string? statusDetail;
    [ObservableProperty] private int? statusSettingsTab;
    [ObservableProperty] private bool isError;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isInserting;
    [ObservableProperty] private bool isPinned;
    [ObservableProperty] private bool isSourceCollapsed;
    [ObservableProperty] private IntPtr targetWindow;

    public bool HasSecretWarning => secretGuard.HasSecretWarning;
    public string SecretWarningText => secretGuard.SecretWarningText;
    public bool IsSecretBlocked => secretGuard.IsSecretBlocked;
    public bool CanMaskSecret => secretGuard.CanMaskSecret;

    public string DetectedBadgeText => string.IsNullOrEmpty(Detected) ? "" : Loc.T("Quick_DetectedBadge", Detected);
    public bool HasRuleBadge => RuleBadgeText.Length > 0 && !HasTargetPreview;
    public bool HasDetectedOrRuleBadge => !string.IsNullOrEmpty(Detected) || HasRuleBadge || HasTargetPreview;
    public bool HasSource => !string.IsNullOrEmpty(SourceText);
    bool HasNonBlankSource => !string.IsNullOrWhiteSpace(SourceText);
    public bool HasOutput => !string.IsNullOrWhiteSpace(OutputText);
    public bool HasTranslitTarget => TranslitTarget.Length > 0;
    public bool IsOutputStale => HasOutput && !IsBusy &&
        (isPartialFailure ||
         (lastTranslatedSource is not null && !IsTranslated((SourceText ?? "").Trim())));
    public bool CanCollapseSource => (SourceText ?? "").Length > 70 || (SourceText ?? "").Contains('\n');
    public MaterialIconKind CollapseSourceIcon => IsSourceCollapsed ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronUp;
    public string CollapseSourceTip => IsSourceCollapsed
        ? Loc.T("Quick_ExpandSourceTip")
        : Loc.T("Quick_CollapseSourceTip");
    bool HasSoundRoute => !string.IsNullOrWhiteSpace(settings.SoundUrl) || !string.IsNullOrWhiteSpace(settings.SoundRoute.BaseUrl);
    public bool HasSpeak => Speak is not null;
    public bool CanSpeak => Speak is not null && (Speak.IsSpeaking || (HasOutput && !IsBusy && !Speak.IsExporting && HasSoundRoute));
    Func<bool>? macOsAccessibilityOverride;
    internal Func<bool>? MacOsAccessibilityOverride
    {
        get => macOsAccessibilityOverride;
        set
        {
            macOsAccessibilityOverride = value;
            NotifyInsertAvailability();
        }
    }

    bool IsInsertSupportedOnPlatform =>
        MacOsAccessibilityOverride?.Invoke() ??
        (!OperatingSystem.IsMacOS() ||
         (macOsPermissions is not null
             ? macOsPermissions.Check(MacOsPermissionKind.Accessibility).State == MacOsPermissionState.Granted
             : MacOsInterop.IsAccessibilityTrustedSafe()));

    bool HasInsertTarget =>
        TargetWindow != IntPtr.Zero ||
        ((LinuxSession.IsNativeWayland || LinuxSession.IsX11) && LinuxSession.CurrentCapabilities.CanSynthesizeInput);

    public bool CanOpenInMain => !string.IsNullOrWhiteSpace(SourceText) || HasOutput;
    public bool CanCopy => HasOutput && !IsReplyNotTranslated;
    public bool CanInsert => CanCopy && !IsBusy && !IsInserting && HasInsertTarget && IsInsertSupportedOnPlatform;
    public bool IsTranslatePrimary =>
        HasContext && !string.IsNullOrWhiteSpace(SourceText) && !IsBusy && !IsSecretBlocked && (IsReplyNotTranslated || !HasOutput);
    public bool ShowPasteButton => HasInsertTarget &&
        (IsInsertSupportedOnPlatform || OperatingSystem.IsMacOS() || MacOsAccessibilityOverride is not null);
    enum StatusPromptKind { None, EnterText, TranslateReply, ContextCleared }
    StatusPromptKind activeStatusPrompt;
    bool settingStatusPrompt;

    void SetStatusPrompt(StatusPromptKind kind)
    {
        settingStatusPrompt = true;
        try
        {
            Status = kind switch
            {
                StatusPromptKind.EnterText => EnterTextPrompt,
                StatusPromptKind.TranslateReply => TranslateReplyPrompt,
                StatusPromptKind.ContextCleared => Loc.T("Quick_ContextCleared"),
                _ => "",
            };
        }
        finally
        {
            settingStatusPrompt = false;
        }
        activeStatusPrompt = kind;
    }

    bool? shortcutMacOsOverride;
    internal bool? ShortcutMacOsOverride
    {
        get => shortcutMacOsOverride;
        set
        {
            shortcutMacOsOverride = value;
            if (Speak is not null)
                Speak.ShortcutMacOsOverride = value;
            if (activeStatusPrompt != StatusPromptKind.None)
                SetStatusPrompt(activeStatusPrompt);
            NotifyShortcutHints();
        }
    }
    string FormatShortcut(string text) =>
        ShortcutPlatform.FormatShortcut(text, shortcutMacOsOverride ?? OperatingSystem.IsMacOS());
    string TranslateReplyPrompt => FormatShortcut(Loc.T("VM_Quick_TranslateReplyPrompt"));
    string EnterTextPrompt => FormatShortcut(Loc.T("VM_Quick_EnterTextPrompt"));
    public string AddToContextTip => FormatShortcut(Loc.T(
        !HasNonBlankSource ? "Quick_OpenContextTip" : HasContext ? "Quick_AppendToContextTip" : "Quick_UseAsContextTip"));
    public string RetranslateTip => FormatShortcut(Loc.T("Quick_RetranslateTip"));
    public string SwapLanguagesTip => FormatShortcut(Loc.T("Quick_SwapLanguagesTip"));
    public string OpenInMainTip => FormatShortcut(Loc.T("Quick_OpenInMainTip"));
    public string QualityQuickTip => FormatShortcut(Loc.T("Quick_QualityQuickTip"));
    public string QualityBasicTip => FormatShortcut(Loc.T("Quick_QualityBasicTip"));
    public string QualityStandardTip => FormatShortcut(Loc.T("Quick_QualityStandardTip"));
    public string QualityBestTip => FormatShortcut(Loc.T("Quick_QualityBestTip"));
    public string StatusTip =>
        !string.IsNullOrEmpty(StatusDetail) && !string.Equals(StatusDetail, Status, StringComparison.Ordinal)
            ? (string.IsNullOrEmpty(Status) ? StatusDetail : $"{Status}\n{StatusDetail}")
            : Status;
    public bool HasStatusSettingsTab => IsError && StatusSettingsTab is not null;
    public MaterialIconKind PinWindowIcon => IsPinned ? MaterialIconKind.Pin : MaterialIconKind.PinOutline;
    public string CopyTip => FormatShortcut(HasOutput && IsReplyNotTranslated
        ? Loc.T("VM_Quick_TranslateReplyPrompt")
        : IsPinned
            ? Loc.T("Quick_CopyTipPinned")
            : Loc.T("Quick_CopyTip"));
    public string PinWindowTip => IsPinned
        ? Loc.T("VM_Quick_UnpinWindowTip")
        : Loc.T("VM_Quick_PinWindowTip");

    /// <summary>Wayland: app that gets the translation. There is no <see cref="TargetWindow"/> to read it from.</summary>
    internal string? ShellTargetAppName
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(PasteTip));
            OnPropertyChanged(nameof(PasteButtonLabel));
        }
    }

    public string PasteButtonLabel
    {
        get
        {
            var appName = (targetAppName ?? ShellTargetAppName)?.Trim();
            if (IsPinned && !string.IsNullOrWhiteSpace(appName))
                return Loc.T("Quick_PasteToNamedApp", TruncateAppName(appName, 12));
            return Loc.T("Quick_PasteToApp");
        }
    }

    static string TruncateAppName(string name, int maxChars)
    {
        var clean = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length <= maxChars) return clean;
        var cut = maxChars - 1;
        if (cut > 0 && char.IsHighSurrogate(clean[cut - 1]))
            cut--;
        return clean[..cut].TrimEnd() + "…";
    }

    public string PasteTip
    {
        get
        {
            if (TargetWindow != IntPtr.Zero && !IsInsertSupportedOnPlatform)
            {
                var missingAcc = Loc.Manager.GetString("VM_Quick_PasteNeedsAccessibility", Loc.Instance.ActiveCulture);
                return string.IsNullOrWhiteSpace(missingAcc)
                    ? "Copied to clipboard only — grant Accessibility permission in System Settings to paste into apps"
                    : missingAcc;
            }
            if (HasOutput && IsReplyNotTranslated)
                return TranslateReplyPrompt;
            var appName = targetAppName ?? ShellTargetAppName;
            return FormatShortcut(!string.IsNullOrWhiteSpace(appName)
                ? Loc.T("VM_Quick_PasteIntoApp", appName)
                : Loc.T("VM_Quick_PasteIntoActive"));
        }
    }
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
    public bool HasQuickModelOverride => settings.HasQuickTranslateModelOverride;
    public bool IsQuickModelTier => sessionModelOverride is null && HasQuickModelOverride && UseQuickModelOverride;
    public bool IsBasicTier => sessionModelOverride is null && !IsQuickModelTier && Tier == QualityTier.Basic;
    public bool IsStandardTier => sessionModelOverride is null && !IsQuickModelTier && Tier == QualityTier.Standard;
    public bool IsBestTier => sessionModelOverride is null && !IsQuickModelTier && Tier == QualityTier.Best;

    ProviderRoute ActiveRoute => sessionModelOverride
        ?? (IsQuickModelTier ? settings.QuickTranslateRoute(settings.QuickTranslateTier) : settings.Route(Tier));
    public bool IsTargetPinned =>
        TargetSelected is not null &&
        string.Equals(settings.QuickTranslateTargetLang, TargetSelected.Iso, StringComparison.OrdinalIgnoreCase);
    public MaterialIconKind PinTargetIcon => IsTargetPinned ? MaterialIconKind.Bookmark : MaterialIconKind.BookmarkOutline;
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
        ? (ActiveRoute.Model is { Length: > 0 } m ? m : Loc.T("VM_Quick_NoModel"))
        : Loc.T("VM_Quick_NoProvider");

    public event EventHandler? CloseRequested;
    public event EventHandler? ActivateRequested;
    public event EventHandler? TriggerLoaded;
    public event EventHandler? SourceFocusRequested;
    public event EventHandler? SourceSelectAllRequested;
    public event EventHandler? ContextFocusRequested;
    public event EventHandler? ContextTailScrollRequested;
    public event Action<string>? CopyRequested;
    public event Action<IntPtr, string>? InsertRequested;
    public Func<IntPtr, string, Task<bool>>? InsertAsync { get; set; }
    public event Action<string, string, string, HistoryEntry?>? OpenInMainRequested;
    public event Action<int?>? OpenSettingsRequested;
    public event Action<int, int>? ChunkProgressChanged;

    public QuickTranslateViewModel(
        SettingsService settingsService,
        TranslationCoordinator coordinator,
        History? history = null,
        ISpeechProvider? speechProvider = null,
        ISpeechPlayer? speechPlayer = null,
        bool ownsCoordinator = false,
        IMacOsPermissionService? macOsPermissions = null)
    {
        this.settingsService = settingsService;
        this.coordinator = coordinator;
        this.ownsCoordinator = ownsCoordinator;
        this.history = history;
        this.macOsPermissions = macOsPermissions;
        secretGuard = new SecretGuardViewModel(settings);
        secretGuard.PropertyChanged += OnSecretGuardPropertyChanged;
        var initialEntries = history?.SnapshotEntries() ?? [];
        SourceLanguages = LanguageCatalog.Build(initialEntries, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(initialEntries, includeAuto: false, settings.FavoriteLanguages);
        PresetChoices = QuickTranslatePresets.BuildChoices(settings);
        if (speechProvider is not null && speechPlayer is not null && history is not null)
        {
            Speak = new SpeakViewModel(
                speechProvider, settings, speechPlayer, history,
                () => lastEntry,
                () => OutputText,
                new StatusSink(
                    msg => Status = msg,
                    err => IsError = err,
                    detail => StatusDetail = detail,
                    tab => StatusSettingsTab = tab,
                    isError: () => IsError),
                (entry, cost) =>
                {
                    if (cost > 0 && (entry is null || !history.AddCost(entry, cost)))
                        coordinator.AddPendingCost(cost);
                },
                coordinator,
                isQuickTranslate: true);
            Speak.PropertyChanged += OnSpeakPropertyChanged;
        }
        settingsService.FavoriteLanguagesChanged += OnFavoriteLanguagesChanged;
        settingsService.Saved += OnSettingsSaved;
        if (this.macOsPermissions is not null)
            this.macOsPermissions.SnapshotChanged += OnMacOsPermissionsSnapshotChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        sourceSelected = FindByIso(SourceLanguages, "auto") ?? SourceLanguages[0];
        targetSelected = FindByIso(TargetLanguages, QuickTranslatePresets.ResolveDefaultTargetIso(settings)) ?? TargetLanguages[0];
        lastSourceIso = sourceSelected.Iso;
        lastTargetIso = targetSelected.Iso;
        selectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, settings.QuickTranslatePresetId);
        tier = settings.QuickTranslateTier;
        useQuickModelOverride = settings.HasQuickTranslateModelOverride;
        isPinned = settings.QuickTranslatePinByDefault;
        status = ShortcutPlatform.FormatShortcut(Loc.T("VM_Quick_EnterTextPrompt"));
        activeStatusPrompt = StatusPromptKind.EnterText;
        lastSecretConfigKey = ComputeSecretConfigKey();
    }

    void OnSecretGuardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            Notify(nameof(HasSecretWarning), nameof(SecretWarningText), nameof(IsSecretBlocked), nameof(CanMaskSecret), nameof(IsTranslatePrimary));
            RefreshTargetPreview();
            return;
        }
        OnPropertyChanged(e.PropertyName);
        if (e.PropertyName == nameof(IsSecretBlocked))
        {
            OnPropertyChanged(nameof(IsTranslatePrimary));
            RefreshTargetPreview();
        }
    }

    void OnMacOsPermissionsSnapshotChanged(MacOsPermissionSnapshot _)
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (!disposed)
                NotifyInsertAvailability();
        });
    }

    void NotifyInsertAvailability()
    {
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CopyTip));
        OnPropertyChanged(nameof(CanInsert));
        OnPropertyChanged(nameof(IsTranslatePrimary));
        OnPropertyChanged(nameof(CanAppendOutputToContext));
        OnPropertyChanged(nameof(ShowPasteButton));
        OnPropertyChanged(nameof(PasteTip));
        OnPropertyChanged(nameof(PasteButtonLabel));
        InsertCommand.NotifyCanExecuteChanged();
    }

    void NotifyShortcutHints() => Notify(
        nameof(SourcePlaceholder),
        nameof(CopyTip),
        nameof(PasteTip),
        nameof(QuickInsightsTip),
        nameof(AddToContextTip),
        nameof(RetranslateTip),
        nameof(SwapLanguagesTip),
        nameof(OpenInMainTip),
        nameof(QualityQuickTip),
        nameof(QualityBasicTip),
        nameof(QualityStandardTip),
        nameof(QualityBestTip));

    void OnLanguageChanged()
    {
        if (disposed) return;
        RefreshPresetChoices();
        SetDetectedIso(detectedIso);
        if (HasSecretWarning)
            RefreshSecretDetection();
        if (HasContext)
            PrepareReferenceText();
        Notify(nameof(DetectedBadgeText), nameof(LanguageSummary),
            nameof(PinTargetTip), nameof(PinWindowTip), nameof(CollapseSourceTip),
            nameof(TargetFavoriteTip), nameof(ModelLabel),
            nameof(PasteButtonLabel),
            nameof(ContextLanguageLabel), nameof(HasContextLanguage),
            nameof(ToggleContextTranslationTip),
            nameof(CollapseContextTip), nameof(ContextPlaceholder),
            nameof(TargetPreviewText), nameof(HasTargetPreview), nameof(HasDetectedOrRuleBadge));
        if (activeStatusPrompt != StatusPromptKind.None)
            SetStatusPrompt(activeStatusPrompt);
        NotifyShortcutHints();
    }

    void RefreshPresetChoices()
    {
        var prevId = SelectedPreset?.Id ?? settings.QuickTranslatePresetId;
        PresetChoices = QuickTranslatePresets.BuildChoices(settings);
        OnPropertyChanged(nameof(PresetChoices));
        suppressAutoRetranslate = true;
        try
        {
            SelectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, prevId);
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
    }

    void OnSpeakPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SpeakViewModel.IsSpeaking)
            or nameof(SpeakViewModel.IsFetching)
            or nameof(SpeakViewModel.IsExporting))
        {
            OnPropertyChanged(nameof(CanSpeak));
            if (e.PropertyName == nameof(SpeakViewModel.IsFetching))
                OnPropertyChanged(nameof(ShowBusyProgress));
        }
    }

    partial void OnDetectedChanged(string value) => Notify(nameof(DetectedBadgeText), nameof(HasDetectedOrRuleBadge));
    partial void OnRuleBadgeTextChanged(string value)
    {
        Notify(nameof(HasRuleBadge), nameof(HasDetectedOrRuleBadge));
        RefreshTargetPreview();
    }

    partial void OnStatusChanged(string value)
    {
        if (!settingStatusPrompt)
            activeStatusPrompt = StatusPromptKind.None;
        IsError = false;
        StatusDetail = null;
        StatusSettingsTab = null;
        OnPropertyChanged(nameof(StatusTip));
    }

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusTip));
    partial void OnStatusSettingsTabChanged(int? value) => Notify(nameof(HasStatusSettingsTab), nameof(ShowUndoContextInStatus));
    partial void OnIsErrorChanged(bool value) => Notify(nameof(HasStatusSettingsTab), nameof(ShowUndoContextInStatus));
    partial void OnIsPinnedChanged(bool value) => Notify(nameof(PinWindowIcon), nameof(PinWindowTip), nameof(CopyTip), nameof(PasteButtonLabel));
    partial void OnIsSourceCollapsedChanged(bool value) => Notify(nameof(CollapseSourceIcon), nameof(CollapseSourceTip));
    partial void OnTranslitTargetChanged(string value) => OnPropertyChanged(nameof(HasTranslitTarget));
    partial void OnIsBusyChanged(bool value)
    {
        InsightPick = null;
        Notify(nameof(IsOutputStale), nameof(CanSpeak), nameof(CanAppendOutputToContext));
        NotifyInsertAvailability();
        NotifyQuickInsightsCanExecute();
        RefreshTargetPreview();
        if (!IsError)
            UpdateReplyPrompt(); // the reply may have been typed while the text before it was being translated
    }

    partial void OnIsInsertingChanged(bool value)
    {
        NotifyInsertAvailability();
    }

    static LangItem? FindByIso(List<LangItem> items, string iso) =>
        items.FirstOrDefault(l => string.Equals(l.Iso, iso, StringComparison.OrdinalIgnoreCase));

    partial void OnOutputTextChanged(string? oldValue, string newValue)
    {
        InsightPick = null;
        foreach (var insight in Insights)
            if (insight is not null) InsightTracker.OnOutputChanged(insight, newValue ?? "");
        if (!IsBusy && !suppressQuickOutputEdit)
        {
            isPartialFailure = false;
            if (InsightsBusy)
                CancelInsightsInFlight();
            if (string.IsNullOrWhiteSpace(newValue) && InsightsVisible)
                InsightsVisible = false;
            FollowManualQuickInsightEdits(oldValue ?? "", newValue ?? "");
            if (lastEntry is not null && history is not null)
            {
                outputDirty = true;
                ScheduleDebouncedOutputSave();
            }
        }
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(CanOpenInMain));
        NotifyInsertAvailability();
        OnPropertyChanged(nameof(IsOutputStale));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(CanAppendOutputToContext));
        NotifyQuickInsightsCanExecute();
        RefreshTargetPreview();
    }

    void ScheduleDebouncedOutputSave()
    {
        if (disposed) return;
        var cts = Cts.Replace(ref outputSaveCts, cancelPrevious: true);
        _ = RunOutputSaveDebouncedAsync(cts, cts.Token);
    }

    async Task RunOutputSaveDebouncedAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Error("waiting to save the edited translation failed", ex);
            return;
        }
        if (token.IsCancellationRequested || disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (!token.IsCancellationRequested && !disposed && ReferenceEquals(outputSaveCts, cts))
                CommitOutputEdit();
        });
    }

    internal void CommitOutputEdit()
    {
        Cts.CancelAndDispose(ref outputSaveCts);
        if (!outputDirty) return;
        outputDirty = false;
        if (lastEntry is { } entry && history is not null)
        {
            history.SaveOutput(entry, OutputText ?? "");
            if (settings.SaveExtras && Insights.Count > 0)
                history.SaveInsights(entry, Insights);
        }
    }

    partial void OnTargetWindowChanged(IntPtr value)
    {
        targetAppName = OperatingSystem.IsWindows()
            ? Win32Input.TryGetWindowAppName(value)
            : OperatingSystem.IsMacOS()
                ? MacOsInput.TryGetProcessAppName(value)
                : null;
        NotifyInsertAvailability();
    }

    partial void OnSourceTextChanged(string value)
    {
        if (!suppressAutoRetranslate) CommitOutputEdit();
        lastEntry = null;
        ClearInsights();
        SetDetectedIso("");
        Notify(nameof(HasSource), nameof(ShowAddToContextButton), nameof(AddToContextTip), nameof(CanReplaceContext),
            nameof(CanAppendOutputToContext), nameof(CanOpenInMain), nameof(IsOutputStale), nameof(CanCollapseSource));
        NotifyQuickInsightsCanExecute(); // a source edit makes the shown translation stale
        NotifyInsertAvailability();
        RefreshTargetPreview();
        if (!CanCollapseSource && IsSourceCollapsed)
            IsSourceCollapsed = false;

        var trimmed = (value ?? "").Trim();
        secretGuard.ClearSafeMaskIfChanged(trimmed);
        isSentReplyShown = false;

        var wasBlocked = IsSecretBlocked;
        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            CancelDebounce();
            CancelInFlightRun();
            Speak?.Cancel(silent: true);
            if (!suppressAutoRetranslate)
            {
                OutputText = "";
                TranslitTarget = "";
                RuleBadgeText = "";
                lastTranslatedSource = null;
                isPartialFailure = false;
                OnPropertyChanged(nameof(IsOutputStale));
                Status = SecretPausedStatus;
                IsError = false;
            }
        }
        else if (wasBlocked && !suppressAutoRetranslate && string.Equals(Status, SecretPausedStatus, StringComparison.Ordinal))
        {
            Status = "";
            IsError = false;
        }

        if (!suppressAutoRetranslate && !disposed && !IsSecretBlocked)
        {
            if (trimmed.Length == 0)
            {
                lastLineageEntry = null;
                CancelDebounce();
                CancelInFlightRun();
                Speak?.Cancel(silent: true);
                OutputText = "";
                TranslitTarget = "";
                RuleBadgeText = "";
                lastTranslatedSource = null;
                isPartialFailure = false;
                if (!HasContext)
                {
                    RestorePickedTarget();
                    if (!userPickedTargetManually)
                        RestoreRuleBaseTarget();
                }
                OnPropertyChanged(nameof(IsOutputStale));
                OnPropertyChanged(nameof(SourcePlaceholder));
                RefreshTargetPreview();
                SetStatusPrompt(StatusPromptKind.EnterText);
                IsError = false;
            }
            else if (HasContext)
            {
                CancelDebounce();
                UpdateReplyPrompt(fromEdit: true);
            }
            else if ((lastTranslatedSource is not null && !IsTranslated(trimmed)) ||
                     (IsBusy && !string.Equals(trimmed, activeTranslateSource, StringComparison.Ordinal)))
                ScheduleDebouncedRetranslate();
        }
    }

    void CancelDebounce() => Cts.CancelAndDispose(ref debounceCts);

    void CancelInFlightRun()
    {
        run++;
        coordinator.Cancel();
        if (IsBusy)
        {
            activeTranslateSource = null;
            IsBusy = false;
        }
    }

    void ScheduleDebouncedRetranslate()
    {
        var delay = AutoRetranslateDelayMs;
        if (delay <= 0 || disposed) return;
        Cts.CancelAndDispose(ref debounceCts);
        var cts = new CancellationTokenSource();
        debounceCts = cts;
        var token = cts.Token;
        _ = RunActionGuardedAsync(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            if (token.IsCancellationRequested || disposed || IsSecretBlocked) return false;
            var current = (SourceText ?? "").Trim();
            if (current.Length == 0 || IsTranslated(current))
                return false;
            return await TranslateAsync();
        });
    }

    static string SecretPausedStatus => Loc.T("VM_Translate_SecretPaused");

    void RefreshSecretDetection(bool resetAllowed = false, bool ignoreSafeMask = false)
    {
        var source = SourceText ?? "";
        var trimmed = source.Trim();
        var routeUrl = ActiveRoute.BaseUrl;
        var sourceIso = SourceSelected?.Iso ?? "auto";
        var usesDedicatedOverride = sessionModelOverride is not null || IsQuickModelTier;
        var mayUseBasic = !usesDedicatedOverride && Tier != QualityTier.Basic &&
            (sourceIso == "auto" ||
             (!skipMismatchOnce && LocalLanguageDetector.CheckScriptAndDetect(trimmed, sourceIso, out _)) ||
             (!SkipTransliteration && settings.WantsTransliteration(trimmed)));
        secretGuard.RefreshSecretDetection(
            source,
            isQuickTranslate: true,
            routeUrl,
            mayUseBasic,
            resetAllowed: resetAllowed,
            ignoreSafeMask: ignoreSafeMask);
    }

    void HandleRouteChanged()
    {
        CommitOutputEdit();
        lastEntry = null;
        var wasBlocked = IsSecretBlocked;
        lastSecretConfigKey = ComputeSecretConfigKey();
        RefreshSecretDetection(resetAllowed: true);
        if (HasContext) PrepareReferenceText();
        if (IsSecretBlocked)
        {
            CancelDebounce();
            ClearInsights();
            CancelInFlightRun();
            Speak?.Cancel(silent: true);
            OutputText = "";
            TranslitTarget = "";
            lastTranslatedSource = null;
            isPartialFailure = false;
            OnPropertyChanged(nameof(IsOutputStale));
            Status = SecretPausedStatus;
            IsError = false;
            return;
        }
        if (wasBlocked && string.Equals(Status, SecretPausedStatus, StringComparison.Ordinal))
        {
            Status = "";
            IsError = false;
        }
        if (CanAutoRetranslateOnOptionChange)
            RunTranslate();
    }

    bool CanAutoRetranslateOnOptionChange =>
        !disposed &&
        !string.IsNullOrWhiteSpace(SourceText) &&
        !IsSecretBlocked &&
        !(HasContext && !IsBusy && (IsReplyNotTranslated || !HasOutput));

    void RunTranslate()
    {
        if (secretGuard.MatchesSafeMask(SourceText))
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
            Log.Error("Quick Translate failed", ex);
        }
    }

    partial void OnSourceSelectedChanged(LangItem? value)
    {
        if (!suppressAutoRetranslate)
        {
            CommitOutputEdit();
            lastEntry = null;
        }
        if (!suppressAutoRetranslate && value is { Iso: not "auto" } &&
            TargetSelected is { } tgt &&
            string.Equals(value.Iso, tgt.Iso, StringComparison.OrdinalIgnoreCase) &&
            lastSourceIso != "auto" &&
            !string.Equals(lastSourceIso, value.Iso, StringComparison.OrdinalIgnoreCase) &&
            FindByIso(TargetLanguages, lastSourceIso) is not null)
        {
            userPickedTargetManually = true;
            ruleBaseTargetIso = null;
            pickedTargetIso = null;
            RuleBadgeText = "";
            SetTargetSelection(lastSourceIso);
            OnPropertyChanged(nameof(SourcePlaceholder));
        }
        if (value is not null)
            lastSourceIso = value.Iso;
        OnPropertyChanged(nameof(CanSwap));
        OnPropertyChanged(nameof(LanguageSummary));
        OnPropertyChanged(nameof(SourcePlaceholder));
        OnPropertyChanged(nameof(CanTranslateContextAgain));
        RefreshTargetPreview();
        if (!suppressAutoRetranslate)
        {
            var wasBlocked = IsSecretBlocked;
            RefreshSecretDetection();
            if (IsSecretBlocked)
            {
                CancelDebounce();
                ClearInsights();
                CancelInFlightRun();
                Speak?.Cancel(silent: true);
                OutputText = "";
                TranslitTarget = "";
                RuleBadgeText = "";
                lastTranslatedSource = null;
                isPartialFailure = false;
                OnPropertyChanged(nameof(IsOutputStale));
                Status = SecretPausedStatus;
                IsError = false;
                return;
            }
            if (wasBlocked && string.Equals(Status, SecretPausedStatus, StringComparison.Ordinal))
            {
                Status = "";
                IsError = false;
            }
            if (CanAutoRetranslateOnOptionChange)
                RunTranslate();
        }
    }

    partial void OnTargetSelectedChanged(LangItem? value)
    {
        if (!suppressAutoRetranslate)
        {
            CommitOutputEdit();
            lastEntry = null;
        }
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
        if (!suppressAutoRetranslate)
        {
            userPickedTargetManually = true;
            ruleBaseTargetIso = null;
            pickedTargetIso = null;
            RuleBadgeText = "";
        }
        OnPropertyChanged(nameof(LanguageSummary));
        OnPropertyChanged(nameof(SourcePlaceholder));
        OnPropertyChanged(nameof(CanTranslateContextAgain));
        OnPropertyChanged(nameof(IsTargetPinned));
        OnPropertyChanged(nameof(PinTargetIcon));
        OnPropertyChanged(nameof(PinTargetTip));
        NotifyTargetFavoriteState();
        RefreshTargetPreview();
        if (!suppressAutoRetranslate && CanAutoRetranslateOnOptionChange)
            RunTranslate();
    }

    partial void OnSelectedPresetChanged(QuickPresetChoice value)
    {
        if (!suppressAutoRetranslate)
        {
            CommitOutputEdit();
            lastEntry = null;
        }
        if (!suppressAutoRetranslate && CanAutoRetranslateOnOptionChange)
            RunTranslate();
    }

    partial void OnTierChanged(QualityTier value)
    {
        if (!suppressAutoRetranslate)
        {
            CommitOutputEdit();
            lastEntry = null;
        }
        NotifyTierProperties();
        if (!suppressAutoRetranslate)
            HandleRouteChanged();
    }

    partial void OnUseQuickModelOverrideChanged(bool value)
    {
        if (!suppressAutoRetranslate)
        {
            CommitOutputEdit();
            lastEntry = null;
        }
        NotifyTierProperties();
        if (!suppressAutoRetranslate)
            HandleRouteChanged();
    }

    void NotifyTierProperties() => Notify(
        nameof(HasQuickModelOverride),
        nameof(IsQuickModelTier),
        nameof(IsBasicTier),
        nameof(IsStandardTier),
        nameof(IsBestTier),
        nameof(ModelLabel));

    public void LoadTrigger(string text, IntPtr targetWindow, bool preserveSession = false)
    {
        if (disposed) return;
        CommitOutputEdit();
        CancelDebounce();
        CancelInFlightRun();
        Speak?.Cancel(silent: true);
        TargetWindow = targetWindow;
        lastEntry = null;
        lastLineageEntry = null;
        lastTranslatedSource = null;
        outputSource = null;
        outputContext = "";
        isPartialFailure = false;
        if (!preserveSession)
        {
            sessionModelOverride = null;
            userPickedTargetManually = false;
            if (!IsContextVisible && !HasContext)
            {
                autoPinnedForContext = false;
                SetPreviousContext(null);
            }
        }
        RestorePickedTarget();
        ruleBaseTargetIso = null;
        secretGuard.ClearCurrent();
        suppressAutoRetranslate = true;
        try
        {
            var prevSourceIso = SourceSelected?.Iso ?? "auto";
            var prevTargetIso = TargetSelected?.Iso ?? QuickTranslatePresets.ResolveDefaultTargetIso(settings);
            var triggerEntries = history?.SnapshotEntries() ?? [];
            SourceLanguages = LanguageCatalog.Build(triggerEntries, includeAuto: true, settings.FavoriteLanguages);
            TargetLanguages = LanguageCatalog.Build(triggerEntries, includeAuto: false, settings.FavoriteLanguages);
            OnPropertyChanged(nameof(SourceLanguages));
            OnPropertyChanged(nameof(TargetLanguages));
            var nextSourceIso = preserveSession ? prevSourceIso : "auto";
            var preserveTarget = preserveSession &&
                (userPickedTargetManually ||
                 (nextSourceIso != "auto" &&
                  !string.Equals(prevTargetIso, nextSourceIso, StringComparison.OrdinalIgnoreCase)));
            var nextTargetIso = preserveTarget
                ? prevTargetIso
                : QuickTranslatePresets.ResolveDefaultTargetIso(settings);
            SourceSelected = FindByIso(SourceLanguages, nextSourceIso) ?? SourceLanguages[0];
            TargetSelected = FindByIso(TargetLanguages, nextTargetIso) ?? TargetLanguages[0];
            lastSourceIso = SourceSelected.Iso;
            lastTargetIso = TargetSelected.Iso;
            if (!preserveSession)
            {
                SelectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, settings.QuickTranslatePresetId);
                Tier = settings.QuickTranslateTier;
                UseQuickModelOverride = settings.HasQuickTranslateModelOverride;
            }
            SourceText = text ?? "";
            IsSourceCollapsed = CanCollapseSource;
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        lastSecretConfigKey = ComputeSecretConfigKey();
        RefreshSecretDetection();
        NotifyTargetFavoriteState();
        OutputText = "";
        TranslitTarget = "";
        ClearInsights();
        RuleBadgeText = "";
        SetDetectedIso("");
        replaceableSource = SourceText.Trim();
        isSentReplyShown = false;
        Status = "";
        IsError = false;
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(IsOutputStale));
        NotifyInsertAvailability();
        RefreshTargetPreview();
        TriggerLoaded?.Invoke(this, EventArgs.Empty);

        if (IsSecretBlocked)
            Status = SecretPausedStatus;
        else if (!string.IsNullOrWhiteSpace(SourceText))
            RunTranslate();
        else
            SetStatusPrompt(StatusPromptKind.EnterText);
    }

    [RelayCommand]
    void TogglePinWindow()
    {
        autoPinnedForContext = false;
        IsPinned = !IsPinned;
    }

    [RelayCommand]
    void ToggleSourceCollapsed()
    {
        if (!CanCollapseSource)
        {
            IsSourceCollapsed = false;
            return;
        }
        IsSourceCollapsed = !IsSourceCollapsed;
    }

    public void ExpandSource()
    {
        if (IsSourceCollapsed)
            IsSourceCollapsed = false;
    }

    [RelayCommand]
    void OpenSettingsForError()
    {
        if (disposed || StatusSettingsTab is not { } tab) return;
        OpenSettingsRequested?.Invoke(tab);
        if (!IsPinned)
            CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void SelectPreset(QuickPresetChoice? choice)
    {
        if (choice is not null)
            SelectedPreset = choice;
    }

    [RelayCommand]
    void SelectQuickModelTier()
    {
        if (!HasQuickModelOverride) return;
        var hadSession = sessionModelOverride is not null;
        sessionModelOverride = null;
        var wasQuick = UseQuickModelOverride;
        UseQuickModelOverride = true;
        NotifyTierProperties();
        if (hadSession && wasQuick)
            HandleRouteChanged();
    }

    [RelayCommand] void SelectBasicTier() => SelectTier(QualityTier.Basic);
    [RelayCommand] void SelectStandardTier() => SelectTier(QualityTier.Standard);
    [RelayCommand] void SelectBestTier() => SelectTier(QualityTier.Best);

    void SelectTier(QualityTier value)
    {
        var hadSession = sessionModelOverride is not null;
        sessionModelOverride = null;
        var wasQuick = UseQuickModelOverride;
        var tierChanged = Tier != value;
        if (wasQuick && tierChanged)
        {
            suppressAutoRetranslate = true;
            try
            {
                UseQuickModelOverride = false;
            }
            finally
            {
                suppressAutoRetranslate = false;
            }
            Tier = value;
        }
        else if (wasQuick)
        {
            UseQuickModelOverride = false;
        }
        else if (tierChanged)
        {
            Tier = value;
        }
        else if (hadSession)
        {
            HandleRouteChanged();
        }
        // A toggle button writes IsChecked locally when clicked, so republish even if the tier did not change.
        NotifyTierProperties();
    }

    public void LoadModelMenu()
    {
        ModelChoices.Clear();
        if (!settings.HasProvider) return;

        var active = ActiveRoute;
        var multipleProviders = settings.Providers.Count > 1;
        var seen = new HashSet<(string Provider, string Model)>(
            EqualityComparer<(string, string)>.Create(
                (a, b) => ProviderConfig.SameName(a.Item1, b.Item1) && ProviderConfig.SameName(a.Item2, b.Item2),
                x => HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1 ?? ""),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2 ?? ""))));

        void AddIfValid(string provider, string? model)
        {
            var m = model?.Trim() ?? "";
            if (m.Length == 0) return;
            if (!seen.Add((provider, m))) return;
            var label = multipleProviders && provider.Length > 0 ? $"{provider} · {m}" : m;
            var isCurrent = ProviderConfig.SameName(provider, active.Provider) &&
                            ProviderConfig.SameName(m, active.Model);
            ModelChoices.Add(new QuickModelChoice(provider, m, label, isCurrent));
        }

        foreach (var p in settings.Providers)
        {
            var name = p.Name?.Trim() ?? "";
            AddIfValid(name, p.Model);
            foreach (var extra in ProviderRow.ParseIds(p.ExtraModels))
                AddIfValid(name, extra);
        }

        // Also include any configured tier or active models not listed in ExtraModels.
        AddIfValid(settings.QuickTranslateRoute(settings.QuickTranslateTier).Provider, settings.QuickTranslateRoute(settings.QuickTranslateTier).Model);
        AddIfValid(settings.Route(QualityTier.Basic).Provider, settings.Route(QualityTier.Basic).Model);
        AddIfValid(settings.Route(QualityTier.Standard).Provider, settings.Route(QualityTier.Standard).Model);
        AddIfValid(settings.Route(QualityTier.Best).Provider, settings.Route(QualityTier.Best).Model);
        AddIfValid(active.Provider, active.Model);
    }

    public void PickModel(QuickModelChoice? choice)
    {
        if (disposed || choice is null) return;
        var sameModel = ProviderConfig.SameName(choice.Provider, ActiveRoute.Provider) &&
            string.Equals(choice.Model, ActiveRoute.Model, StringComparison.OrdinalIgnoreCase);
        sessionModelOverride = settings.RouteFor(choice.Provider, choice.Model, sameModel ? ActiveRoute.Effort : null);
        CommitOutputEdit();
        lastEntry = null;
        NotifyTierProperties();
        LoadModelMenu();
        HandleRouteChanged();
    }

    [RelayCommand]
    void OpenQuickTranslateSettings()
    {
        if (disposed) return;
        OpenSettingsRequested?.Invoke(4);
        if (!IsPinned)
            CloseRequested?.Invoke(this, EventArgs.Empty);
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
        UiThread.PostOrRun(() =>
        {
            if (!disposed) ApplySettingsChanged();
        });
    }

    string? lastSecretConfigKey;

    string ComputeSecretConfigKey()
    {
        var opts = settings.BuildSecretGuardOptions();
        var allow = opts.Allowlist is { Count: > 0 } a ? string.Join(",", a) : "";
        var custom = opts.CustomPatterns is { Count: > 0 } c ? string.Join(",", c) : "";
        return $"{ActiveRoute.BaseUrl}|{settings.QuickTranslateProtectSecrets}|{opts.Level}|{settings.SkipSecretCheckForLocalProviders}|{allow}|{custom}";
    }

    void ApplySettingsChanged()
    {
        if (sessionModelOverride is { } currentOverride)
        {
            var stillExists = settings.Providers.Any(p => ProviderConfig.SameName(p.Name, currentOverride.Provider));
            sessionModelOverride = stillExists
                ? settings.RouteFor(currentOverride.Provider, currentOverride.Model, currentOverride.Effort)
                : null;
        }
        if (!settings.HasQuickTranslateModelOverride && UseQuickModelOverride)
        {
            suppressAutoRetranslate = true;
            try { UseQuickModelOverride = false; }
            finally { suppressAutoRetranslate = false; }
        }
        RefreshPresetChoices();
        OnPropertyChanged(nameof(ContextPlaceholder));
        var wasBlocked = IsSecretBlocked;
        var nextSecretKey = ComputeSecretConfigKey();
        var secretConfigChanged = lastSecretConfigKey is not null &&
                                  !string.Equals(lastSecretConfigKey, nextSecretKey, StringComparison.Ordinal);
        lastSecretConfigKey = nextSecretKey;
        RefreshSecretDetection(resetAllowed: secretConfigChanged);
        if (HasContext) PrepareReferenceText();
        NotifyTierProperties();
        Notify(nameof(IsTargetPinned), nameof(PinTargetIcon), nameof(PinTargetTip), nameof(SourcePlaceholder));
        RefreshTargetPreview();
        OnPropertyChanged(nameof(CanSpeak));
        SyncQuickInsightsGlossaryState();
        NotifyQuickInsightsCanExecute();

        if (IsSecretBlocked)
        {
            CancelDebounce();
            ClearInsights();
            CancelInFlightRun();
            Speak?.Cancel(silent: true);
            CommitOutputEdit();
            lastEntry = null;
            OutputText = "";
            TranslitTarget = "";
            lastTranslatedSource = null;
            isPartialFailure = false;
            OnPropertyChanged(nameof(IsOutputStale));
            Status = SecretPausedStatus;
            IsError = false;
        }
        else if (wasBlocked)
        {
            if (string.Equals(Status, SecretPausedStatus, StringComparison.Ordinal))
            {
                Status = "";
                IsError = false;
            }
            if (CanAutoRetranslateOnOptionChange)
                RunTranslate();
        }
    }

    internal Task WhenIdleAsync() => coordinator.UntilIdleAsync();

    void OnFavoriteLanguagesChanged()
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (!disposed) RefreshLanguageCatalogs();
        });
    }

    void RefreshLanguageCatalogs()
    {
        var prevSourceIso = SourceSelected?.Iso ?? "auto";
        var prevTargetIso = TargetSelected?.Iso ?? QuickTranslatePresets.ResolveDefaultTargetIso(settings);

        var catalogEntries = history?.SnapshotEntries() ?? [];
        SourceLanguages = LanguageCatalog.Build(catalogEntries, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(catalogEntries, includeAuto: false, settings.FavoriteLanguages);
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
            CancelInFlightRun();
            Status = Loc.T("VM_Quick_NothingToTranslate");
            IsError = false;
            return false;
        }
        if (secretGuard.MatchesSafeMask(text))
            return await MaskAndRestoreTranslateAsync();

        RefreshSecretDetection();
        lastSecretConfigKey = ComputeSecretConfigKey();
        if (IsSecretBlocked)
        {
            ClearInsights();
            CancelInFlightRun();
            Speak?.Cancel(silent: true);
            CommitOutputEdit();
            lastEntry = null;
            OutputText = "";
            TranslitTarget = "";
            lastTranslatedSource = null;
            isPartialFailure = false;
            OnPropertyChanged(nameof(IsOutputStale));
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
            formatSuccessStatus: outcome => DoneStatus(outcome, "VM_Quick_Done"));
    }

    static string DoneStatus(TranslationOutcome outcome, string doneKey)
    {
        if (outcome.Truncated) return Loc.T("VM_Quick_DoneTruncated", outcome.Elapsed.TotalSeconds);
        if (outcome.IsTooShort) return Loc.T("VM_Quick_TooShort");
        return Loc.T(doneKey, outcome.Elapsed.TotalSeconds);
    }

    internal bool HasExplicitSkipStatus { get; private set; }
    /// <summary>The last finished translation is much shorter than its source.</summary>
    internal bool IsOutputTooShort { get; private set; }
    internal bool SkipTransliteration { get; set; }

    async Task<bool> TranslateCoreAsync(
        string textToSend,
        string detectionText,
        bool saveToHistory,
        Func<string, string>? transformOutput,
        string runningStatus,
        Func<TranslationOutcome, string> formatSuccessStatus)
    {
        CancelDebounce();
        Speak?.Cancel(silent: true);
        if (!settings.HasProvider)
        {
            CancelInFlightRun();
            Status = Loc.T("VM_Quick_NoProviderConfigured");
            IsError = true;
            StatusSettingsTab = ProviderErrors.ProvidersTab;
            return false;
        }

        CommitOutputEdit();
        var lineageEntry = lastLineageEntry;
        var myRun = ++run;
        var sourceSnapshot = (SourceText ?? "").Trim();
        var contextSnapshot = ContextText;
        var hadContextSnapshot = HasContext;
        var contextIsoSnapshot = EffectiveContextIso;
        string? ResolveRunFallbackTarget(string detected, string currentTo) =>
            ResolveFallbackTargetForContext(detected, currentTo, hadContextSnapshot, contextIsoSnapshot);
        lastEntry = null;
        lastTranslatedSource = null;
        isPartialFailure = false;
        activeTranslateSource = sourceSnapshot;
        outputSource = sourceSnapshot;
        outputContext = contextSnapshot;
        if (clearedContextSource != sourceSnapshot)
        {
            clearedContextSource = null;
            OnPropertyChanged(nameof(ShowUndoContextInStatus));
        }
        HasExplicitSkipStatus = false;
        IsBusy = true;
        IsError = false;
        Status = runningStatus;
        OutputText = "";
        TranslitTarget = "";
        ClearInsights();
        RuleBadgeText = "";
        SetDetectedIso("");
        OnPropertyChanged(nameof(IsOutputStale));

        var startedRoute = ActiveRoute;
        var hasExplicitOverride = sessionModelOverride is not null || IsQuickModelTier;
        try
        {
            RestorePickedTarget();
            if (!userPickedTargetManually && ruleBaseTargetIso is not null)
                RestoreRuleBaseTarget();
            var initialTargetIso = TargetSelected?.Iso ?? "en";
            var skipMismatch = skipMismatchOnce;
            skipMismatchOnce = false;
            var preflight = TranslationRouteResolver.ResolvePreflight(
                settings,
                detectionText,
                SourceSelected?.Iso ?? "auto",
                initialTargetIso,
                isQuickTranslate: true,
                allowRouteRule: !userPickedTargetManually,
                skipMismatch: skipMismatch,
                rejectExplicitSameLanguageFirst: true,
                minLocalConfidence: MinLocalConfidence,
                canSelectTarget: iso => FindByIso(TargetLanguages, iso) is not null,
                resolveFallbackTarget: ResolveRunFallbackTarget,
                ownLanguages: OwnLanguages);

            var mismatchedFrom = preflight.MismatchedFrom;
            if (mismatchedFrom is not null)
            {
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
            }

            if (preflight.LocalDetectedIso is { } localIso)
                SetDetectedIso(localIso);

            if (preflight.SameLanguageIso is { } sameIso)
            {
                coordinator.Cancel();
                Status = preflight.WasDetectedSameLanguage
                    ? Loc.T("VM_Quick_AlreadyInLanguage", LanguageNames.Label(sameIso))
                    : Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(sameIso));
                HasExplicitSkipStatus = true;
                IsError = false;
                return false;
            }

            var from = preflight.From;
            var to = preflight.To;
            if (preflight.TargetChanged)
            {
                if (!userPickedTargetManually && ruleBaseTargetIso is null)
                    ruleBaseTargetIso = initialTargetIso;
                RememberPickedTarget(initialTargetIso, to, hadContextSnapshot, contextIsoSnapshot);
                if (preflight.ChangeKind == RouteTargetChangeKind.Ruled)
                    RuleBadgeText = Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(preflight.LocalDetectedIso!), LanguageNames.Label(to));
                else if (preflight.ChangeKind == RouteTargetChangeKind.FlippedToMismatch)
                    RuleBadgeText = Loc.T("Quick_TargetFlippedHint", LanguageNames.Label(to));
                else if (preflight.ChangeKind == RouteTargetChangeKind.FallbackSmartTarget)
                    RuleBadgeText = Loc.T("Quick_TargetFallbackHint", LanguageNames.Label(to));
                SetTargetSelection(to);
            }

            var routeOverride = hasExplicitOverride ? startedRoute : null;
            var options = SelectedPreset?.Options ?? PresetChoices[0].Options;
            if (PrepareReferenceText() is { Length: > 0 } referenceText)
                options = options.WithReferenceText(referenceText);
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
                onProgress: (current, total) =>
                {
                    if (myRun != run || disposed) return;
                    if (total > 1)
                    {
                        Status = Loc.T("VM_Translate_TranslatingChunk", current, total);
                        IsError = false;
                        ChunkProgressChanged?.Invoke(current, total);
                    }
                },
                resolveTarget: detectedIso =>
                {
                    if (myRun != run || disposed)
                        throw new OperationCanceledException();
                    var resolved = TranslationRouteResolver.ResolveTargetOrThrow(
                        settings,
                        detectedIso,
                        to,
                        mismatchedFrom,
                        isQuickTranslate: true,
                        allowRouteRule: !userPickedTargetManually,
                        canSelectTarget: iso => FindByIso(TargetLanguages, iso) is not null,
                        resolveFallbackTarget: ResolveRunFallbackTarget);
                    if (resolved.TargetChanged)
                    {
                        if (!userPickedTargetManually && ruleBaseTargetIso is null)
                            ruleBaseTargetIso = initialTargetIso;
                        RememberPickedTarget(initialTargetIso, resolved.Target, hadContextSnapshot, contextIsoSnapshot);
                        if (resolved.ChangeKind == RouteTargetChangeKind.Ruled)
                            RuleBadgeText = Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(detectedIso), LanguageNames.Label(resolved.Target));
                        else if (resolved.ChangeKind == RouteTargetChangeKind.FlippedToMismatch)
                            RuleBadgeText = Loc.T("Quick_TargetFlippedHint", LanguageNames.Label(resolved.Target));
                        else if (resolved.ChangeKind == RouteTargetChangeKind.FallbackSmartTarget)
                            RuleBadgeText = Loc.T("Quick_TargetFallbackHint", LanguageNames.Label(resolved.Target));
                        to = resolved.Target;
                        SetTargetSelection(to);
                    }
                    return resolved.Target;
                },
                optionsOverride: options,
                saveToHistory: saveToHistory,
                routeOverride: routeOverride,
                detectOnRouteOverride: hasExplicitOverride,
                lineage: lineageEntry);

            if (myRun != run || disposed) return false;
            lastEntry = saveToHistory ? outcome.Entry : null;
            if (saveToHistory) lastLineageEntry = outcome.Entry;
            lastTranslatedSource = sourceSnapshot;
            lastTranslatedContext = contextSnapshot;
            OutputText = transformOutput is not null ? transformOutput(outcome.Entry.Output) : outcome.Entry.Output;
            OnPropertyChanged(nameof(IsOutputStale));
            RefreshTargetPreview();
            Status = formatSuccessStatus(outcome);
            IsOutputTooShort = outcome.IsTooShort;
            IsError = false;
            if (!SkipTransliteration && settings.WantsTransliteration(textToSend) && saveToHistory && !string.IsNullOrWhiteSpace(OutputText))
            {
                var effectiveFrom = from == "auto" && detectedIso.Length > 0 ? detectedIso : from;
                _ = LoadTransliterationAsync(myRun, OutputText, effectiveFrom, to, lastEntry, startedRoute, hasExplicitOverride);
            }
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
        catch (ChunkTranslationException chunkEx)
        {
            if (myRun == run && !disposed)
            {
                if (saveToHistory && chunkEx.Entry is not null)
                    lastLineageEntry = chunkEx.Entry;
                if (!string.IsNullOrEmpty(chunkEx.PartialOutput))
                {
                    suppressQuickOutputEdit = true;
                    try
                    {
                        OutputText = transformOutput is not null
                            ? transformOutput(chunkEx.PartialOutput)
                            : chunkEx.PartialOutput;
                    }
                    finally
                    {
                        suppressQuickOutputEdit = false;
                    }
                }
                var inner = chunkEx.InnerException ?? chunkEx;
                var reason = ProviderErrors.StatusMessage(
                    inner, Loc.T("VM_Quick_TranslationFailed"), ProviderErrors.SafeUrl(() => startedRoute.BaseUrl));
                Status = Loc.T("VM_Translate_ChunkFailedIncomplete", chunkEx.FailedChunk, chunkEx.TotalChunks, reason);
                StatusDetail = inner.Message;
                StatusSettingsTab = ProviderErrors.SettingsTabFor(inner);
                IsError = true;
                isPartialFailure = true;
                OnPropertyChanged(nameof(IsOutputStale));
                NotifyQuickInsightsCanExecute();
            }
            return false;
        }
        catch (Exception ex)
        {
            if (myRun == run && !disposed)
            {
                Status = ProviderErrors.StatusMessage(ex, Loc.T("VM_Quick_TranslationFailed"),
                    ProviderErrors.SafeUrl(() => startedRoute.BaseUrl));
                StatusDetail = ex.Message;
                StatusSettingsTab = ProviderErrors.SettingsTabFor(ex);
                IsError = true;
            }
            return false;
        }
        finally
        {
            if (myRun == run && !disposed)
            {
                activeTranslateSource = null;
                IsBusy = false;
            }
        }
    }

    async Task LoadTransliterationAsync(int myRun, string output, string fromIso, string toIso, HistoryEntry? entry,
        ProviderRoute startedRoute, bool useRouteOverride)
    {
        try
        {
            await coordinator.TrackAsync(async () =>
            {
                var (_, translit) = await coordinator.TransliterationAsync(
                    source: "", output, fromIso, toIso, (usage, usedRoute) => BillQuickExtra(entry, usage, usedRoute),
                    routeOverride: startedRoute, useRouteOverride: useRouteOverride);
                if (myRun != run || disposed) return;
                if (!string.IsNullOrWhiteSpace(translit))
                {
                    TranslitTarget = translit;
                    history?.SaveTransliteration(entry, source: null, translit);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("transliteration in Quick Translate failed", ex);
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
        RefreshSecretDetection();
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

        CommitOutputEdit();
        lastEntry = null;
        SetDetectedIso("");
        suppressAutoRetranslate = true;
        try
        {
            SourceSelected = newSource;
            TargetSelected = newTarget;
            lastSourceIso = newSource.Iso;
            lastTargetIso = newTarget.Iso;
            userPickedTargetManually = true;
            ruleBaseTargetIso = null;
            pickedTargetIso = null;
            RuleBadgeText = "";
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        OnPropertyChanged(nameof(SourcePlaceholder));
        RefreshTargetPreview();

        skipMismatchOnce = true;
        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            CancelDebounce();
            ClearInsights();
            CancelInFlightRun();
            Speak?.Cancel(silent: true);
            OutputText = "";
            TranslitTarget = "";
            lastTranslatedSource = null;
            isPartialFailure = false;
            OnPropertyChanged(nameof(IsOutputStale));
            Status = SecretPausedStatus;
            IsError = false;
            return;
        }
        if (CanAutoRetranslateOnOptionChange)
            RunTranslate();
    }

    internal void PrepareFallbackPopup()
    {
        if (disposed) return;
        if (IsContextVisible && !IsPinned)
        {
            autoPinnedForContext = true;
            IsPinned = true;
        }
        replaceableSource = SourceText.Trim();
        IsSourceCollapsed = CanCollapseSource;
        MaybeStartFallbackTransliteration();
    }

    void MaybeStartFallbackTransliteration()
    {
        if (disposed || IsBusy || IsSecretBlocked || lastEntry is null) return;
        if (!string.IsNullOrWhiteSpace(TranslitTarget) || string.IsNullOrWhiteSpace(OutputText)) return;
        var trimmedSource = (SourceText ?? "").Trim();
        if (trimmedSource.Length == 0 || !settings.WantsTransliteration(trimmedSource)) return;
        var from = SourceSelected?.Iso ?? "auto";
        var effectiveFrom = from == "auto" && detectedIso.Length > 0 ? detectedIso : from;
        var to = TargetSelected?.Iso ?? lastTargetIso;
        var startedRoute = ActiveRoute;
        var hasExplicitOverride = sessionModelOverride is not null || IsQuickModelTier;
        _ = LoadTransliterationAsync(run, OutputText, effectiveFrom, to, lastEntry, startedRoute, hasExplicitOverride);
    }

    /// <summary>Copies the result of a headless PasteResult run that fell back to an already-pinned popup
    /// without firing a debounced re-translation or losing error/routing context.</summary>
    internal void ApplyFallbackFrom(QuickTranslateViewModel source, IntPtr targetWindow)
    {
        if (disposed) return;
        CommitOutputEdit();
        CancelDebounce();
        CancelInFlightRun();
        Speak?.Cancel(silent: true);

        lastEntry = null;
        secretGuard.ClearCurrent();
        suppressAutoRetranslate = true;
        try
        {
            sessionModelOverride = null;
            Tier = source.Tier;
            UseQuickModelOverride = source.UseQuickModelOverride;
            SelectedPreset = QuickTranslatePresets.ResolveChoice(PresetChoices, source.SelectedPreset?.Id);
            userPickedTargetManually = source.userPickedTargetManually;
            ruleBaseTargetIso = source.ruleBaseTargetIso;
            pickedTargetIso = source.pickedTargetIso;
            isPartialFailure = source.isPartialFailure;
            if (source.SourceSelected?.Iso is { } srcIso && FindByIso(SourceLanguages, srcIso) is { } srcItem)
            {
                SourceSelected = srcItem;
                lastSourceIso = srcItem.Iso;
            }
            if (source.TargetSelected?.Iso is { } tgtIso && FindByIso(TargetLanguages, tgtIso) is { } tgtItem)
            {
                TargetSelected = tgtItem;
                lastTargetIso = tgtItem.Iso;
            }

            outputSource = source.outputSource;
            outputContext = source.outputContext;
            SourceText = source.SourceText;
            replaceableSource = SourceText.Trim();
            IsSourceCollapsed = CanCollapseSource;
            suppressQuickOutputEdit = true;
            try { OutputText = source.OutputText; }
            finally { suppressQuickOutputEdit = false; }
            TranslitTarget = source.TranslitTarget;
            ClearInsights();
            RuleBadgeText = source.RuleBadgeText;
            SetDetectedIso(source.detectedIso);
            TargetWindow = targetWindow;
            lastEntry = source.lastEntry;
            lastLineageEntry = source.lastLineageEntry;
            lastTranslatedSource = !string.IsNullOrWhiteSpace(source.OutputText)
                ? (source.SourceText ?? "").Trim()
                : null;
            lastTranslatedContext = source.lastTranslatedContext;
            Status = source.Status;
            StatusDetail = source.StatusDetail;
            StatusSettingsTab = source.StatusSettingsTab;
            IsError = source.IsError;
            HasExplicitSkipStatus = source.HasExplicitSkipStatus;
        }
        finally
        {
            suppressAutoRetranslate = false;
        }

        lastSecretConfigKey = ComputeSecretConfigKey();
        RefreshSecretDetection();
        if (HasContext) PrepareReferenceText();
        if (IsSecretBlocked)
        {
            Status = SecretPausedStatus;
            IsError = false;
        }
        NotifyTierProperties();
        NotifyInsertAvailability();
        RefreshTargetPreview();
        OnPropertyChanged(nameof(IsOutputStale));
        TriggerLoaded?.Invoke(this, EventArgs.Empty);
        MaybeStartFallbackTransliteration();
    }

    [RelayCommand]
    void ClearSource()
    {
        if (disposed) return;
        CommitOutputEdit();
        CancelDebounce();
        CancelInFlightRun();
        Speak?.Cancel(silent: true);
        secretGuard.ClearCurrent();
        lastTranslatedSource = null;
        outputSource = null;
        outputContext = "";
        isPartialFailure = false;
        RestorePickedTarget();
        userPickedTargetManually = false;
        RestoreRuleBaseTarget();
        OnPropertyChanged(nameof(SourcePlaceholder));
        RefreshTargetPreview();
        SourceText = "";
        OutputText = "";
        TranslitTarget = "";
        ClearInsights();
        RuleBadgeText = "";
        IsSourceCollapsed = false;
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

        var masked = secretGuard.MaskInPlace(source);
        SourceText = masked;
        if (source.Trim() == replaceableSource)
            replaceableSource = masked.Trim(); // still the captured phrase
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
        if (secretGuard.CreateRoundTripSession(source) is not { } session)
        {
            if (secretGuard.ClearSafeMask())
            {
                RefreshSecretDetection();
                if (!IsSecretBlocked)
                    return await TranslateAsync();
            }
            return false;
        }

        if (session.Entries.Count == 0 || !session.HasTranslatableText)
        {
            Status = Loc.T("VM_Translate_OnlySecrets");
            IsError = false;
            return false;
        }

        var detectionText = SecretGuardViewModel.StripSecretPlaceholders(session.MaskedText);
        var ok = await TranslateCoreAsync(
            textToSend: session.MaskedText.Trim(),
            detectionText: detectionText.Length > 0 ? detectionText : session.MaskedText.Trim(),
            saveToHistory: false,
            transformOutput: session.Restore,
            runningStatus: Loc.T("VM_Translate_TranslatingSafely"),
            formatSuccessStatus: outcome => DoneStatus(outcome, "VM_Quick_DoneSafe"));

        if (ok && !disposed)
            secretGuard.MarkSafeMasked(source);
        return ok;
    }

    [RelayCommand]
    Task<bool> TranslateAnywayAsync()
    {
        if (disposed) return Task.FromResult(false);
        var trimmed = SourceText?.Trim() ?? "";
        if (trimmed.Length == 0) return Task.FromResult(false);
        secretGuard.AllowOnce(trimmed);
        RefreshSecretDetection();
        return TranslateAsync();
    }

    [RelayCommand]
    void CloseWindow() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    void Cancel()
    {
        var stopped = false;
        if (IsBusy) { coordinator.Cancel(); stopped = true; }
        if (IsContextTranslating) { CancelContextTranslation(); stopped = true; }
        if (InsightsBusy || ApplyInsightBusy) { CancelInsightsInFlight(); stopped = true; }
        if (Speak?.IsSpeaking == true) { Speak.Cancel(); stopped = true; }
        if (!stopped && InsightsVisible) { CloseInsights(); stopped = true; }
        if (!stopped) CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void Copy()
    {
        if (!CanCopy) return;
        CommitOutputEdit();
        CopyRequested?.Invoke(OutputText);
        if (IsPinned)
        {
            replaceableSource = SentSource ?? replaceableSource;
            ShowReplySent("VM_Quick_Copied");
        }
        else
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand(CanExecute = nameof(CanInsert))]
    async Task Insert()
    {
        if (!CanInsert || disposed) return;
        // A pinned popup stays open after the paste, so the second click of a double click would paste again.
        if (IsPinned && Stopwatch.GetElapsedTime(lastInsertedAt) < DoubleClickTime) return;
        CommitOutputEdit();
        var hwnd = TargetWindow;
        var text = OutputText;
        var pastedSource = SentSource ?? replaceableSource;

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
            catch (OperationCanceledException)
            {
                // A new trigger took over. It may already show its own status here, so only the paste status goes.
                if (Status == Loc.T("VM_Quick_Pasting"))
                    Status = "";
                return;
            }
            catch (Exception ex)
            {
                Log.Error("pasting the translation failed", ex);
                ok = false;
            }
            finally
            {
                IsInserting = false;
            }

            if (disposed) return;
            if (ok)
            {
                lastInsertedAt = Stopwatch.GetTimestamp();
                replaceableSource = pastedSource;
                if (IsPinned)
                {
                    ShowReplySent("Quick_ToastPasted");
                    UpdateReplyPrompt();
                }
                else
                {
                    CloseRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            else
            {
                Status = Loc.T("VM_Quick_PasteFailed");
                IsError = true;
                ActivateRequested?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        if (!IsPinned)
            CloseRequested?.Invoke(this, EventArgs.Empty);
        InsertRequested?.Invoke(hwnd, text);
    }

    [RelayCommand]
    void OpenInMain()
    {
        CommitOutputEdit();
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
        if (!IsPinned)
            CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (disposed) return;
        CommitOutputEdit();
        disposed = true;
        CancelDebounce();
        if (Speak is not null) Speak.PropertyChanged -= OnSpeakPropertyChanged;
        Speak?.Dispose();
        secretGuard.PropertyChanged -= OnSecretGuardPropertyChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (macOsPermissions is not null)
            macOsPermissions.SnapshotChanged -= OnMacOsPermissionsSnapshotChanged;
        settingsService.FavoriteLanguagesChanged -= OnFavoriteLanguagesChanged;
        settingsService.Saved -= OnSettingsSaved;
        if (IsContextTranslating) CancelContextTranslation();
        if (IsBusy || InsightsBusy || ApplyInsightBusy) coordinator.Cancel();
        if (ownsCoordinator) coordinator.Dispose();
    }
}
