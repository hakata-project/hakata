using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    bool syncingLanguages;
    string lastSourceIso = "auto";
    string lastTargetIso = "en";
    /// <summary>The run whose result the panes currently show. History restore bumps it, so an in-flight
    /// run keeps going but stops repainting the panes; its result still lands in the history list.</summary>
    int shown;
    /// <summary>Why the shown result is stale: the source was edited, or a preset changed the options.</summary>
    string staleReason = "Source edited";
    /// <summary>The trimmed source the shown output was produced from; editing back to it clears the stale flag.</summary>
    string shownSource = "";
    string? allowedSecretText;
    SecretDetection? currentSecretDetection;
    string? lastScannedInput;
    SecretProtectionLevel lastScannedLevel;
    bool lastScannedProtected;
    SecretDetection? lastScannedDetection;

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

    /// <summary>The model the current quality tier sends; the header button shows it and opens the switcher.
    /// Without a provider it carries the first-run call to action instead.</summary>
    public string ModelName
    {
        get
        {
            if (!settings.HasProvider) return "no provider connected";
            return settings.EffectiveModel is { Length: > 0 } model ? model : "no model set";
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
    int extraBusyCount;
    [ObservableProperty] private bool isError;
    /// <summary>The Settings tab that fixes the current error status, when one applies — makes the
    /// main-window status line a link that opens Settings on that tab.</summary>
    [ObservableProperty] private int? statusSettingsTab;

    /// <summary>The status line is clickable only for an error that names a settings fix.</summary>
    public bool HasStatusSettingsTab => IsError && StatusSettingsTab is not null;

    partial void OnIsErrorChanged(bool value) => OnPropertyChanged(nameof(HasStatusSettingsTab));
    partial void OnStatusSettingsTabChanged(int? value) => OnPropertyChanged(nameof(HasStatusSettingsTab));
    [ObservableProperty] private bool isStale;
    [ObservableProperty] private string languageHint = "";
    [ObservableProperty] private bool languageHintIsWarn;
    [ObservableProperty] private string translitSource = "";
    [ObservableProperty] private string translitTarget = "";
    [ObservableProperty] private bool hasSecretWarning;
    [ObservableProperty] private string secretWarningText = "";
    [ObservableProperty] private bool isSecretBlocked;
    [ObservableProperty] private bool canMaskSecret;

    public TranslateViewModel(SettingsService settingsService, History history, TranslationCoordinator coordinator,
        ISpeechProvider speechProvider, IModelCatalog modelCatalog, IAudioRecorder recorder, ISpeechPlayer player,
        IThemeApplier? themeApplier = null)
    {
        this.settingsService = settingsService;
        this.historyStore = history;
        this.coordinator = coordinator;
        statusSink = new(message => Status = message, error => IsError = error,
            detail => StatusDetail = detail, tab => StatusSettingsTab = tab);

        SourceLanguages = LanguageCatalog.Build(history.Entries, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(history.Entries, includeAuto: false, settings.FavoriteLanguages);
        settingsService.FavoriteLanguagesChanged += OnFavoriteLanguagesChanged;
        History = new HistoryViewModel(history, message => Status = message, Restore);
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
        Chrome = new ChromeViewModel(settingsService, m => Status = m, RefreshProviderLabel, themeApplier);
        charCount = CountLabel(0);
        Presets = new(settingsService,
            () => { Chrome.RefreshOptions(); MarkOptionsChanged(); },
            m => Status = m);
        Chrome.OptionsEdited += () => Presets.NoteOptionsEdited();
        ModelMenu = new(settingsService, () => Chrome.Tier, m => Status = m, RefreshProviderLabel);
        Usage = new(settingsService, modelCatalog);
        Dictation = new(recorder, speechProvider, coordinator, settings, statusSink, AppendToInput, AddCost);
        Speak = new(speechProvider, settings, player, history, () => History.Current, () => OutputText,
            statusSink, AddCost, coordinator);
        Speak.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SpeakViewModel.IsSpeaking))
                OnPropertyChanged(nameof(CanSpeak));
        };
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

    public void RefreshProviderLabel()
    {
        OnPropertyChanged(nameof(HasProvider)); // a provider added in Settings unblocks the run button
        OnPropertyChanged(nameof(ModelName));
        OnPropertyChanged(nameof(IsLongInput));
        Usage?.RefreshForRoute();
    }

    /// <summary>Rebuilds the model menu for the current tier (see <see cref="ModelMenu"/>).</summary>
    public Task LoadModelMenuAsync() => ModelMenu.LoadModelMenuAsync();

    /// <summary>Sets the current tier's model override (see <see cref="ModelMenu"/>).</summary>
    public void PickModel(string? id) => ModelMenu.PickModel(id);

    // ---- input / output chrome -------------------------------------------

    public bool InputHintVisible => string.IsNullOrEmpty(InputText);
    public bool OutputHintVisible => string.IsNullOrEmpty(OutputText);
    public bool HasOutput => OutputText.Length > 0;
    public bool CanRevertOutput =>
        !IsBusy && History.Current is { OriginalOutput.Length: > 0 } current && OutputText != current.OriginalOutput;
    public bool VersionDiffVisible => ShowVersionDiff && CanRevertOutput;
    public string OriginalOutputText => History.Current?.OriginalOutput ?? "";
    public bool HasDetected => Detected.Length > 0;
    public bool HasLanguageHint => LanguageHint.Length > 0;
    public bool NotBusy => !IsBusy;
    public bool ShowProgress => IsBusy || IsExtraBusy;

    /// <summary>The status line, unless the shown result is stale — then the reason and the retranslate hint win.</summary>
    public string StatusDisplay => IsStale && !IsBusy ? $"{staleReason} — Ctrl+Enter to retranslate" : Status;

    /// <summary>The status line's tooltip: the raw provider detail when the line itself is a mapped summary.</summary>
    public string StatusTip => StatusDetail ?? Status;

    /// <summary>A preset applied new options: the shown result no longer reflects them until a re-run.</summary>
    void MarkOptionsChanged()
    {
        staleReason = "Options changed";
        IsStale = OutputText.Trim().Length > 0;
        OnPropertyChanged(nameof(StatusDisplay));
    }

    /// <summary>Alternatives and word insights need a finished translation for the current source:
    /// no output, a live run, or an edited source disables them.</summary>
    public bool ExtrasEnabled => !IsBusy && !IsStale && OutputText.Trim().Length > 0;

    /// <summary>Speaking needs a current translation, except an active playback can always be stopped
    /// even if the user started editing the source in the meantime.</summary>
    public bool CanSpeak => ExtrasEnabled || Speak.IsSpeaking;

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
        // an edit leaves the shown result stale until the next run replaces it — unless the edit
        // returns the input to the text the shown output was produced from
        staleReason = "Source edited";
        IsStale = OutputText.Trim().Length > 0 && (value?.Trim() ?? "") != shownSource;
        OnPropertyChanged(nameof(StatusDisplay)); // the reason may have changed while IsStale did not
        RefreshSecretDetection();
    }

    partial void OnIsStaleChanged(bool value)
    {
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(StatusDisplay));
        NotifyRevertState(includeOriginal: false);
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(StatusDisplay));
        IsError = false; // every new status starts non-error; an error sets it right after
        StatusDetail = null; // every new status carries its own tooltip; an error sets the raw one right after
        StatusSettingsTab = null; // and its own fix target; an error sets it right after
    }

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusTip));

    partial void OnOutputTextChanged(string? oldValue, string newValue)
    {
        if (string.IsNullOrEmpty(oldValue) != string.IsNullOrEmpty(newValue))
        {
            OnPropertyChanged(nameof(OutputHintVisible));
            OnPropertyChanged(nameof(HasOutput));
            OnPropertyChanged(nameof(CanSpeak));
        }
        if (!IsBusy && !IsStale)
            OnPropertyChanged(nameof(ExtrasEnabled));
        if (!suppressOutputEdit && !IsBusy && History.Current is { } current && current.Output != newValue)
        {
            if (current.OriginalOutput.Length == 0 && current.Output.Length > 0)
                current.OriginalOutput = current.Output;
            current.Output = newValue;
            outputDirty = true;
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
        if (IsBusy || History.Current is not { OriginalOutput.Length: > 0 } current) return;
        ApplyOutputChange(current, current.OriginalOutput);
        ShowVersionDiff = false;
        Status = "Reverted to original translation";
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
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(StatusDisplay));
        NotifyRevertState(includeOriginal: false);
    }

    partial void OnIsExtraBusyChanged(bool value) => OnPropertyChanged(nameof(ShowProgress));

    static string CountLabel(int n) => $"{n} character{(n == 1 ? "" : "s")}";

    /// <summary>The DI graph disposes this on a profile swap; the child VMs hold subscriptions to shared services.</summary>
    public void Dispose()
    {
        CommitOutputEdit();
        disposed = true;
        settingsService.FavoriteLanguagesChanged -= OnFavoriteLanguagesChanged;
        History.PropertyChanged -= OnHistoryPropertyChanged;
        Cts.CancelAndDispose(ref copyStatusCts);
        Speak.Dispose();
        Dictation.Dispose();
        Usage.Dispose();
        History.Dispose();
    }
}
