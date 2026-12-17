using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.ViewModels;

/// <summary>
/// The profiles tab: the named data directories and the create / rename / delete / switch actions.
/// Switching swaps the profile in-process via App.SwitchProfileAsync - no relaunch.
/// </summary>
public sealed partial class ProfilesViewModel : Observable
{
    [ObservableProperty] private string newName = "";
    [ObservableProperty] private string renameName = "";
    [ObservableProperty] private string cloneName = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private bool statusIsError;
    [ObservableProperty] private ProfileRow? selected;
    [ObservableProperty] private bool deleteArmed;
    [ObservableProperty] private bool passwordArmed;
    [ObservableProperty] private bool isCloning;

    public ObservableCollection<ProfileRow> Rows { get; } = [];

    public string DeleteText => DeleteArmed ? "Confirm delete" : "Delete";
    public string RemovePasswordText => PasswordArmed ? "Confirm remove" : "Remove password";

    // the armed button means "click again": the accessible name must say that, with the target profile
    public string DeleteAutomationName => DeleteArmed ? $"Delete {Selected?.Name} - click again to confirm" : "Delete profile";
    public string RemovePasswordAutomationName => PasswordArmed
        ? $"Remove password from {Selected?.Name} - click again to confirm"
        : "Remove profile password";

    public bool HasSelected => Selected is not null;
    public string SelectedName => Selected?.Name ?? "";
    public string SelectedDir => Selected?.Dir ?? "";
    public string SelectedSubtitle => Selected?.Subtitle ?? "";
    public string SelectedHeader => Selected is { } row ? row.Name : "Selected profile";
    public bool SelectedIsProtected => Selected is { IsProtected: true };
    public bool SelectedIsUnprotected => Selected is { IsProtected: false };
    public bool CanManagePassword => Selected is { Running: false };
    public bool CanResetSelected => Selected is { IsRunning: false, Running: false, IsProtected: true };
    public bool CanCloneSelected => Selected is { Running: false };
    public bool CanSwitchSelected => Selected is { IsRunning: false, Running: false };
    public bool CanFocusSelected => Selected is { Running: true };
    public bool CanOpenNewSelected => Selected is { IsRunning: false, Running: false };
    public bool CanSetDefaultSelected => Selected is { IsLaunchDefault: false };
    public bool CanModifySelected => Selected is { IsDefault: false, IsRunning: false, Running: false };
    public bool CanDeleteSelected => CanModifySelected && Selected is { IsLaunchDefault: false };
    public bool ShowCannotModify => Selected is not null && !CanModifySelected;
    public bool ShowDeleteBlocked => CanModifySelected && Selected is { IsLaunchDefault: true };

    public string CannotModifyReason => Selected switch
    {
        { IsDefault: true } => "The built-in default profile cannot be renamed or deleted.",
        { IsRunning: true } => "Switch to another profile before renaming or deleting this one.",
        { Running: true } => "Close the other window using this profile before renaming or deleting it.",
        _ => ""
    };

    public string NewNameHint => ValidateNameHint(NewName);
    public bool HasNewNameHint => NewNameHint.Length > 0;
    public bool CanCreateNew => IsValidUnusedName(NewName);

    public string CloneNameHint => ValidateNameHint(CloneName);
    public bool HasCloneNameHint => CloneNameHint.Length > 0;
    public bool CanConfirmClone => CanCloneSelected && IsValidUnusedName(CloneName);

    string ValidateNameHint(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return "";
        if (Rows.Any(r => Profiles.NameEquals(r.Name, trimmed)))
            return $"'{trimmed}' already exists.";
        if (!Profiles.IsValidName(trimmed))
            return "Use 1–32 letters, numbers, spaces, '.', '_', or '-' (not 'default').";
        return "";
    }

    bool IsValidUnusedName(string input) =>
        input.Trim() is { Length: > 0 } trimmed
        && Profiles.IsValidName(trimmed)
        && !Rows.Any(r => Profiles.NameEquals(r.Name, trimmed));

    public string ProfileCountText => Rows.Count == 1 ? "1 profile" : $"{Rows.Count} profiles";

    readonly IProfileSwitcher? profileSwitcher;

    public ProfilesViewModel(IProfileSwitcher? profileSwitcher = null) : this(refresh: true, profileSwitcher) { }

    internal ProfilesViewModel(bool refresh, IProfileSwitcher? profileSwitcher = null)
    {
        this.profileSwitcher = profileSwitcher;
        if (refresh) Refresh();
    }

    partial void OnNewNameChanged(string value)
    {
        Notify(nameof(NewNameHint));
        Notify(nameof(HasNewNameHint));
        Notify(nameof(CanCreateNew));
    }

    partial void OnCloneNameChanged(string value)
    {
        Notify(nameof(CloneNameHint));
        Notify(nameof(HasCloneNameHint));
        Notify(nameof(CanConfirmClone));
    }

    partial void OnDeleteArmedChanged(bool value)
    {
        Notify(nameof(DeleteText));
        Notify(nameof(DeleteAutomationName));
    }

    partial void OnPasswordArmedChanged(bool value)
    {
        Notify(nameof(RemovePasswordText));
        Notify(nameof(RemovePasswordAutomationName));
    }

    partial void OnSelectedChanged(ProfileRow? value)
    {
        // a new selection must never inherit the armed state aimed at the previous one
        DeleteArmed = false;
        PasswordArmed = false;
        IsCloning = false;
        CloneName = "";
        RenameName = value?.Name ?? ""; // the rename field starts from the row's current name
        NotifySelectedProperties();
    }

    void NotifySelectedProperties()
    {
        Notify(nameof(DeleteAutomationName));
        Notify(nameof(RemovePasswordAutomationName));
        Notify(nameof(HasSelected));
        Notify(nameof(SelectedName));
        Notify(nameof(SelectedDir));
        Notify(nameof(SelectedSubtitle));
        Notify(nameof(SelectedHeader));
        Notify(nameof(SelectedIsProtected));
        Notify(nameof(SelectedIsUnprotected));
        Notify(nameof(CanManagePassword));
        Notify(nameof(CanResetSelected));
        Notify(nameof(CanCloneSelected));
        Notify(nameof(CanConfirmClone));
        Notify(nameof(CanSwitchSelected));
        Notify(nameof(CanFocusSelected));
        Notify(nameof(CanOpenNewSelected));
        Notify(nameof(CanSetDefaultSelected));
        Notify(nameof(CanModifySelected));
        Notify(nameof(CanDeleteSelected));
        Notify(nameof(ShowCannotModify));
        Notify(nameof(ShowDeleteBlocked));
        Notify(nameof(CannotModifyReason));
    }

    /// <summary>One status line: red only when <paramref name="error"/> (a refusal or a failed action), muted otherwise.</summary>
    internal void Say(string text, bool error = false)
    {
        Status = text;
        StatusIsError = error;
    }

    int refreshGeneration;

    /// <summary>Reloads the rows from disk and keeps the selection by name when it survives.</summary>
    public void Refresh()
    {
        refreshGeneration++;
        ApplyRows(BuildRows());
    }

    /// <summary>Reloads the rows off the UI thread so disk enumeration and instance probes never freeze the dialog.</summary>
    public async Task RefreshAsync()
    {
        var gen = ++refreshGeneration;
        var wanted = await Task.Run(BuildRows);
        if (gen != refreshGeneration) return;
        ApplyRows(wanted);
    }

    static List<ProfileRow> BuildRows()
    {
        var baseDir = Profiles.BaseDir;
        var entries = Profiles.List(baseDir);
        var active = Profiles.ActiveName(baseDir, entries);
        var currentDir = AppSettings.Dir;
        return entries
            .Select(e => new ProfileRow(
                e.Name,
                e.Dir,
                e.IsDefault,
                Profiles.NameEquals(e.Name, active),
                Profiles.SameDir(e.Dir, currentDir),
                Profiles.HeldByOtherInstance(e.Dir),
                HistoryCrypto.IsPasswordProtected(e.Dir),
                Directory.Exists(e.Dir)))
            .ToList();
    }

    void ApplyRows(List<ProfileRow> wanted)
    {
        var previousName = Selected?.Name;
        // in place: a Reset would null the bound SelectedItem (#0049); records compare by value, so IndexOf matches
        CollectionSync.InPlace(Rows, wanted);
        var rebuilt = previousName is null || !wanted.Any(r => Profiles.NameEquals(r.Name, previousName));
        Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, previousName)) ?? Rows.FirstOrDefault();
        if (rebuilt) RenameName = Selected?.Name ?? ""; // the row list changed: the field must name the row that is selected now
        DeleteArmed = false;
        PasswordArmed = false;
        NotifySelectedProperties();
        Notify(nameof(NewNameHint));
        Notify(nameof(HasNewNameHint));
        Notify(nameof(CanCreateNew));
        Notify(nameof(ProfileCountText));
    }

    /// <summary>One profile as the list shows it; record equality keeps Refresh() from churning the list.
    /// IsLaunchDefault = the active-profile pointer (what a plain launch opens), IsRunning = the dir
    /// this instance uses - a row can be both, and they are deliberately separate markers.</summary>
    public sealed record ProfileRow(
        string Name,
        string Dir,
        bool IsDefault,
        bool IsLaunchDefault,
        bool IsRunning,
        bool Running,
        bool IsProtected = false,
        bool HasData = false)
    {
        public bool CanSwitch => !IsRunning && !Running;
        public bool CanFocus => Running;
        public bool IsFree => !IsRunning && !Running;

        public string Subtitle => (IsDefault, IsRunning, Running, IsLaunchDefault, IsProtected) switch
        {
            (_, true, _, _, true) => "Active in this window · Password protected",
            (_, true, _, _, false) => "Active in this window",
            (_, _, true, _, true) => "Open in another window · Password protected",
            (_, _, true, _, false) => "Open in another window",
            (true, _, _, _, true) => "Built-in workspace · Password protected",
            (true, _, _, _, false) => "Built-in workspace",
            (false, _, _, true, true) => "Opens on plain launch · Password protected",
            (false, _, _, true, false) => "Opens on plain launch",
            (false, _, _, false, true) => "Custom workspace · Password protected",
            _ => "Custom workspace",
        };
    }
}
