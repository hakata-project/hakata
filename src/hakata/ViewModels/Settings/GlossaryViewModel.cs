using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Structured glossary rules: "term -> fixed translation" and "do not translate", optionally scoped
/// to a source/target language pair. Persisted per-profile in <see cref="TranslationOptions.Glossary"/>.
/// </summary>
public sealed partial class GlossaryViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    readonly AppSettings settings;
    readonly Action<string>? report;
    readonly Action? glossaryChanged;
    readonly Action? onSaved;

    public static IReadOnlyList<LangItem> LanguageChoices { get; } =
        [new("", "Any language", "SettingsVM_Glossary_AnyLanguage"), .. Languages.All.Select(l => new LangItem(l.Iso, l.Name))];

    /// <summary><see cref="LanguageChoices"/> and the unlisted languages that the user works with.</summary>
    public IReadOnlyList<LangItem> RuleLanguages { get; }

    public static IReadOnlyList<LocChoice> RuleKinds { get; } =
        [new LocChoice("SettingsVM_Glossary_KindTranslateAs"), new LocChoice("SettingsVM_Glossary_KindDoNotTranslate")];

    public GlossaryViewModel(SettingsService settingsService, Action<string>? report = null,
        Action? glossaryChanged = null, Action? onSaved = null)
    {
        this.settingsService = settingsService;
        this.report = report;
        this.glossaryChanged = glossaryChanged;
        this.onSaved = onSaved;
        settings = settingsService.Settings;
        Items = new(settings.Options.Glossary);
        RuleLanguages =
        [
            .. LanguageChoices,
            .. LanguageCatalog.Build([], includeAuto: false, settings).Where(l => Languages.IsUnlisted(l.Iso)),
        ];
        foreach (var item in Items)
            item.PropertyChanged += OnEntryPropertyChanged;
        draftFrom = LanguageChoices[0];
        draftTo = LanguageChoices[0];
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    void OnLanguageChanged()
    {
        Notify(nameof(DeleteText), nameof(DeleteTip), nameof(DeleteAutomationName));
        foreach (var item in Items)
            item.RefreshLocalizedLabels();
    }

    public ObservableCollection<GlossaryEntry> Items { get; }

    [ObservableProperty] private GlossaryEntry? selectedEntry;
    [ObservableProperty] private string draftSource = "";
    [ObservableProperty] private string draftTarget = "";
    [ObservableProperty] private int draftKindIndex;
    [ObservableProperty] private LangItem draftFrom;
    [ObservableProperty] private LangItem draftTo;
    [ObservableProperty] private bool draftCaseSensitive;
    [ObservableProperty] private bool deleteArmed;

    public bool HasEntry => SelectedEntry is not null;
    public bool IsTranslateAs => DraftKindIndex == 0;
    public string DeleteText => DeleteArmed ? Loc.T("SettingsVM_Glossary_ConfirmDelete") : Loc.T("SettingsVM_Glossary_Delete");
    public string DeleteTip => DeleteArmed
        ? Loc.T("SettingsVM_Glossary_DeleteTipArmed")
        : Loc.T("SettingsVM_Glossary_DeleteTip");
    public string DeleteAutomationName => DeleteArmed
        ? Loc.T("SettingsVM_Glossary_DeleteArmedAuto", SelectedEntry?.Source)
        : Loc.T("SettingsVM_Glossary_DeleteAuto");

    partial void OnSelectedEntryChanged(GlossaryEntry? value)
    {
        DeleteArmed = false;
        if (value is not null)
        {
            DraftSource = value.Source;
            DraftTarget = value.Target;
            DraftKindIndex = value.Kind == GlossaryRuleKind.DoNotTranslate ? 1 : 0;
            DraftFrom = FindLang(value.From);
            DraftTo = FindLang(value.To);
            DraftCaseSensitive = value.CaseSensitive;
        }
        OnPropertyChanged(nameof(HasEntry));
        OnPropertyChanged(nameof(DeleteAutomationName));
        UpdateEntryCommand.NotifyCanExecuteChanged();
        DeleteEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftSourceChanged(string value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftTargetChanged(string value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTranslateAs));
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftFromChanged(LangItem value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftToChanged(LangItem value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftCaseSensitiveChanged(bool value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
        ClearDraftCommand.NotifyCanExecuteChanged();
    }

    partial void OnDeleteArmedChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteText));
        OnPropertyChanged(nameof(DeleteTip));
        OnPropertyChanged(nameof(DeleteAutomationName));
    }

    bool IsDraftValid =>
        !string.IsNullOrWhiteSpace(DraftSource) &&
        (!IsTranslateAs || !string.IsNullOrWhiteSpace(DraftTarget));

    bool CanAddEntry => IsDraftValid;
    bool CanUpdateEntry => SelectedEntry is not null && IsDraftValid;
    bool CanClearDraft =>
        SelectedEntry is not null ||
        !string.IsNullOrEmpty(DraftSource) ||
        !string.IsNullOrEmpty(DraftTarget) ||
        DraftKindIndex != 0 ||
        !string.IsNullOrEmpty(DraftFrom?.Iso) ||
        !string.IsNullOrEmpty(DraftTo?.Iso) ||
        DraftCaseSensitive;

    [RelayCommand(CanExecute = nameof(CanClearDraft))]
    void ClearDraft()
    {
        DeleteArmed = false;
        SelectedEntry = null;
        DraftSource = "";
        DraftTarget = "";
        DraftKindIndex = 0;
        DraftFrom = LanguageChoices[0];
        DraftTo = LanguageChoices[0];
        DraftCaseSensitive = false;
    }

    bool IsDuplicateDraft(GlossaryEntry? exclude = null)
    {
        var kind = DraftKindIndex == 1 ? GlossaryRuleKind.DoNotTranslate : GlossaryRuleKind.TranslateAs;
        var src = DraftSource.Trim();
        var tgt = kind == GlossaryRuleKind.DoNotTranslate ? "" : DraftTarget.Trim();
        var from = DraftFrom?.Iso ?? "";
        var to = DraftTo?.Iso ?? "";
        var cs = DraftCaseSensitive;

        return Items.Any(e =>
            !ReferenceEquals(e, exclude) &&
            e.Kind == kind &&
            e.CaseSensitive == cs &&
            string.Equals(e.From, from, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.To, to, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Source, src, cs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Target, tgt, StringComparison.Ordinal));
    }

    [RelayCommand(CanExecute = nameof(CanAddEntry))]
    void AddEntry()
    {
        if (IsDuplicateDraft())
        {
            report?.Invoke(Loc.T("SettingsVM_Glossary_DuplicateRule"));
            return;
        }
        var entry = new GlossaryEntry { Enabled = true };
        ApplyDraft(entry);
        entry.PropertyChanged += OnEntryPropertyChanged;
        settings.Options.Glossary.Add(entry);
        Items.Add(entry);
        DeleteArmed = false;
        SelectedEntry = null;
        DraftSource = "";
        DraftTarget = "";
        DraftCaseSensitive = false;
        TrySave();
    }

    [RelayCommand(CanExecute = nameof(CanUpdateEntry))]
    void UpdateEntry()
    {
        if (SelectedEntry is not { } entry) return;
        if (IsDuplicateDraft(exclude: entry))
        {
            report?.Invoke(Loc.T("SettingsVM_Glossary_DuplicateRule"));
            return;
        }
        ApplyDraft(entry);
        DeleteArmed = false;
        TrySave();
    }

    void ApplyDraft(GlossaryEntry entry)
    {
        var kind = DraftKindIndex == 1 ? GlossaryRuleKind.DoNotTranslate : GlossaryRuleKind.TranslateAs;
        entry.Source = DraftSource.Trim();
        entry.Target = kind == GlossaryRuleKind.DoNotTranslate ? "" : DraftTarget.Trim();
        entry.Kind = kind;
        entry.From = DraftFrom?.Iso ?? "";
        entry.To = DraftTo?.Iso ?? "";
        entry.CaseSensitive = DraftCaseSensitive;
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    void DeleteEntry()
    {
        if (SelectedEntry is not { } entry) return;
        if (!DeleteArmed)
        {
            DeleteArmed = true;
            return;
        }
        entry.PropertyChanged -= OnEntryPropertyChanged;
        Items.Remove(entry);
        settings.Options.Glossary.Remove(entry);
        DeleteArmed = false;
        SelectedEntry = null;
        DraftSource = "";
        DraftTarget = "";
        DraftKindIndex = 0;
        DraftFrom = LanguageChoices[0];
        DraftTo = LanguageChoices[0];
        DraftCaseSensitive = false;
        TrySave();
    }

    bool CanMoveUp => CollectionSync.CanMove(Items, SelectedEntry, -1);

    bool CanMoveDown => CollectionSync.CanMove(Items, SelectedEntry, 1);

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    void MoveDown() => Move(1);

    void Move(int delta)
    {
        if (SelectedEntry is not { } entry) return;
        if (!CollectionSync.MoveItem(Items, settings.Options.Glossary, entry, delta)) return;
        SelectedEntry = entry;
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        TrySave();
    }

    public string ToJson() => GlossaryTransfer.Serialize(Items);

    /// <summary>Merges glossary rules from JSON, skipping invalid or duplicate-id entries. Returns how many were added.</summary>
    public int MergeJson(string json)
    {
        var entries = GlossaryTransfer.ParseNewEntries(json, settings.Options.Glossary);
        foreach (var entry in entries)
        {
            entry.PropertyChanged += OnEntryPropertyChanged;
            settings.Options.Glossary.Add(entry);
            Items.Add(entry);
        }
        if (entries.Count > 0) TrySave();
        return entries.Count;
    }

    void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GlossaryEntry.Enabled))
            TrySave();
    }

    static LangItem FindLang(string? iso)
    {
        var code = iso?.Trim() ?? "";
        if (code.Length == 0) return LanguageChoices[0];
        return LanguageCatalog.FindByIso(LanguageChoices, code)
            ?? new LangItem(code, Languages.NameOf(code));
    }

    void TrySave()
    {
        var failed = false;
        settingsService.TrySave(Loc.T("SettingsVM_Glossary_SaveFailedPrefix"), msg => { failed = true; report?.Invoke(msg); });
        if (!failed) onSaved?.Invoke();
        glossaryChanged?.Invoke();
    }

    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        foreach (var item in Items)
            item.PropertyChanged -= OnEntryPropertyChanged;
    }
}
