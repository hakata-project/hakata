using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>The main window's state: language picks, the translation run, and the billing that joins them.
/// Everything around it lives in child view models: <see cref="Chrome"/>, <see cref="History"/>, <see cref="Presets"/>, <see cref="Usage"/>, <see cref="Dictation"/>, <see cref="Speak"/>.</summary>
public sealed partial class TranslateViewModel : Observable, IDisposable, IInsightCardModel
{
    readonly SettingsService settingsService;
    readonly History historyStore;
    readonly TranslationCoordinator coordinator;
    readonly StatusSink statusSink;
    int run;
    bool disposed;
    bool suppressOutputEdit;
    bool outputDirty;
    string? manualTargetForText;
    HistoryEntry? lastLineageEntry;
    HistoryDraft? activeDraft;
    string? inFlightSource;
    string inFlightFrom = "auto";
    string inFlightTo = "en";
    string inFlightLineageEntryId = "";
    string? inFlightRouteUrl;
    bool inFlightMayUseBasic;
    HistoryDraft? inFlightDraft;
    string? inFlightDraftSource;
    bool syncingLanguages;
    string lastSourceIso = "auto";
    string lastTargetIso = "en";
    /// <summary>The run whose result the panes currently show. History restore bumps it, so an in-flight
    /// run keeps going but stops repainting the panes; its result still lands in the history list.</summary>
    int shown;
    bool activeRunSavesToHistory;
    bool isPartialFailure;
    /// <summary>Why the shown result is stale: the source was edited, or a preset changed the options.</summary>
    string staleReasonKey = "VM_Translate_StaleSourceEdited";
    /// <summary>The trimmed source the shown output was produced from; editing back to it clears the stale flag.</summary>
    string? shownSource = "";
    /// <summary>The options and languages the shown output was produced with; reverting to them clears the stale flag.</summary>
    OptionsSnapshot shownOptions;
    LanguageSnapshot shownLanguages;
    string lastPresetContext = "";
    readonly SecretGuardViewModel secretGuard;

    AppSettings settings => settingsService.Settings;

    public List<LangItem> SourceLanguages { get; private set; }
    public List<LangItem> TargetLanguages { get; private set; }
    public HistoryViewModel History { get; }
    public PresetsViewModel Presets { get; }
    public UsageViewModel Usage { get; }
    public DictationViewModel Dictation { get; }
    public SpeakViewModel Speak { get; }
    public ChromeViewModel Chrome { get; }
    public ModelMenuViewModel ModelMenu { get; }

    /// <summary>Nothing can be sent without a provider, so the run button says so up front.</summary>
    public bool HasProvider => settings.HasProvider;

    // ---- header model switcher: lives in ModelMenu; these forwarders keep the tests and the
    // code-behind handlers compiling against the parent view model.
    public ObservableCollection<ModelChoice> ModelChoices => ModelMenu.ModelChoices;
    public string ModelMenuTitle => ModelMenu.ModelMenuTitle;
    public string ModelMenuStatus => ModelMenu.ModelMenuStatus;

    ProviderRoute ActiveRoute => ModelMenu.ActiveRoute;
    bool HasSessionModelOverride => ModelMenu.HasOverride;

    /// <summary>The model the main window will send (session override or active quality tier);
    /// without a provider it carries the first-run call to action instead.</summary>
    public string ModelName
    {
        get
        {
            if (!settings.HasProvider) return Loc.T("VM_Translate_NoProvider");
            return ActiveRoute.Model is { Length: > 0 } model ? model : Loc.T("VM_Translate_NoModel");
        }
    }

    [ObservableProperty] private string? sourceText;
    [ObservableProperty] private LangItem? sourceSelected;
    [ObservableProperty] private string? targetText;
    [ObservableProperty] private LangItem? targetSelected;
    [ObservableProperty] private string? inputText;
    [ObservableProperty] private string outputText = "";
    [ObservableProperty] private string status = "";
    /// <summary>The raw detail behind an error status (the mapped summary is the status itself).</summary>
    [ObservableProperty] private string? statusDetail;
    [ObservableProperty] private string charCount = "";
    [ObservableProperty] private string detected = "";
    [ObservableProperty] private string alternativesDescription = "";
    [ObservableProperty] private string insightsDescription = "";
    [ObservableProperty] private List<Alternative> alternatives = [];
    [ObservableProperty] private List<WordInsight> insights = [];
    [ObservableProperty] private bool alternativesVisible;
    [ObservableProperty] private bool alternativesFailed;
    [ObservableProperty] private bool insightsVisible;
    [ObservableProperty] private bool insightsFailed;
    /// <summary>Set while the user has to click which of several identical words to replace.</summary>
    [ObservableProperty] private InsightPick? insightPick;
    [ObservableProperty] private WordInsight? popoverInsight;
    [ObservableProperty] private bool popoverBusy;
    [ObservableProperty] private string popoverStatus = "";
    [ObservableProperty] private bool popoverFailed;
    /// <summary>Offers to underline words automatically, after the user has replaced one by hand.</summary>
    [ObservableProperty] private bool showAutoInsightsQuestion;
    [ObservableProperty] private string backTranslationText = "";
    [ObservableProperty] private string backTranslationDescription = "";
    [ObservableProperty] private bool backTranslationVisible;
    [ObservableProperty] private bool backTranslationFailed;
    [ObservableProperty] private bool showBackTranslationDiff = true;
    [ObservableProperty] private bool showAlternativesDiff;
    [ObservableProperty] private bool showVersionDiff;
    string detectedLang = "";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isExtraBusy;
    bool alternativesBusy;
    bool insightsBusy;
    bool autoInsightsBusy;
    bool backTranslationBusy;
    bool applyInsightBusy;
    bool hasFullInsightsScan;
    Alternative? activeApplyingAlt;
    int alternativesGen;
    int insightsGen;
    int autoInsightsGen;
    int backTranslationGen;
    int applyInsightGen;
    /// <summary>All requests for alternatives and insights in flight, also those of entries that are not shown now.</summary>
    readonly List<ExtraRequest> runningRequests = [];

    /// <summary>A request about the translation of <see cref="Entry"/>. It goes on while the panes show another entry.</summary>
    sealed class ExtraRequest(HistoryEntry? entry, bool isForInsights, bool isQuiet, int gen) : IDisposable
    {
        readonly CancellationTokenSource cts = new();
        public CancellationToken Token => cts.Token;
        public HistoryEntry? Entry { get; } = entry;
        public bool IsForInsights { get; } = isForInsights;
        /// <summary>The panes follow this request while it equals the generation counter.</summary>
        public int Gen = gen;
        /// <summary>The automatic scan. It has a generation counter of its own, so asking about one word does not end it.</summary>
        public bool IsQuiet = isQuiet;
        /// <summary>The word card that asked has been closed by a change of the text or entry; another one may be open now.</summary>
        public bool IsCardClosed;
        public bool Dismissed;

        public void Cancel() => Cts.SafeCancel(cts);
        public void Dispose() => cts.Dispose();
    }
    bool showingStaleStatus;
    bool isTranslationError;
    [ObservableProperty] private bool isError;
    /// <summary>The Settings tab that fixes the current error status, when one applies - makes the
    /// main-window status line a link that opens Settings on that tab.</summary>
    [ObservableProperty] private int? statusSettingsTab;

    /// <summary>True when an error should be styled/shown as an error on the status line (never while stale text owns it).</summary>
    public bool ShowStatusError => IsError && !ShowStaleStatus;

    /// <summary>The status line is clickable only for an error that names a settings fix.</summary>
    public bool HasStatusSettingsTab => ShowStatusError && StatusSettingsTab is not null;

    /// <summary>Retry is offered only for retryable translation failures when a provider is configured.</summary>
    public bool CanRetry => ShowStatusError && isTranslationError && HasProvider && NotBusy && !string.IsNullOrWhiteSpace(InputText);

    partial void OnIsErrorChanged(bool value)
    {
        if (value) showingStaleStatus = false;
        NotifyStatusPresentation();
        OnPropertyChanged(nameof(CanRetry));
    }

    partial void OnStatusSettingsTabChanged(int? value) => OnPropertyChanged(nameof(HasStatusSettingsTab));
    [ObservableProperty] private bool isStale;
    [ObservableProperty] private string languageHint = "";
    [ObservableProperty] private bool languageHintIsWarn;
    [ObservableProperty] private string translitSource = "";
    [ObservableProperty] private string translitTarget = "";

    public bool HasSecretWarning => secretGuard.HasSecretWarning;
    public string SecretWarningText => secretGuard.SecretWarningText;
    public bool IsSecretBlocked => secretGuard.IsSecretBlocked;
    public bool CanMaskSecret => secretGuard.CanMaskSecret;

    public TranslateViewModel(SettingsService settingsService, History history, TranslationCoordinator coordinator,
        ISpeechProvider speechProvider, IModelCatalog modelCatalog, IAudioRecorder recorder, ISpeechPlayer player,
        IThemeApplier? themeApplier = null, IMacOsPermissionService? macOsPermissions = null)
    {
        this.settingsService = settingsService;
        this.historyStore = history;
        this.coordinator = coordinator;
        secretGuard = new SecretGuardViewModel(settings);
        secretGuard.PropertyChanged += OnSecretGuardPropertyChanged;
        statusSink = new(message => Status = message, error => IsError = error,
            detail => StatusDetail = detail, tab => StatusSettingsTab = tab,
            isError: () => IsError);

        var initialHistory = history.SnapshotEntries();
        SourceLanguages = LanguageCatalog.Build(initialHistory, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(initialHistory, includeAuto: false, settings.FavoriteLanguages);
        settingsService.FavoriteLanguagesChanged += OnFavoriteLanguagesChanged;
        settingsService.Saved += OnSettingsSaved;
        History = new HistoryViewModel(history, message => Status = message, Restore, CopyTextAsync, RestoreDraft);
        history.IsInUse = entry => ReferenceEquals(entry, History.Current) || runningRequests.Exists(r => ReferenceEquals(r.Entry, entry));
        History.PropertyChanged += OnHistoryPropertyChanged;
        // a store that could not be read is reported once, not silently replaced
        var recoveryNotices = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(history.RecoveryNotice))
            recoveryNotices.Add(history.RecoveryNotice);
        if (!string.IsNullOrWhiteSpace(settings.RecoveryNotice) &&
            !string.Equals(history.RecoveryNotice, settings.RecoveryNotice, StringComparison.Ordinal))
            recoveryNotices.Add(settings.RecoveryNotice);
        if (recoveryNotices.Count > 0)
        {
            Status = string.Join("\n", recoveryNotices);
            IsError = true;
        }

        sourceText = LanguageNames.Label(settings.SourceLang);
        targetText = LanguageNames.Label(settings.TargetLang);
        sourceSelected = SourceLanguages.Find(l => string.Equals(l.Iso, settings.SourceLang, StringComparison.OrdinalIgnoreCase));
        targetSelected = TargetLanguages.Find(l => string.Equals(l.Iso, settings.TargetLang, StringComparison.OrdinalIgnoreCase));
        lastSourceIso = settings.SourceLang;
        lastTargetIso = settings.TargetLang;
        Chrome = new ChromeViewModel(
            settingsService,
            m => Status = m,
            () => RefreshProviderLabel(),
            themeApplier,
            isOverridden: () => ModelMenu?.HasOverride == true,
            onTierSelected: () =>
            {
                if (ModelMenu?.ClearOverride() == true)
                {
                    MarkOptionsChanged();
                    RefreshSecretDetection(resetAllowed: true);
                }
            });
        charCount = CountLabel(0);
        Presets = new(settingsService,
            () => { Chrome.RefreshOptions(); MarkOptionsChanged(); NotifyOptionsStateChanged(); },
            m => Status = m);
        lastPresetContext = Presets.Context ?? "";
        Presets.PropertyChanged += OnPresetsPropertyChanged;
        Chrome.OptionsEdited += OnChromeOptionsEdited;
        Chrome.PropertyChanged += OnChromePropertyChanged;
        ModelMenu = new(settingsService, () => Chrome.Tier, m => Status = m, () => RefreshProviderLabel());
        Usage = new(settingsService, modelCatalog, () => ActiveRoute);
        Dictation = new(recorder, speechProvider, coordinator, settings, statusSink, AppendToInput, AddCost, macOsPermissions);
        Dictation.PropertyChanged += OnDictationPropertyChanged;
        Speak = new(speechProvider, settings, player, history, () => History.Current, () => OutputText,
            statusSink, AddCost, coordinator, isQuickTranslate: false);
        Speak.PropertyChanged += OnSpeakPropertyChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
    }

    void OnSettingsSaved()
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (disposed) return;
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanExportSound));
            SyncInsightsGlossaryState();
            if (settings.AutoInsights) ShowAutoInsightsQuestion = false;
        });
    }

    bool offersAutoInsightsOnClose;

    /// <summary>Waits until the card is closed: the question moves the text, and with it the word under the mouse.</summary>
    void OfferAutoInsights()
    {
        if (IsPopoverOpen) offersAutoInsightsOnClose = true;
        else AskAboutAutoInsightsOnce();
    }

    void AskAboutAutoInsightsOnce()
    {
        offersAutoInsightsOnClose = false;
        if (settings.AutoInsights || settings.AutoInsightsAsked || !settings.HasProvider) return;
        ShowAutoInsightsQuestion = true;
    }

    [RelayCommand]
    void EnableAutoInsights() => AnswerAutoInsightsQuestion(isYes: true);

    [RelayCommand]
    void DeclineAutoInsights() => AnswerAutoInsightsQuestion(isYes: false);

    void AnswerAutoInsightsQuestion(bool isYes)
    {
        settingsService.TryMutate(s =>
        {
            s.AutoInsightsAsked = true;
            if (isYes) s.AutoInsights = true;
        }, Loc.T("VM_Translate_SettingsSaveFailed"), m => Status = m);
        ShowAutoInsightsQuestion = false;
    }

    void ClearActiveApplyingAlt()
    {
        if (activeApplyingAlt is { } alt)
        {
            alt.IsApplying = false;
            activeApplyingAlt = null;
        }
    }

    void OnLanguageChanged()
    {
        if (disposed) return;
        CharCount = CountLabel(InputText?.Length ?? 0);
        SetDetectedLang(detectedLang);
        if (SourceSelected is { Iso: "auto" })
        {
            syncingLanguages = true;
            try { SourceText = LanguageNames.Label("auto"); }
            finally { syncingLanguages = false; }
        }
        if (HasSecretWarning)
            RefreshSecretDetection();
        Notify(nameof(ModelName), nameof(ModelMenuTitle), nameof(ModelMenuStatus),
            nameof(OptionsSummaryTip), nameof(StatusDisplay), nameof(StatusTip),
            nameof(ActiveGlossaryLabel), nameof(SourceFavoriteTip), nameof(TargetFavoriteTip),
            nameof(AlternativesTip), nameof(MoreAlternativesTip), nameof(InsightsTip),
            nameof(InsightsOverviewHeader), nameof(AllInsightsLinkLabel));
    }

    public TranslateViewModel(SettingsService settingsService, History history, TranslationCoordinator coordinator,
        OpenAiCompatibleProvider provider, IAudioRecorder recorder, ISpeechPlayer player)
        : this(settingsService, history, coordinator, provider, provider, recorder, player)
    {
    }

    /// <summary>Dictation extends what is already typed instead of throwing it away.</summary>
    void AppendToInput(string text)
    {
        var existing = InputText?.TrimEnd() ?? "";
        InputText = existing.Length > 0 ? existing + " " + text : text;
    }

    void OnChromeOptionsEdited()
    {
        Presets.NoteOptionsEdited();
        MarkOptionsChanged();
        NotifyOptionsStateChanged();
    }

    void OnChromePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChromeViewModel.Tier))
        {
            MarkOptionsChanged();
            RefreshSecretDetection(resetAllowed: true);
        }
        else if (e.PropertyName == nameof(ChromeViewModel.OptionsVisible))
        {
            OnPropertyChanged(nameof(ShowActiveOptionsBadge));
        }
    }

    void OnPresetsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PresetsViewModel.Context))
        {
            var currentContext = Presets.Context ?? "";
            if (!string.Equals(currentContext, lastPresetContext, StringComparison.Ordinal))
            {
                lastPresetContext = currentContext;
                MarkOptionsChanged();
            }
        }

        if (e.PropertyName is nameof(PresetsViewModel.Context)
            or nameof(PresetsViewModel.SelectedPreset)
            or nameof(PresetsViewModel.HasPreset)
            or nameof(PresetsViewModel.IsModified)
            or null or "")
            NotifyOptionsStateChanged();
    }

    void OnSecretGuardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            Notify(nameof(HasSecretWarning), nameof(SecretWarningText), nameof(IsSecretBlocked), nameof(CanMaskSecret),
                nameof(CanSpeak), nameof(CanExportSound));
            return;
        }
        OnPropertyChanged(e.PropertyName);
        if (e.PropertyName == nameof(IsSecretBlocked))
        {
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanExportSound));
        }
    }

    void OnDictationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DictationViewModel.IsTranscribing))
        {
            OnPropertyChanged(nameof(ShowProgress));
            OnPropertyChanged(nameof(ShowFooterProgress));
        }
    }

    void OnSpeakPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpeakViewModel.IsSpeaking))
        {
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanExportSound));
        }
        else if (e.PropertyName == nameof(SpeakViewModel.IsFetching))
        {
            OnPropertyChanged(nameof(ShowProgress));
            OnPropertyChanged(nameof(ShowFooterProgress));
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanExportSound));
        }
        else if (e.PropertyName == nameof(SpeakViewModel.IsExporting))
        {
            OnPropertyChanged(nameof(ShowProgress));
            OnPropertyChanged(nameof(ShowFooterProgress));
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanExportSound));
        }
    }

    public void RefreshProviderLabel(bool showStaleStatus = false)
    {
        ModelMenu?.ReconcileAfterSettingsSaved();
        Chrome?.NotifyTierSelection();
        OnPropertyChanged(nameof(HasProvider)); // a provider added in Settings unblocks the run button
        OnPropertyChanged(nameof(ModelName));
        OnPropertyChanged(nameof(IsLongInput));
        OnPropertyChanged(nameof(CanRunSecretAction));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(AlternativesTip));
        OnPropertyChanged(nameof(MoreAlternativesTip));
        OnPropertyChanged(nameof(InsightsTip));
        SyncInsightsGlossaryState();
        NotifySecretCommandsCanExecuteChanged();
        Usage?.RefreshForRoute();
        MarkOptionsChanged(showStatus: showStaleStatus);
    }

    /// <summary>Rebuilds the model menu across all configured providers (see <see cref="ModelMenu"/>).</summary>
    public Task LoadModelMenuAsync() => ModelMenu.LoadModelMenuAsync();

    /// <summary>Temporarily overrides the provider and model for the current session (see <see cref="ModelMenu"/>).</summary>
    public void PickModel(ModelChoice? choice)
    {
        ModelMenu.PickModel(choice);
        MarkOptionsChanged(showStatus: false);
        RefreshSecretDetection(resetAllowed: true);
    }

    /// <summary>Temporarily overrides the model on the active provider for the current session (see <see cref="ModelMenu"/>).</summary>
    public void PickModel(string? id)
    {
        ModelMenu.PickModel(id);
        MarkOptionsChanged(showStatus: false);
        RefreshSecretDetection(resetAllowed: true);
    }

    // ---- input / output chrome -------------------------------------------

    /// <summary>Count of non-default translation options currently active (tone, audience, and context).</summary>
    public int ActiveOptionsCount
    {
        get
        {
            var o = settings.Options;
            var count = 0;
            if (o.Formality != Formality.Default) count++;
            if (o.Complexity != Complexity.Standard) count++;
            if (o.Style != Style.Natural) count++;
            if (o.SpeakerGender != Gender.Unknown) count++;
            if (o.AddresseeGender != Gender.Unknown) count++;
            if (!string.IsNullOrWhiteSpace(Presets.Context)) count++;
            return count;
        }
    }

    public bool HasActiveOptions => ActiveOptionsCount > 0;
    public bool ShowActiveOptionsBadge => HasActiveOptions && !Chrome.OptionsVisible;
    public string ActiveOptionsBadgeText => ActiveOptionsCount.ToString();
    public bool CanResetOptions => HasActiveOptions || Presets.HasPreset || Presets.HasContext;

    public string OptionsSummaryTip
    {
        get
        {
            if (!HasActiveOptions)
                return Loc.T("VM_Translate_OptionsSummaryDefault");

            var parts = new List<string>(6);
            var o = settings.Options;
            if (o.Formality != Formality.Default) parts.Add(Loc.T("VM_Translate_OptionFormality", OptionLabel(o.Formality)));
            if (o.Complexity != Complexity.Standard) parts.Add(Loc.T("VM_Translate_OptionComplexity", OptionLabel(o.Complexity)));
            if (o.Style != Style.Natural) parts.Add(Loc.T("VM_Translate_OptionStyle", OptionLabel(o.Style)));
            if (o.SpeakerGender != Gender.Unknown) parts.Add(Loc.T("VM_Translate_OptionSpeaker", OptionLabel(o.SpeakerGender)));
            if (o.AddresseeGender != Gender.Unknown) parts.Add(Loc.T("VM_Translate_OptionAddressee", OptionLabel(o.AddresseeGender)));
            if (!string.IsNullOrWhiteSpace(Presets.Context)) parts.Add(Loc.T("VM_Translate_OptionContextSet"));
            return Loc.T("VM_Translate_OptionsSummaryActive", string.Join(" · ", parts));
        }
    }

    static string OptionLabel(Formality value) => value switch
    {
        Formality.Formal => Loc.T("VM_Option_Formality_Formal"),
        Formality.Informal => Loc.T("VM_Option_Formality_Informal"),
        _ => Loc.T("VM_Option_Formality_Default"),
    };

    static string OptionLabel(Complexity value) => value switch
    {
        Complexity.Simple => Loc.T("VM_Option_Complexity_Simple"),
        Complexity.Complex => Loc.T("VM_Option_Complexity_Complex"),
        _ => Loc.T("VM_Option_Complexity_Standard"),
    };

    static string OptionLabel(Style value) => value switch
    {
        Style.Literal => Loc.T("VM_Option_Style_Literal"),
        Style.Creative => Loc.T("VM_Option_Style_Creative"),
        _ => Loc.T("VM_Option_Style_Natural"),
    };

    static string OptionLabel(Gender value) => value switch
    {
        Gender.Male => Loc.T("VM_Option_Gender_Male"),
        Gender.Female => Loc.T("VM_Option_Gender_Female"),
        _ => Loc.T("VM_Option_Gender_Unknown"),
    };

    [RelayCommand(CanExecute = nameof(CanResetOptions))]
    void ResetOptions()
    {
        if (!CanResetOptions) return;

        var changed = false;
        if (Presets.HasPreset)
        {
            Presets.ClearPresetCommand.Execute(null);
            changed = true;
        }
        if (Presets.HasContext)
        {
            Presets.Context = "";
            changed = true;
        }
        if (Chrome.ResetOptions())
            changed = true;

        if (!changed) return;
        Presets.NoteOptionsEdited();
        MarkOptionsChanged();
        NotifyOptionsStateChanged();
    }

    void NotifyOptionsStateChanged()
    {
        OnPropertyChanged(nameof(ActiveOptionsCount));
        OnPropertyChanged(nameof(HasActiveOptions));
        OnPropertyChanged(nameof(ShowActiveOptionsBadge));
        OnPropertyChanged(nameof(ActiveOptionsBadgeText));
        OnPropertyChanged(nameof(OptionsSummaryTip));
        OnPropertyChanged(nameof(CanResetOptions));
        ResetOptionsCommand.NotifyCanExecuteChanged();
    }

    public bool InputHintVisible => string.IsNullOrEmpty(InputText);
    public bool OutputHintVisible => string.IsNullOrEmpty(OutputText);
    public bool HasOutput => OutputText.Length > 0;
    public bool CanRevertOutput =>
        !IsStreamingToShown && History.Current is { OriginalOutput.Length: > 0 } current && OutputText != current.OriginalOutput;
    public bool VersionDiffVisible => ShowVersionDiff && CanRevertOutput;
    public string OriginalOutputText => History.Current?.OriginalOutput ?? "";
    public bool HasDetected => Detected.Length > 0;
    public bool HasLanguageHint => LanguageHint.Length > 0;
    public bool NotBusy => !IsBusy;
    public bool IsStreamingToShown => IsBusy && shown == run;
    public bool ShowProgress => IsBusy || IsExtraBusy || Speak.IsExporting || Speak.IsFetching || Dictation.IsTranscribing;
    /// <summary>Hides the main footer progress bar while the anchored nuance popover displays its own.</summary>
    public bool ShowFooterProgress => ShowProgress && !PopoverBusy;
    public bool ShowStaleBanner => IsStale && NotBusy;
    public bool ShowStaleStatus => IsStale && !IsBusy && !IsError && showingStaleStatus;
    public bool CanRunSecretAction => HasProvider && NotBusy;

    /// <summary>The status line, showing the stale hint when stale and not superseded by an error or newer status.</summary>
    public string StatusDisplay => ShowStaleStatus ? Loc.T("VM_Translate_StaleStatus", Loc.T(staleReasonKey)) : Status;

    /// <summary>The status line's tooltip: the raw provider detail when the line itself is a mapped summary.</summary>
    public string StatusTip => ShowStaleStatus ? StatusDisplay : (StatusDetail ?? Status);

    void NotifyStatusPresentation()
    {
        OnPropertyChanged(nameof(ShowStaleStatus));
        OnPropertyChanged(nameof(ShowStatusError));
        OnPropertyChanged(nameof(HasStatusSettingsTab));
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(StatusTip));
    }

    readonly record struct OptionsSnapshot(
        QualityTier Tier,
        string Provider,
        string Model,
        Formality Formality,
        Complexity Complexity,
        Style Style,
        Gender Speaker,
        Gender Addressee,
        string Context);

    readonly record struct LanguageSnapshot(string Source, string Target);

    OptionsSnapshot CurrentOptionsSnapshot()
    {
        var o = settings.Options;
        var route = ActiveRoute;
        return new(
            Chrome.Tier,
            route.Provider,
            route.Model,
            o.Formality,
            o.Complexity,
            o.Style,
            o.SpeakerGender,
            o.AddresseeGender,
            o.ActiveContext.Trim());
    }

    LanguageSnapshot CurrentLanguageSnapshot() => new(
        LanguageKey(SourceSelected, SourceText, SourceLanguages, "auto"),
        LanguageKey(TargetSelected, TargetText, TargetLanguages, settings.TargetLang));

    static string LanguageKey(LangItem? selected, string? text, IReadOnlyList<LangItem> items, string fallback)
    {
        if (selected is not null) return selected.Iso.ToLowerInvariant();
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return fallback.ToLowerInvariant();
        return (LanguageCatalog.Find(items, trimmed)?.Iso ?? trimmed).ToLowerInvariant();
    }

    /// <summary>Options or languages changed: the shown result no longer reflects them until a re-run.</summary>
    void MarkOptionsChanged(bool showStatus = true) => UpdateStaleState("VM_Translate_StaleOptionsChanged", showStatus);

    void UpdateStaleState(string preferredReasonKey, bool showStatus = true)
    {
        var sourceChanged = (InputText?.Trim() ?? "") != shownSource;
        var optionsChanged = CurrentOptionsSnapshot() != shownOptions;
        var languagesChanged = CurrentLanguageSnapshot() != shownLanguages;
        var stale = OutputText.Trim().Length > 0 && (sourceChanged || optionsChanged || languagesChanged);

        if (stale)
        {
            staleReasonKey = preferredReasonKey switch
            {
                "VM_Translate_StaleSourceEdited" when sourceChanged => preferredReasonKey,
                "VM_Translate_StaleLanguagesChanged" when languagesChanged => preferredReasonKey,
                "VM_Translate_StaleOptionsChanged" when optionsChanged => preferredReasonKey,
                _ when sourceChanged => "VM_Translate_StaleSourceEdited",
                _ when languagesChanged => "VM_Translate_StaleLanguagesChanged",
                _ => "VM_Translate_StaleOptionsChanged",
            };
            if (showStatus && !IsError && !Dictation.IsRecording && !Dictation.IsTranscribing)
            {
                if (copiedStatusText is not null && string.Equals(Status, copiedStatusText, StringComparison.Ordinal))
                {
                    Cts.CancelAndDispose(ref copyStatusCts);
                    copiedStatusText = null;
                    Status = isErrorBeforeCopy ? "" : statusBeforeCopy;
                }
                showingStaleStatus = true;
            }
        }
        else
        {
            showingStaleStatus = false;
        }

        IsStale = stale;
        NotifyStatusPresentation();
    }

    bool HasSoundRoute => !string.IsNullOrWhiteSpace(settings.SoundUrl) || !string.IsNullOrWhiteSpace(settings.SoundRoute.BaseUrl);

    /// <summary>Alternatives, insights, and back-translation need a finished, non-stale translation with no extra in flight.</summary>
    public bool ExtrasEnabled => !IsBusy && !IsExtraBusy && !IsStale && !isPartialFailure && OutputText.Trim().Length > 0;

    public bool CanExportSound => ExtrasEnabled && !IsSecretBlocked && !Speak.IsExporting && !Speak.IsFetching && !Speak.IsSpeaking && HasSoundRoute;

    public string InsightsTip
    {
        get
        {
            if (!InsightsVisible && !IsStale && Insights.Count > 0)
            {
                var edited = AppliedInsightsCount;
                return edited > 0
                    ? Loc.T("Workspace_InsightsTipReadyEdited", Insights.Count, edited)
                    : Loc.T("Workspace_InsightsTipReady", Insights.Count);
            }
            return Loc.T("Workspace_InsightsTipShortcut");
        }
    }

    public string InsightsOverviewHeader
    {
        get
        {
            if (Insights.Count == 0) return Loc.T("Workspace_InsightsOverviewTitle");
            var edited = AppliedInsightsCount;
            return edited > 0
                ? Loc.T("Workspace_InsightsOverviewTitleEdited", Insights.Count, edited)
                : Loc.T("Workspace_InsightsOverviewTitleCount", Insights.Count);
        }
    }

    public int AppliedInsightsCount
    {
        get
        {
            if (IsStale || Insights.Count == 0) return 0;
            var count = 0;
            foreach (var item in Insights)
                if (item is { CanRevertWord: true }) count++;
            return count;
        }
    }
    public bool HasAppliedInsightEdits => AppliedInsightsCount > 0;
    public bool HasCachedInsightsIndicator => !InsightsVisible && !IsStale && Insights.Count > 0;
    public bool HasMultipleInsights => Insights.Count > 1;
    public string AllInsightsLinkLabel => Loc.T("Workspace_AllNuancesCount", Insights.Count);

    public void SelectPopoverInsight(WordInsight insight)
    {
        PopoverInsight = insight;
        PopoverBusy = false;
        PopoverFailed = false;
        PopoverStatus = "";
        SyncInsightsGlossaryState();
    }

    public void NotifyInsightIndicatorsChanged()
    {
        OnPropertyChanged(nameof(AppliedInsightsCount));
        OnPropertyChanged(nameof(HasAppliedInsightEdits));
        OnPropertyChanged(nameof(HasCachedInsightsIndicator));
        OnPropertyChanged(nameof(InsightsTip));
        OnPropertyChanged(nameof(InsightsOverviewHeader));
        OnPropertyChanged(nameof(HasMultipleInsights));
        OnPropertyChanged(nameof(AllInsightsLinkLabel));
    }

    partial void OnInsightsChanged(List<WordInsight> value)
    {
        InsightPick = null;
        foreach (var insight in value)
            if (insight is not null) InsightTracker.Refresh(insight, OutputText);
        NotifyInsightIndicatorsChanged();
    }

    partial void OnInsightsVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(HasCachedInsightsIndicator));
        OnPropertyChanged(nameof(InsightsTip));
    }

    public bool HasPopoverInsight => PopoverInsight is not null;
    public bool HasPopoverStatus => !string.IsNullOrEmpty(PopoverStatus);
    bool isPopoverOpen;
    public bool IsPopoverOpen
    {
        get => isPopoverOpen;
        set
        {
            if (SetProperty(ref isPopoverOpen, value) && !value && offersAutoInsightsOnClose) AskAboutAutoInsightsOnce();
        }
    }
    partial void OnPopoverInsightChanged(WordInsight? value) => OnPropertyChanged(nameof(HasPopoverInsight));
    partial void OnPopoverStatusChanged(string value) => OnPropertyChanged(nameof(HasPopoverStatus));
    partial void OnPopoverBusyChanged(bool value) => OnPropertyChanged(nameof(ShowFooterProgress));

    public bool CanApplyAlternative => !IsStale && !IsStreamingToShown;

    public bool CanApplyInsight => !IsBusy && !IsExtraBusy && !IsStale && !isPartialFailure && OutputText.Trim().Length > 0;
    public bool CanShowInsights => !IsBusy && !IsStale && HasOutput;
    public bool CanAskMoreVariants => ExtrasEnabled;

    /// <summary>Speaking needs a current translation, except an active playback can always be stopped
    /// even if the user started editing the source in the meantime.</summary>
    public bool CanSpeak => Speak.IsSpeaking ||
        (!IsBusy && !IsStale && !isPartialFailure && !IsSecretBlocked &&
         !string.IsNullOrWhiteSpace(OutputText) && !Speak.IsExporting && HasSoundRoute);

    /// <summary>Long inputs are automatically split into chunks with context preserved across parts.</summary>
    public bool IsLongInput =>
        settings.ChunkThresholdFor(ActiveRoute) is > 0 and var threshold && (InputText?.Length ?? 0) > threshold;

    partial void OnInputTextChanged(string? value)
    {
        CharCount = CountLabel(value?.Length ?? 0);
        OnPropertyChanged(nameof(InputHintVisible));
        OnPropertyChanged(nameof(IsLongInput));
        LanguageHint = ""; // the previous run's hint no longer describes this text
        LanguageHintIsWarn = false;
        SetDetectedLang("");
        // an edit leaves the shown result stale until the next run replaces it - unless the edit
        // returns the input (and options/languages) to what the shown output was produced from
        UpdateStaleState("VM_Translate_StaleSourceEdited");
        OnPropertyChanged(nameof(CanRetry));
        secretGuard.ClearSafeMaskIfChanged(value);
        RefreshSecretDetection();
    }

    partial void OnIsStaleChanged(bool value)
    {
        if (!value) showingStaleStatus = false;
        InsightPick = null;
        OnPropertyChanged(nameof(ShowStaleBanner));
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanAskMoreVariants));
        OnPropertyChanged(nameof(CanShowInsights));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        OnPropertyChanged(nameof(CanApplyAlternative));
        OnPropertyChanged(nameof(CanSpeak));
        NotifyInsightIndicatorsChanged();
        NotifyStatusPresentation();
        NotifyExtrasCanExecuteChanged();
        NotifyRevertState(includeOriginal: false);
    }

    partial void OnStatusChanged(string value)
    {
        if (copiedStatusText is not null && !string.Equals(value, copiedStatusText, StringComparison.Ordinal))
        {
            copiedStatusText = null;
            Cts.CancelAndDispose(ref copyStatusCts);
        }
        showingStaleStatus = string.IsNullOrEmpty(value) && IsStale && !Dictation.IsRecording && !Dictation.IsTranscribing;
        isTranslationError = false;
        IsError = false; // every new status starts non-error; an error sets it right after
        StatusDetail = null; // every new status carries its own tooltip; an error sets the raw one right after
        StatusSettingsTab = null; // and its own fix target; an error sets right after
        NotifyStatusPresentation();
        OnPropertyChanged(nameof(CanRetry));
    }

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusTip));

    partial void OnOutputTextChanged(string? oldValue, string newValue)
    {
        InsightPick = null;
        if (!suppressOutputEdit && !IsStreamingToShown) FollowInsightVersion(oldValue ?? "", newValue);
        foreach (var insight in LoadedInsights())
            InsightTracker.OnOutputChanged(insight, newValue ?? "");
        SyncShownAlternative();
        if (string.IsNullOrEmpty(oldValue) != string.IsNullOrEmpty(newValue))
        {
            OnPropertyChanged(nameof(OutputHintVisible));
            OnPropertyChanged(nameof(HasOutput));
            OnPropertyChanged(nameof(CanShowInsights));
        }
        if (string.IsNullOrWhiteSpace(oldValue) != string.IsNullOrWhiteSpace(newValue))
        {
            OnPropertyChanged(nameof(CanSpeak));
            OnPropertyChanged(nameof(CanApplyInsight));
        }
        if (!IsBusy && !IsStale)
        {
            OnPropertyChanged(nameof(ExtrasEnabled));
            OnPropertyChanged(nameof(CanAskMoreVariants));
            OnPropertyChanged(nameof(CanExportSound));
            NotifyExtrasCanExecuteChanged();
        }
        if (!suppressOutputEdit && !IsStreamingToShown)
        {
            CancelQuietAutoInsights();
            ClearBackTranslationState();
            FollowManualInsightEdits(oldValue ?? "", newValue ?? "");
            if (string.IsNullOrEmpty(newValue))
                IsStale = false;
            if (isPartialFailure)
            {
                isPartialFailure = false;
                OnPropertyChanged(nameof(ExtrasEnabled));
                OnPropertyChanged(nameof(CanAskMoreVariants));
                OnPropertyChanged(nameof(CanExportSound));
                OnPropertyChanged(nameof(CanApplyInsight));
                OnPropertyChanged(nameof(CanSpeak));
                NotifyExtrasCanExecuteChanged();
            }
            if (History.Current is { } current && current.Output != (newValue ?? ""))
            {
                if (current.OriginalOutput.Length == 0 && current.Output.Length > 0)
                    current.OriginalOutput = current.Output;
                current.Output = newValue ?? "";
                History.NotifyEntryOutputChanged(current);
                outputDirty = true;
            }
        }
        NotifyRevertState();
    }

    partial void OnShowVersionDiffChanged(bool value) => OnPropertyChanged(nameof(VersionDiffVisible));

    [RelayCommand(CanExecute = nameof(CanRevertOutput))]
    void ToggleVersionDiff() => ShowVersionDiff = !ShowVersionDiff;

    [RelayCommand]
    void CloseVersionDiff() => ShowVersionDiff = false;

    [RelayCommand(CanExecute = nameof(CanRevertOutput))]
    void RevertOutput()
    {
        if (IsStreamingToShown || History.Current is not { OriginalOutput.Length: > 0 } current) return;
        CancelInsightRequests();
        if (insightVersions.Count > 0) SwitchInsightVersion(OutputText, current.OriginalOutput);
        else InsightTracker.OnReplacing(LoadedInsights(), OutputText); // for undo
        ApplyOutputChange(current, current.OriginalOutput, isUndoable: true);
        var insightsToReset = ShownInsights();
        var originalText = current.OriginalOutput;
        var anyMatchesOriginal = insightsToReset.Count > 0 && insightsToReset.Exists(i =>
            i is not null &&
            ((!string.IsNullOrWhiteSpace(i.Original) && InsightMatcher.TryFindBounded(originalText, i.Original.Trim(), StringComparison.OrdinalIgnoreCase, out _)) ||
             (!string.IsNullOrWhiteSpace(i.Current) && InsightMatcher.TryFindBounded(originalText, i.Current.Trim(), StringComparison.OrdinalIgnoreCase, out _))));

        if (insightsToReset.Count > 0 && !anyMatchesOriginal)
        {
            hasFullInsightsScan = false;
            Insights = [];
            InsightsVisible = false;
            InsightsFailed = false;
            InsightsDescription = "";
            PopoverInsight = null;
            if (KeepsInsights(current))
                SaveInsightsWithVersions(current, []);
        }
        else
        {
            foreach (var insight in insightsToReset)
                if (insight is not null) InsightTracker.Reset(insight, OutputText);
            if (PopoverInsight is { } pop && !insightsToReset.Contains(pop))
                InsightTracker.Reset(pop, OutputText);
            if (KeepsInsights(current) && (insightsToReset.Count > 0 || insightVersions.Count > 0))
                SaveInsightsWithVersions(current, insightsToReset);
        }
        NotifyInsightIndicatorsChanged();
        ShowVersionDiff = false;
        Status = Loc.T("VM_Translate_Reverted");
        NotifyRevertState();
    }

    void OnHistoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.Current) or null or "")
        {
            if (History.Current is { } currentEntry)
                lastLineageEntry = currentEntry;
            NotifyRevertState();
        }
        if (e.PropertyName is nameof(HistoryViewModel.CurrentDraft) or null or "" && History.CurrentDraft is null)
            activeDraft = null;
        if (e.PropertyName is nameof(HistoryViewModel.HasEntries) or null or "" && !History.HasEntries)
            lastLineageEntry = null;
        if (e.PropertyName is nameof(HistoryViewModel.ClearArmed) or nameof(HistoryViewModel.DeleteArmed) or nameof(HistoryViewModel.ClearDraftsArmed) or null or "")
            ClearStaleHistoryConfirmStatus();
    }

    void ClearStaleHistoryConfirmStatus()
    {
        if (History.ClearArmed || History.DeleteArmed || History.ClearDraftsArmed) return;
        var armed = History.ConsumeArmedConfirmStatus();
        var current = Status;
        if (string.IsNullOrEmpty(current)) return;
        if ((armed is not null && string.Equals(current, armed, StringComparison.Ordinal)) ||
            string.Equals(current, Loc.T("VM_History_ClearConfirmStatus"), StringComparison.Ordinal) ||
            string.Equals(current, Loc.T("VM_History_DeleteConfirmOne"), StringComparison.Ordinal) ||
            string.Equals(current, Loc.T("VM_History_ClearDraftsConfirmStatus"), StringComparison.Ordinal))
        {
            Status = "";
        }
    }

    void ApplyOutputChange(HistoryEntry? entry, string text, bool isUndoable = false)
    {
        if (isUndoable) SetOutputUndoable(text);
        else SetOutputSystem(text);
        outputDirty = false;
        ClearBackTranslationState();
        History.SaveOutput(entry, text);
        NotifyRevertState();
    }

    void NotifyRevertState(bool includeOriginal = true)
    {
        OnPropertyChanged(nameof(CanRevertOutput));
        OnPropertyChanged(nameof(VersionDiffVisible));
        if (includeOriginal) OnPropertyChanged(nameof(OriginalOutputText));
        RevertOutputCommand.NotifyCanExecuteChanged();
        ToggleVersionDiffCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Set by the view: changes the text through its text box, so that Ctrl+Z can undo the change.</summary>
    internal Action<string>? ReplaceOutputInBox { get; set; }

    void SetOutputUndoable(string value)
    {
        suppressOutputEdit = true;
        try
        {
            ReplaceOutputInBox?.Invoke(value);
            OutputText = value; // already there after the box, unless there is no view
        }
        finally { suppressOutputEdit = false; }
    }

    void SetOutputSystem(string value)
    {
        suppressOutputEdit = true;
        try { OutputText = value; }
        finally { suppressOutputEdit = false; }
    }

    /// <summary>Persists any in-memory post-edit of the current translation to history.</summary>
    public void CommitOutputEdit()
    {
        if (!outputDirty) return;
        outputDirty = false;
        if (History.Current is { } current)
        {
            History.SaveOutput(current, OutputText);
            SaveShownInsights(current);
        }
    }

    public bool HasTranslitSource => TranslitSource.Length > 0;
    public bool HasTranslitTarget => TranslitTarget.Length > 0;

    partial void OnTranslitSourceChanged(string value) => OnPropertyChanged(nameof(HasTranslitSource));
    partial void OnTranslitTargetChanged(string value) => OnPropertyChanged(nameof(HasTranslitTarget));

    partial void OnDetectedChanged(string value)
    {
        OnPropertyChanged(nameof(HasDetected));
        SwapCommand.NotifyCanExecuteChanged();
    }

    partial void OnLanguageHintChanged(string value) => OnPropertyChanged(nameof(HasLanguageHint));

    partial void OnIsBusyChanged(bool value)
    {
        InsightPick = null;
        OnPropertyChanged(nameof(NotBusy));
        OnPropertyChanged(nameof(IsStreamingToShown));
        TranslateCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ShowFooterProgress));
        OnPropertyChanged(nameof(ShowStaleBanner));
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanAskMoreVariants));
        OnPropertyChanged(nameof(CanShowInsights));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        OnPropertyChanged(nameof(CanApplyAlternative));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(CanRunSecretAction));
        OnPropertyChanged(nameof(CanRetry));
        NotifyStatusPresentation();
        NotifyExtrasCanExecuteChanged();
        NotifySecretCommandsCanExecuteChanged();
        NotifyRevertState(includeOriginal: false);
    }

    partial void OnIsExtraBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ShowFooterProgress));
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanAskMoreVariants));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        NotifyExtrasCanExecuteChanged();
    }

    void NotifyExtrasCanExecuteChanged()
    {
        AlternativesCommand.NotifyCanExecuteChanged();
        MoreAlternativesCommand.NotifyCanExecuteChanged();
        InsightsCommand.NotifyCanExecuteChanged();
        RefreshInsightsCommand.NotifyCanExecuteChanged();
        BackTranslateCommand.NotifyCanExecuteChanged();
    }

    void NotifySecretCommandsCanExecuteChanged()
    {
        TranslateAnywayCommand.NotifyCanExecuteChanged();
        MaskAndTranslateCommand.NotifyCanExecuteChanged();
        MaskAndRestoreTranslateCommand.NotifyCanExecuteChanged();
    }

    static string CountLabel(int n) => Loc.Plural("VM_Translate_CharCountSingular", "VM_Translate_CharCountPlural", n);

    /// <summary>The DI graph disposes this on a profile swap; the child VMs hold subscriptions to shared services.</summary>
    public void Dispose()
    {
        CommitOutputEdit();
        SavePendingDraftOnClose();
        disposed = true;
        activeDraft = null;
        ClearInFlightRun();
        lastLineageEntry = null;
        historyStore.IsInUse = null;
        CancelRequests(runningRequests);
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        settingsService.FavoriteLanguagesChanged -= OnFavoriteLanguagesChanged;
        settingsService.Saved -= OnSettingsSaved;
        History.PropertyChanged -= OnHistoryPropertyChanged;
        Presets.PropertyChanged -= OnPresetsPropertyChanged;
        Chrome.OptionsEdited -= OnChromeOptionsEdited;
        Chrome.PropertyChanged -= OnChromePropertyChanged;
        Dictation.PropertyChanged -= OnDictationPropertyChanged;
        Speak.PropertyChanged -= OnSpeakPropertyChanged;
        secretGuard.PropertyChanged -= OnSecretGuardPropertyChanged;
        Cts.CancelAndDispose(ref copyStatusCts);
        Speak.Dispose();
        Dictation.Dispose();
        Usage.Dispose();
        History.Dispose();
    }
}
