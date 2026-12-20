using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Translation presets: named option bundles, one selected at a time. <see cref="Items"/> mirrors the
/// settings list object-for-object (that list is what gets serialised) and is what the picker binds.
/// </summary>
public sealed partial class PresetsViewModel : Observable
{
    readonly SettingsService settingsService;
    readonly AppSettings settings;
    readonly Action? optionsApplied;
    readonly Action<string>? report;
    readonly Action? onSaved;
    readonly bool manageOnly;

    public PresetsViewModel(SettingsService settingsService, Action? optionsApplied = null,
        Action<string>? report = null, bool manageOnly = false, Action? onSaved = null)
    {
        this.settingsService = settingsService;
        this.optionsApplied = optionsApplied;
        this.report = report;
        this.manageOnly = manageOnly;
        this.onSaved = onSaved;
        settings = settingsService.Settings;
        Items = new(settings.Options.Presets);
        selectedPreset = settings.Options.ActivePreset;
        Loc.BindProperties(this, nameof(DeleteText), nameof(DeleteTip), nameof(DeleteAutomationName), nameof(ContextLabel));
    }

    /// <summary>Raised after a preset is added or renamed, so a flyout host can close.</summary>
    public event Action? PresetCommitted;

    /// <summary>Every preset in stored order - the same objects <see cref="TranslationOptions.Presets"/> holds.</summary>
    public ObservableCollection<TranslationPreset> Items { get; }

    [ObservableProperty] private TranslationPreset? selectedPreset;
    [ObservableProperty] private string newPresetName = "";
    [ObservableProperty] private bool deleteArmed;

    public bool HasPreset => SelectedPreset is not null;
    public bool HasContext => !string.IsNullOrEmpty(Context);

    public string DeleteText => DeleteArmed ? Loc.T("SettingsVM_Presets_ConfirmDelete") : Loc.T("SettingsVM_Presets_Delete");
    public string DeleteTip => DeleteArmed
        ? Loc.T("SettingsVM_Presets_DeleteTipArmed")
        : Loc.T("SettingsVM_Presets_DeleteTip");
    public string DeleteAutomationName => DeleteArmed
        ? Loc.T("SettingsVM_Presets_DeleteArmedAuto", SelectedPreset?.Name)
        : Loc.T("SettingsVM_Presets_DeleteAuto");

    /// <summary>Names the context box after the preset it currently edits.</summary>
    public string ContextLabel => SelectedPreset is { } preset
        ? Loc.T("SettingsVM_Presets_ContextForPreset", preset.Name)
        : Loc.T("SettingsVM_Presets_ContextDefault");

    public string? Context
    {
        get => SelectedPreset?.Context ?? settings.Options.Context;
        set
        {
            var text = value ?? "";
            if (SelectedPreset is { } preset)
            {
                if (preset.Context == text) return;
                Mutate(_ => preset.Context = text);
            }
            else
            {
                if (settings.Options.Context == text) return;
                Mutate(s => s.Options.Context = text);
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasContext));
            ClearContextCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>True when a preset is selected and the live options differ from its bundle.</summary>
    public bool IsModified
    {
        get
        {
            if (SelectedPreset is not { } preset) return false;
            var o = settings.Options;
            return o.Formality != preset.Formality || o.Complexity != preset.Complexity || o.Style != preset.Style
                || o.SpeakerGender != preset.SpeakerGender || o.AddresseeGender != preset.AddresseeGender;
        }
    }

    partial void OnSelectedPresetChanged(TranslationPreset? value)
    {
        DeleteArmed = false;
        // the Settings tab only manages presets: picking a row there to rename or move it must not
        // rewrite the live options or the active preset of the window that is translating
        if (!manageOnly)
        {
            if (value is { } preset)
            {
                // selecting applies the preset's whole option bundle; the id (not the name) is what
                // persists, so a later rename cannot silently deselect it. The bundle goes through the
                // one write path, so it is applied and saved in the same step.
                ApplyPreset(preset);
            }
            else
            {
                Mutate(s => s.Options.Preset = ""); // clearing leaves the option values alone
            }
        }
        OnPropertyChanged(nameof(Context));
        OnPropertyChanged(nameof(HasContext));
        OnPropertyChanged(nameof(ContextLabel));
        OnPropertyChanged(nameof(HasPreset));
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(DeleteAutomationName));
        ClearContextCommand.NotifyCanExecuteChanged();
        ClearPresetCommand.NotifyCanExecuteChanged();
        RestorePresetCommand.NotifyCanExecuteChanged();
        UpdatePresetCommand.NotifyCanExecuteChanged();
        DeletePresetCommand.NotifyCanExecuteChanged();
        RenamePresetCommand.NotifyCanExecuteChanged();
        NotifyMoveCommands();
    }

    void ApplyPreset(TranslationPreset preset)
    {
        Mutate(s =>
        {
            s.Options.Formality = preset.Formality;
            s.Options.Complexity = preset.Complexity;
            s.Options.Style = preset.Style;
            s.Options.SpeakerGender = preset.SpeakerGender;
            s.Options.AddresseeGender = preset.AddresseeGender;
            s.Options.Preset = preset.Id;
        });
        optionsApplied?.Invoke(); // the chrome combos repaint from the settings they now hold
    }

    partial void OnNewPresetNameChanged(string value)
    {
        AddPresetCommand.NotifyCanExecuteChanged();
        RenamePresetCommand.NotifyCanExecuteChanged();
    }

    partial void OnDeleteArmedChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteText));
        OnPropertyChanged(nameof(DeleteTip));
        OnPropertyChanged(nameof(DeleteAutomationName));
    }

    // hotkeys (Ctrl+1..9, Ctrl+P) reach the picker even when the options panel is hidden
    public void SelectIndex(int index)
    {
        if (index >= 0 && index < Items.Count)
        {
            SelectedPreset = Items[index];
            report?.Invoke(Loc.T("VM_Preset_Activated", SelectedPreset.Name));
        }
    }

    public void CycleNext()
    {
        if (Items.Count == 0) return;
        var i = SelectedPreset is { } selected ? Items.IndexOf(selected) : -1;
        SelectedPreset = Items[(i + 1) % Items.Count]; // IndexOf -1 (nothing selected) wraps to the first
        report?.Invoke(Loc.T("VM_Preset_Activated", SelectedPreset.Name));
    }

    /// <summary>Re-reads the settings list (another window may have edited it) and re-resolves the selection.
    /// Items updates in place - a Reset would null the Settings tab's bound ListBox selection (#0049 class).</summary>
    public void Reload()
    {
        CollectionSync.InPlace(Items, settings.Options.Presets); // in place: a Reset would null the bound selection (#0049)
        SelectedPreset = settings.Options.ActivePreset;
        // a rename or an edit in the other window leaves the label stale when the selection object is unchanged
        OnPropertyChanged(nameof(Context));
        OnPropertyChanged(nameof(HasContext));
        OnPropertyChanged(nameof(ContextLabel));
        OnPropertyChanged(nameof(IsModified));
        ClearContextCommand.NotifyCanExecuteChanged();
        UpdatePresetCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The chrome edited an option by hand - the marker is computed, so just republish it.</summary>
    public void NoteOptionsEdited()
    {
        OnPropertyChanged(nameof(IsModified));
        UpdatePresetCommand.NotifyCanExecuteChanged();
    }

    bool CanAddPreset => !string.IsNullOrWhiteSpace(NewPresetName);
    bool CanRenamePreset => SelectedPreset is not null && !string.IsNullOrWhiteSpace(NewPresetName);
    bool CanUpdatePreset => !manageOnly && IsModified;

    /// <summary>Stores the live context and tone options under a new unique name. The live options go in,
    /// not the preset defaults: selecting the new row applies its bundle, so defaults here would wipe
    /// the user's settings (#0078).</summary>
    [RelayCommand(CanExecute = nameof(CanAddPreset))]
    void AddPreset()
    {
        var name = NewPresetName.Trim();
        if (Items.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            report?.Invoke(Loc.T("SettingsVM_Presets_DuplicateName"));
            return;
        }
        var o = settings.Options;
        var preset = new TranslationPreset
        {
            Name = name,
            Context = manageOnly ? (o.Context ?? "") : (Context ?? ""),
            Formality = o.Formality,
            Complexity = o.Complexity,
            Style = o.Style,
            SpeakerGender = o.SpeakerGender,
            AddresseeGender = o.AddresseeGender,
        };
        Items.Add(preset);
        settings.Options.Presets.Add(preset);
        NewPresetName = "";
        DeleteArmed = false;
        SelectedPreset = preset;
        TrySave();
        PresetCommitted?.Invoke();
    }

    /// <summary>Saves the live tone options back into the selected preset in place, preserving its id and name.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdatePreset))]
    void UpdatePreset()
    {
        if (SelectedPreset is not { } preset || !IsModified) return;
        var o = settings.Options;
        preset.Formality = o.Formality;
        preset.Complexity = o.Complexity;
        preset.Style = o.Style;
        preset.SpeakerGender = o.SpeakerGender;
        preset.AddresseeGender = o.AddresseeGender;
        DeleteArmed = false;
        OnPropertyChanged(nameof(IsModified));
        UpdatePresetCommand.NotifyCanExecuteChanged();
        if (TrySave())
            report?.Invoke(Loc.T("VM_Preset_Updated", preset.Name));
        PresetCommitted?.Invoke();
    }

    /// <summary>Renames in place: the id (what settings.json references) and the selection survive.</summary>
    [RelayCommand(CanExecute = nameof(CanRenamePreset))]
    void RenamePreset()
    {
        if (SelectedPreset is not { } preset) return;
        var name = NewPresetName.Trim();
        if (Items.Any(p => !ReferenceEquals(p, preset) && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            report?.Invoke(Loc.T("SettingsVM_Presets_DuplicateName"));
            return;
        }
        preset.Name = name;
        NewPresetName = "";
        OnPropertyChanged(nameof(ContextLabel));
        TrySave();
        PresetCommitted?.Invoke();
    }

    /// <summary>Deleting is not undoable, so the first click only arms the button.</summary>
    [RelayCommand(CanExecute = nameof(HasPreset))]
    void DeletePreset()
    {
        if (SelectedPreset is not { } preset) return;
        if (!DeleteArmed)
        {
            DeleteArmed = true;
            return;
        }

        // Update the backing list before Items so CollectionChanged subscribers read consistent state.
        settings.Options.Presets.Remove(preset);
        if (string.Equals(settings.QuickTranslatePresetId, preset.Id, StringComparison.Ordinal))
            settings.QuickTranslatePresetId = "";
        if (manageOnly && string.Equals(settings.Options.Preset, preset.Id, StringComparison.Ordinal))
            settings.Options.Preset = "";
        Items.Remove(preset);
        DeleteArmed = false;
        SelectedPreset = null;
        TrySave();
    }

    [RelayCommand(CanExecute = nameof(HasPreset))]
    void ClearPreset()
    {
        DeleteArmed = false;
        SelectedPreset = null;
    }

    [RelayCommand(CanExecute = nameof(HasContext))]
    void ClearContext() => Context = "";

    /// <summary>Re-applies the selected preset's option bundle when options were edited by hand.</summary>
    [RelayCommand(CanExecute = nameof(HasPreset))]
    void RestorePreset()
    {
        if (SelectedPreset is not { } preset) return;
        ApplyPreset(preset);
        OnPropertyChanged(nameof(IsModified));
        UpdatePresetCommand.NotifyCanExecuteChanged();
    }

    bool CanMoveUp => CollectionSync.CanMove(Items, SelectedPreset, -1);

    bool CanMoveDown => CollectionSync.CanMove(Items, SelectedPreset, 1);

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    void MoveDown() => Move(1);

    void Move(int delta)
    {
        if (SelectedPreset is not { } preset) return;
        // Items and the settings list hold the same objects in the same order, so both move together
        if (!CollectionSync.MoveItem(Items, settings.Options.Presets, preset, delta)) return;
        SelectedPreset = preset; // the bound picker can still drop SelectedItem on Move - re-assert it
        NotifyMoveCommands();
        TrySave();
    }

    void NotifyMoveCommands()
    {
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    public string ToJson() => PresetTransfer.Serialize(Items);

    /// <summary>Adds entries whose id is unknown and whose name is free (ignore case); returns how many landed.</summary>
    public int MergeJson(string json)
    {
        var entries = PresetTransfer.ParseNewEntries(json, settings.Options.Presets);
        foreach (var entry in entries)
        {
            settings.Options.Presets.Add(entry);
            Items.Add(entry);
        }
        if (entries.Count > 0) TrySave();
        return entries.Count;
    }

    /// <summary>The one write path for a settings-owned value: apply and save in the same step, so a
    /// crash cannot lose the change. A failed save is reported, never thrown out of a setter.</summary>
    void Mutate(Action<AppSettings> apply)
    {
        var failed = false;
        settingsService.TryMutate(apply, Loc.T("SettingsVM_Presets_SaveFailedPrefix"), msg => { failed = true; report?.Invoke(msg); });
        if (!failed) onSaved?.Invoke();
    }

    /// <summary>A save that fails (locked file, full disk) is reported, never thrown out of a command.</summary>
    bool TrySave()
    {
        var failed = false;
        settingsService.TrySave(Loc.T("SettingsVM_Presets_SaveFailedPrefix"), msg => { failed = true; report?.Invoke(msg); });
        if (!failed) onSaved?.Invoke();
        return !failed;
    }
}
