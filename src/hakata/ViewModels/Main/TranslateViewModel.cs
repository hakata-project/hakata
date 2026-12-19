using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>The main window's state: language picks, the translation run, and the billing that joins them.
/// Everything around it lives in child view models: <see cref="Chrome"/>, <see cref="History"/>, <see cref="Presets"/>, <see cref="Usage"/>, <see cref="Dictation"/>, <see cref="Speak"/>.</summary>
public sealed partial class TranslateViewModel : Observable, IDisposable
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
    string shownSource = "";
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
    bool backTranslationBusy;
    bool applyInsightBusy;
    int alternativesGen;
    int insightsGen;
    int backTranslationGen;
    int applyInsightGen;
    ExtraDismissFlag? activeAlternativesDismiss;
    ExtraDismissFlag? activeInsightsDismiss;
    sealed class ExtraDismissFlag { public bool Dismissed; }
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
        IThemeApplier? themeApplier = null)
    {
        this.settingsService = settingsService;
        this.historyStore = history;
        this.coordinator = coordinator;
        secretGuard = new SecretGuardViewModel(settings);
        secretGuard.PropertyChanged += OnSecretGuardPropertyChanged;
        statusSink = new(message => Status = message, error => IsError = error,
            detail => StatusDetail = detail, tab => StatusSettingsTab = tab,
            isError: () => IsError);

        SourceLanguages = LanguageCatalog.Build(history.Entries, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(history.Entries, includeAuto: false, settings.FavoriteLanguages);
        settingsService.FavoriteLanguagesChanged += OnFavoriteLanguagesChanged;
        History = new HistoryViewModel(history, message => Status = message, Restore, CopyTextAsync);
        History.PropertyChanged += OnHistoryPropertyChanged;
        // a store that could not be read is reported once, not silently replaced
        if (history.RecoveryNotice is { } historyNotice) Status = historyNotice;
        else if (settings.RecoveryNotice is { } settingsNotice) Status = settingsNotice;

        sourceText = LanguageNames.Label(settings.SourceLang);
        targetText = LanguageNames.Label(settings.TargetLang);
        sourceSelected = SourceLanguages.Find(l => string.Equals(l.Iso, settings.SourceLang, StringComparison.OrdinalIgnoreCase));
        targetSelected = TargetLanguages.Find(l => string.Equals(l.Iso, settings.TargetLang, StringComparison.OrdinalIgnoreCase));
        lastSourceIso = settings.SourceLang;
        lastTargetIso = settings.TargetLang;
        Chrome = new ChromeViewModel(
            settingsService,
            m => Status = m,
            RefreshProviderLabel,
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
        ModelMenu = new(settingsService, () => Chrome.Tier, m => Status = m, RefreshProviderLabel);
        Usage = new(settingsService, modelCatalog, () => ActiveRoute);
        Dictation = new(recorder, speechProvider, coordinator, settings, statusSink, AppendToInput, AddCost);
        Dictation.PropertyChanged += OnDictationPropertyChanged;
        Speak = new(speechProvider, settings, player, history, () => History.Current, () => OutputText,
            statusSink, AddCost, coordinator, isQuickTranslate: false);
        Speak.PropertyChanged += OnSpeakPropertyChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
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
            nameof(AlternativesTip));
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
            Notify(nameof(HasSecretWarning), nameof(SecretWarningText), nameof(IsSecretBlocked), nameof(CanMaskSecret));
            return;
        }
        OnPropertyChanged(e.PropertyName);
    }

    void OnDictationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DictationViewModel.IsTranscribing))
            OnPropertyChanged(nameof(ShowProgress));
    }

    void OnSpeakPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpeakViewModel.IsSpeaking))
            OnPropertyChanged(nameof(CanSpeak));
        else if (e.PropertyName == nameof(SpeakViewModel.IsFetching))
            OnPropertyChanged(nameof(ShowProgress));
        else if (e.PropertyName == nameof(SpeakViewModel.IsExporting))
        {
            OnPropertyChanged(nameof(ShowProgress));
            OnPropertyChanged(nameof(CanExportSound));
        }
    }

    public void RefreshProviderLabel()
    {
        ModelMenu?.ReconcileAfterSettingsSaved();
        Chrome?.NotifyTierSelection();
        OnPropertyChanged(nameof(HasProvider)); // a provider added in Settings unblocks the run button
        OnPropertyChanged(nameof(ModelName));
        OnPropertyChanged(nameof(IsLongInput));
        OnPropertyChanged(nameof(CanRunSecretAction));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(AlternativesTip));
        NotifySecretCommandsCanExecuteChanged();
        Usage?.RefreshForRoute();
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
                showingStaleStatus = true;
        }
        else
        {
            showingStaleStatus = false;
        }

        IsStale = stale;
        NotifyStatusPresentation();
    }

    /// <summary>Alternatives, insights, and back-translation need a finished, non-stale translation with no extra in flight.</summary>
    public bool ExtrasEnabled => !IsBusy && !IsExtraBusy && !IsStale && !isPartialFailure && OutputText.Trim().Length > 0;

    public bool CanExportSound => ExtrasEnabled && !Speak.IsExporting;

    public string AlternativesTip => Loc.T("Workspace_AlternativesTip", settings.Options.AlternativesCount);

    public bool CanApplyAlternative => !IsStale && !IsStreamingToShown;

    public bool CanApplyInsight => !IsBusy && !IsExtraBusy && !IsStale && !isPartialFailure;

    /// <summary>Speaking needs a current translation, except an active playback can always be stopped
    /// even if the user started editing the source in the meantime.</summary>
    public bool CanSpeak => (!IsBusy && !IsStale && !isPartialFailure && OutputText.Trim().Length > 0) || Speak.IsSpeaking;

    /// <summary>Long inputs are automatically split into chunks with context preserved across parts.</summary>
    public bool IsLongInput => settings.ChunkThreshold > 0 && (InputText?.Length ?? 0) > settings.ChunkThreshold;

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
        OnPropertyChanged(nameof(ShowStaleBanner));
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        OnPropertyChanged(nameof(CanApplyAlternative));
        OnPropertyChanged(nameof(CanSpeak));
        NotifyStatusPresentation();
        NotifyExtrasCanExecuteChanged();
        NotifyRevertState(includeOriginal: false);
    }

    partial void OnStatusChanged(string value)
    {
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
        if (string.IsNullOrEmpty(oldValue) != string.IsNullOrEmpty(newValue))
        {
            OnPropertyChanged(nameof(OutputHintVisible));
            OnPropertyChanged(nameof(HasOutput));
        }
        if (string.IsNullOrWhiteSpace(oldValue) != string.IsNullOrWhiteSpace(newValue))
            OnPropertyChanged(nameof(CanSpeak));
        if (!IsBusy && !IsStale)
        {
            OnPropertyChanged(nameof(ExtrasEnabled));
            OnPropertyChanged(nameof(CanExportSound));
            NotifyExtrasCanExecuteChanged();
        }
        if (!suppressOutputEdit && !IsStreamingToShown)
        {
            ClearBackTranslationState();
            if (string.IsNullOrEmpty(newValue))
                IsStale = false;
            if (isPartialFailure)
            {
                isPartialFailure = false;
                OnPropertyChanged(nameof(ExtrasEnabled));
                OnPropertyChanged(nameof(CanExportSound));
                OnPropertyChanged(nameof(CanApplyInsight));
                OnPropertyChanged(nameof(CanSpeak));
                NotifyExtrasCanExecuteChanged();
            }
            if (History.Current is { } current && current.Output != newValue)
            {
                if (current.OriginalOutput.Length == 0 && current.Output.Length > 0)
                    current.OriginalOutput = current.Output;
                current.Output = newValue;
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
        ApplyOutputChange(current, current.OriginalOutput);
        ShowVersionDiff = false;
        Status = Loc.T("VM_Translate_Reverted");
        NotifyRevertState();
    }

    void OnHistoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.Current) or null or "")
            NotifyRevertState();
    }

    void ApplyOutputChange(HistoryEntry? entry, string text)
    {
        SetOutputSystem(text);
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
            History.SaveOutput(current, OutputText);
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
        OnPropertyChanged(nameof(NotBusy));
        OnPropertyChanged(nameof(IsStreamingToShown));
        TranslateCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ShowStaleBanner));
        OnPropertyChanged(nameof(ExtrasEnabled));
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
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        NotifyExtrasCanExecuteChanged();
    }

    void NotifyExtrasCanExecuteChanged()
    {
        AlternativesCommand.NotifyCanExecuteChanged();
        InsightsCommand.NotifyCanExecuteChanged();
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
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        settingsService.FavoriteLanguagesChanged -= OnFavoriteLanguagesChanged;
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
