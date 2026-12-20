using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;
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

    public string DeleteText => DeleteArmed ? Loc.T("SettingsVM_Profiles_ConfirmDelete") : Loc.T("SettingsVM_Profiles_Delete");
    public string RemovePasswordText => PasswordArmed ? Loc.T("SettingsVM_Profiles_ConfirmRemove") : Loc.T("SettingsVM_Profiles_RemovePassword");

    // the armed button means "click again": the accessible name must say that, with the target profile
    public string DeleteAutomationName => DeleteArmed
        ? Loc.T("SettingsVM_Profiles_DeleteArmedAuto", Selected?.Name)
        : Loc.T("SettingsVM_Profiles_DeleteAuto");
    public string RemovePasswordAutomationName => PasswordArmed
        ? Loc.T("SettingsVM_Profiles_RemovePasswordArmedAuto", Selected?.Name)
        : Loc.T("SettingsVM_Profiles_RemovePasswordAuto");

    public bool HasSelected => Selected is not null;

    // multi-select: the list can hold several rows; the single-row inspector is for exactly one, bulk actions for more
    List<ProfileRow> multi = [];
    [ObservableProperty] private bool bulkDeleteArmed;
    public bool IsMultiSelected => multi.Count > 1;
    public bool ShowInspector => HasSelected && !IsMultiSelected;
    public string BulkTitle => Loc.T("SettingsVM_Profiles_BulkTitle", multi.Count);
    public string BulkDeleteText => BulkDeleteArmed
        ? Loc.T("SettingsVM_Profiles_BulkConfirmDelete", DeletableCount)
        : Loc.T("SettingsVM_Profiles_BulkDelete", DeletableCount);
    int DeletableCount => multi.Count(IsBulkDeletable);
    public bool CanBulkDelete => DeletableCount > 0;

    static bool IsBulkDeletable(ProfileRow r) => r is { IsDefault: false, IsRunning: false, Running: false, IsLaunchDefault: false };

    /// <summary>The list's full selection (the view pushes it on every selection change).</summary>
    public void SetSelection(IEnumerable<ProfileRow> rows)
    {
        if (IsReconcilingRows) return;
        multi = rows.ToList();
        BulkDeleteArmed = false;
        NotifyMulti();
    }

    void NotifyMulti()
    {
        Notify(nameof(IsMultiSelected), nameof(ShowInspector), nameof(BulkTitle),
            nameof(BulkDeleteText), nameof(CanBulkDelete));
    }

    partial void OnBulkDeleteArmedChanged(bool value) => Notify(nameof(BulkDeleteText));
    public string SelectedName => Selected?.Name ?? "";
    public string SelectedDir => Selected?.Dir ?? "";
    public string SelectedSubtitle => Selected?.Subtitle ?? "";
    public string SelectedHeader => Selected is { } row ? row.Name : Loc.T("SettingsVM_Profiles_SelectedHeaderFallback");
    public bool SelectedIsRunning => Selected is { IsRunning: true };
    public bool SelectedIsRunningElsewhere => Selected is { Running: true };
    public bool SelectedIsLaunchDefault => Selected is { IsLaunchDefault: true };
    public bool SelectedIsProtected => Selected is { IsProtected: true };
    public bool SelectedIsUnprotected => Selected is { IsProtected: false };
    public MaterialIconKind SelectedAvatarIcon => Selected?.AvatarIcon ?? MaterialIconKind.AccountOutline;
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);
    public MaterialIconKind StatusIcon => StatusIsError ? MaterialIconKind.AlertCircleOutline : MaterialIconKind.CheckCircleOutline;
    public bool CanManagePassword => Selected is { Running: false };
    public bool CanResetSelected => Selected is { IsRunning: false, Running: false, IsProtected: true };
    public bool CanCloneSelected => Selected is { Running: false };
    public bool CanSwitchSelected => Selected is { IsRunning: false, Running: false };
    public bool CanFocusSelected => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && Selected is { Running: true };
    public bool CanOpenNewSelected => Selected is { IsRunning: false, Running: false };
    public bool CanSetDefaultSelected => Selected is { IsLaunchDefault: false };
    public bool CanModifySelected => Selected is { IsDefault: false, IsRunning: false, Running: false };
    public bool CanDeleteSelected => CanModifySelected && Selected is { IsLaunchDefault: false };
    public bool ShowCannotModify => Selected is not null && !CanModifySelected;
    public bool ShowDeleteBlocked => CanModifySelected && Selected is { IsLaunchDefault: true };

    public string CannotModifyReason => Selected switch
    {
        { IsDefault: true } => Loc.T("SettingsVM_Profiles_CannotModifyDefault"),
        { IsRunning: true } => Loc.T("SettingsVM_Profiles_CannotModifyRunningHere"),
        { Running: true } => Loc.T("SettingsVM_Profiles_CannotModifyRunningElsewhere"),
        _ => ""
    };

    public string NewNameHint => ValidateNameHint(NewName);
    public bool HasNewNameHint => NewNameHint.Length > 0;
    public bool CanCreateNew => IsValidUnusedName(NewName);

    public string RenameNameHint => CanModifySelected ? ValidateRenameHint(RenameName) : "";
    public bool HasRenameNameHint => RenameNameHint.Length > 0;
    public bool CanRenameSelected => CanModifySelected && IsValidUnusedName(RenameName);

    public string CloneNameHint => ValidateNameHint(CloneName);
    public bool HasCloneNameHint => CloneNameHint.Length > 0;
    public bool CanConfirmClone => CanCloneSelected && IsValidUnusedName(CloneName);

    string ValidateRenameHint(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return "";
        if (Selected is { } row && Profiles.NameEquals(trimmed, row.Name)) return "";
        return ValidateNameHint(trimmed);
    }

    string ValidateNameHint(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return "";
        if (Rows.Any(r => Profiles.NameEquals(r.Name, trimmed)))
            return Loc.T("SettingsVM_Profiles_NameAlreadyExists", trimmed);
        if (!Profiles.IsValidName(trimmed))
            return Loc.T("SettingsVM_Profiles_NameInvalid");
        return "";
    }

    bool IsValidUnusedName(string input) =>
        input.Trim() is { Length: > 0 } trimmed
        && Profiles.IsValidName(trimmed)
        && !Rows.Any(r => Profiles.NameEquals(r.Name, trimmed));

    public string ProfileCountText => Loc.Plural("SettingsVM_Profiles_CountOne", "SettingsVM_Profiles_CountMany", Rows.Count);

    readonly IProfileSwitcher? profileSwitcher;
    bool refreshingLanguage;
    bool reconcilingRows;

    internal bool IsReconcilingRows => refreshingLanguage || reconcilingRows;
    internal IReadOnlyList<ProfileRow> SelectedRows => multi;
    internal event Action? SelectionReconciled;

    public ProfilesViewModel(IProfileSwitcher? profileSwitcher = null) : this(refresh: true, profileSwitcher) { }

    internal ProfilesViewModel(bool refresh, IProfileSwitcher? profileSwitcher = null)
    {
        this.profileSwitcher = profileSwitcher;
        if (refresh) Refresh();
        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
    }

    void RefreshLocalized()
    {
        var prevName = Selected?.Name;
        var prevMulti = multi.Count > 0 ? multi.ToList() : null;
        refreshingLanguage = true;
        try
        {
            for (var i = 0; i < Rows.Count; i++)
                Rows[i] = Rows[i] with { };
            if (prevMulti is not null)
            {
                var reconciled = new List<ProfileRow>(prevMulti.Count);
                foreach (var prev in prevMulti)
                {
                    if (Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, prev.Name)) is { } match &&
                        !reconciled.Any(r => Profiles.NameEquals(r.Name, match.Name)))
                        reconciled.Add(match);
                }
                multi = reconciled;
            }
            if (prevName is not null)
                Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, prevName));
            SelectionReconciled?.Invoke();
        }
        finally
        {
            refreshingLanguage = false;
        }
        Notify(nameof(DeleteText), nameof(RemovePasswordText),
            nameof(DeleteAutomationName), nameof(RemovePasswordAutomationName),
            nameof(SelectedHeader), nameof(SelectedSubtitle), nameof(CannotModifyReason),
            nameof(BulkTitle), nameof(BulkDeleteText),
            nameof(NewNameHint), nameof(RenameNameHint), nameof(CloneNameHint), nameof(ProfileCountText));
    }

    partial void OnNewNameChanged(string value)
    {
        Notify(nameof(NewNameHint));
        Notify(nameof(HasNewNameHint));
        Notify(nameof(CanCreateNew));
    }

    partial void OnRenameNameChanged(string value)
    {
        Notify(nameof(RenameNameHint));
        Notify(nameof(HasRenameNameHint));
        Notify(nameof(CanRenameSelected));
    }

    partial void OnCloneNameChanged(string value)
    {
        Notify(nameof(CloneNameHint));
        Notify(nameof(HasCloneNameHint));
        Notify(nameof(CanConfirmClone));
    }

    partial void OnStatusChanged(string value) => Notify(nameof(HasStatus));

    partial void OnStatusIsErrorChanged(bool value) => Notify(nameof(StatusIcon));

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
        if (refreshingLanguage || reconcilingRows) return;
        // a new selection must never inherit the armed state aimed at the previous one
        DeleteArmed = false;
        PasswordArmed = false;
        IsCloning = false;
        CloneName = "";
        RenameName = value?.Name ?? ""; // the rename field starts from the row's current name
        NotifySelectedProperties();
    }

    internal void DisarmActions(bool keepDelete = false, bool keepPassword = false, bool keepBulkDelete = false)
    {
        if (!keepDelete) DeleteArmed = false;
        if (!keepPassword) PasswordArmed = false;
        if (!keepBulkDelete) BulkDeleteArmed = false;
    }

    void NotifySelectedProperties()
    {
        Notify(nameof(DeleteAutomationName));
        Notify(nameof(RemovePasswordAutomationName));
        Notify(nameof(HasSelected));
        Notify(nameof(ShowInspector));
        Notify(nameof(SelectedName));
        Notify(nameof(SelectedDir));
        Notify(nameof(SelectedSubtitle));
        Notify(nameof(SelectedHeader));
        Notify(nameof(SelectedIsRunning));
        Notify(nameof(SelectedIsRunningElsewhere));
        Notify(nameof(SelectedIsLaunchDefault));
        Notify(nameof(SelectedIsProtected));
        Notify(nameof(SelectedIsUnprotected));
        Notify(nameof(SelectedAvatarIcon));
        Notify(nameof(CanManagePassword));
        Notify(nameof(CanResetSelected));
        Notify(nameof(CanCloneSelected));
        Notify(nameof(CanConfirmClone));
        Notify(nameof(CanSwitchSelected));
        Notify(nameof(CanFocusSelected));
        Notify(nameof(CanOpenNewSelected));
        Notify(nameof(CanSetDefaultSelected));
        Notify(nameof(CanModifySelected));
        Notify(nameof(CanRenameSelected));
        Notify(nameof(RenameNameHint));
        Notify(nameof(HasRenameNameHint));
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
        var previousMulti = multi.Count > 0 ? multi.ToList() : null;
        var rebuilt = previousName is null || !wanted.Any(r => Profiles.NameEquals(r.Name, previousName));
        reconcilingRows = true;
        try
        {
            // in place: a Reset would null the bound SelectedItem (#0049); records compare by value, so IndexOf matches
            CollectionSync.InPlace(Rows, wanted);
            List<ProfileRow>? reconciled = null;
            if (previousMulti is not null)
            {
                reconciled = new List<ProfileRow>(previousMulti.Count);
                foreach (var prev in previousMulti)
                {
                    if (Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, prev.Name)) is { } match &&
                        !reconciled.Any(r => Profiles.NameEquals(r.Name, match.Name)))
                        reconciled.Add(match);
                }
                multi = reconciled;
            }
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, previousName))
                ?? reconciled?.FirstOrDefault()
                ?? Rows.FirstOrDefault();
            if (rebuilt)
            {
                // the selected row vanished or was initialized: clear stale clone/rename drafts for the new selection
                IsCloning = false;
                CloneName = "";
                RenameName = Selected?.Name ?? "";
            }
            SelectionReconciled?.Invoke();
        }
        finally
        {
            reconcilingRows = false;
        }
        DeleteArmed = false;
        BulkDeleteArmed = false;
        PasswordArmed = false;
        NotifyMulti();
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
        public bool CanFocus => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && Running;
        public bool IsFree => !IsRunning && !Running;

        public MaterialIconKind AvatarIcon => (IsRunning, Running, IsProtected) switch
        {
            (true, _, _) => MaterialIconKind.AccountCheckOutline,
            (_, true, _) => MaterialIconKind.ApplicationOutline,
            (_, _, true) => MaterialIconKind.ShieldLockOutline,
            _ => MaterialIconKind.AccountOutline,
        };

        public string Subtitle => (IsDefault, IsRunning, Running, IsLaunchDefault, IsProtected) switch
        {
            (_, true, _, _, true) => Loc.T("SettingsVM_Profiles_Subtitle_ActiveHereProtected"),
            (_, true, _, _, false) => Loc.T("SettingsVM_Profiles_Subtitle_ActiveHere"),
            (_, _, true, _, true) => Loc.T("SettingsVM_Profiles_Subtitle_OpenElsewhereProtected"),
            (_, _, true, _, false) => Loc.T("SettingsVM_Profiles_Subtitle_OpenElsewhere"),
            (true, _, _, _, true) => Loc.T("SettingsVM_Profiles_Subtitle_BuiltInProtected"),
            (true, _, _, _, false) => Loc.T("SettingsVM_Profiles_Subtitle_BuiltIn"),
            (false, _, _, true, true) => Loc.T("SettingsVM_Profiles_Subtitle_LaunchDefaultProtected"),
            (false, _, _, true, false) => Loc.T("SettingsVM_Profiles_Subtitle_LaunchDefault"),
            (false, _, _, false, true) => Loc.T("SettingsVM_Profiles_Subtitle_CustomProtected"),
            _ => Loc.T("SettingsVM_Profiles_Subtitle_Custom"),
        };
    }
}
