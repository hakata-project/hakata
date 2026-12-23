using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.ViewModels;

public sealed partial class ProfilesViewModel
{
    /// <summary>True (after a refusal message) while a hot profile swap is mid-flight.</summary>
    bool Switching()
    {
        // mid-swap the outgoing profile's guard is still this process's: act on nothing until it settles
        if (profileSwitcher?.IsSwitching == true)
        {
            Say(Loc.T("SettingsVM_Profiles_SwitchInProgress"), error: true);
            return true;
        }
        return false;
    }

    /// <summary>The selected row, or null (after "select a profile first") when nothing is picked.</summary>
    ProfileRow? RequireSelected(bool say = true)
    {
        var row = Selected;
        if (row is null && say) Say(Loc.T("SettingsVM_Profiles_SelectFirst"), error: true);
        return row;
    }

    /// <summary>The three refusals Rename and Delete share: the built-in default, running here, running elsewhere.</summary>
    bool GuardRowUsable(ProfileRow row, bool isDelete)
    {
        if (row.IsDefault)
        {
            Say(Loc.T(isDelete ? "SettingsVM_Profiles_DefaultCannotDelete" : "SettingsVM_Profiles_DefaultCannotRename"), error: true);
            return false;
        }
        if (row.IsRunning) { Say(Loc.T("SettingsVM_Profiles_RunningHereRefusal", row.Name), error: true); return false; }
        if (row.Running) { Say(Loc.T("SettingsVM_Profiles_RunningElsewhereRefusal", row.Name), error: true); return false; }
        return true;
    }

    /// <summary>Runs a profile mutation, reports the outcome, refreshes the list.</summary>
    bool Guarded(Action action, string? successMessage = null)
    {
        var ok = false;
        try
        {
            action();
            Say(successMessage ?? "");
            ok = true;
        }
        catch (Exception ex)
        {
            Log.Warn("changing a profile failed", ex);
            Say(ex.Message, error: true);
        }
        Refresh();
        return ok;
    }

    bool EnsureValidTargetName(string name)
    {
        if (name.Length == 0 || !Profiles.IsValidName(name))
        {
            Say(Loc.T("SettingsVM_Profiles_NameInvalid"), error: true);
            return false;
        }
        if (Rows.Any(r => Profiles.NameEquals(r.Name, name)) ||
            Profiles.List(Profiles.BaseDir).Any(e => Profiles.NameEquals(e.Name, name)))
        {
            Say(Loc.T("SettingsVM_Profiles_NameAlreadyExists", name), error: true);
            return false;
        }
        return true;
    }

    [RelayCommand]
    void Create()
    {
        if (Switching()) return;
        DisarmActions();
        var created = NewName.Trim();
        if (!EnsureValidTargetName(created)) return;
        if (Guarded(() => { Profiles.Create(Profiles.BaseDir, created); NewName = ""; }, Loc.T("SettingsVM_Profiles_Created", created)))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, created));
    }

    [RelayCommand]
    void StartClone()
    {
        DisarmActions();
        if (RequireCloneableSource() is not { } row) return;
        CloneName = SuggestCloneName(row.Name);
        IsCloning = true;
        Say("");
    }

    [RelayCommand]
    void CancelClone()
    {
        DisarmActions();
        IsCloning = false;
        CloneName = "";
    }

    [RelayCommand]
    void Clone() => CloneSelectedWithKey(sourceDek: null, fallbackSourceSettings: null);

    internal bool CloneSelectedWithKey(
        byte[]? sourceDek,
        AppSettings? fallbackSourceSettings,
        bool sourceGuarded = false,
        Action? onCloned = null)
    {
        DisarmActions();
        if (RequireCloneableSource() is not { } row)
        {
            onCloned?.Invoke();
            return false;
        }
        var target = CloneName.Trim();
        if (!EnsureValidTargetName(target))
        {
            onCloned?.Invoke();
            return false;
        }
        var ok = Guarded(
            () =>
            {
                try { Profiles.CloneSettings(Profiles.BaseDir, row.Name, target, sourceDek, fallbackSourceSettings, sourceGuarded); }
                finally { onCloned?.Invoke(); }
            },
            Loc.T("SettingsVM_Profiles_Cloned", row.Name, target));
        if (ok)
        {
            IsCloning = false;
            CloneName = "";
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, target));
        }
        return ok;
    }

    string SuggestCloneName(string sourceName)
    {
        var baseLabel = sourceName.Length > 24 ? sourceName[..24].TrimEnd('.', ' ') : sourceName;
        var candidate = $"{baseLabel} copy";
        if (Profiles.IsValidName(candidate) && !Rows.Any(r => Profiles.NameEquals(r.Name, candidate)))
            return candidate;
        for (var i = 2; i < 100; i++)
        {
            var suffix = $" copy {i}";
            var stemMax = Math.Max(1, 32 - suffix.Length);
            var stem = (baseLabel.Length > stemMax ? baseLabel[..stemMax] : baseLabel).TrimEnd('.', ' ');
            candidate = $"{stem}{suffix}";
            if (Profiles.IsValidName(candidate) && !Rows.Any(r => Profiles.NameEquals(r.Name, candidate)))
                return candidate;
        }
        return "";
    }

    [RelayCommand]
    void Rename()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        DisarmActions();
        if (!GuardRowUsable(row, isDelete: false)) return;
        var nextName = RenameName.Trim();
        if (!EnsureValidTargetName(nextName)) return;
        if (Guarded(() => Profiles.Rename(Profiles.BaseDir, row.Name, nextName), Loc.T("SettingsVM_Profiles_Renamed", row.Name, nextName)))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, nextName));
    }

    [RelayCommand]
    void Delete()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        DisarmActions(keepDelete: true);
        if (!GuardRowUsable(row, isDelete: true)) { DeleteArmed = false; return; }
        if (row.IsLaunchDefault) { DeleteArmed = false; Say(Loc.T("SettingsVM_Profiles_DeleteBlockedLaunchDefault", row.Name), error: true); return; }
        if (!DeleteArmed)
        {
            DeleteArmed = true; // the folder goes away recursively: never on one click
            Say(Loc.T("SettingsVM_Profiles_DeleteConfirmPrompt", row.Name));
            return;
        }
        Guarded(() => Profiles.Delete(Profiles.BaseDir, row.Name), Loc.T("SettingsVM_Profiles_Deleted", row.Name));
    }

    /// <summary>Deletes every selected profile that may be deleted (not built-in, running, or the startup default); two clicks.</summary>
    [RelayCommand]
    void BulkDelete()
    {
        if (Switching()) return;
        DisarmActions(keepBulkDelete: true);
        var targets = multi.Where(IsBulkDeletable).ToList();
        if (targets.Count == 0) return;
        if (!BulkDeleteArmed)
        {
            BulkDeleteArmed = true;
            Say(Loc.Plural("SettingsVM_Profiles_BulkDeletePrompt", targets.Count));
            return;
        }
        var totalSelected = multi.Count;
        var deleted = 0;
        string? error = null;
        foreach (var row in targets)
        {
            try { Profiles.Delete(Profiles.BaseDir, row.Name); deleted++; }
            catch (Exception ex)
            {
                Log.Warn("deleting a profile failed", ex);
                error ??= ex.Message;
            }
        }
        var skipped = totalSelected - deleted;
        Refresh();
        if (error is not null)
        {
            Say(deleted > 0
                ? $"{Loc.Plural("SettingsVM_Profiles_BulkDeleted", deleted)} — {error}"
                : error, error: true);
        }
        else
        {
            Say(skipped > 0
                ? Loc.Plural("SettingsVM_Profiles_BulkDeletedSkipped", deleted, skipped)
                : Loc.Plural("SettingsVM_Profiles_BulkDeleted", deleted));
        }
    }

    [RelayCommand]
    async Task Switch()
    {
        await SwitchRowAsync(Selected);
    }

    [RelayCommand]
    async Task SwitchTo(ProfileRow? row)
    {
        if (row is null) return;
        Selected = row;
        if (row.Running)
        {
            FocusSelected();
            return;
        }
        await SwitchRowAsync(row);
    }

    async Task SwitchRowAsync(ProfileRow? row)
    {
        // the launch-default row is a valid switch target even while another profile runs:
        // switching to it is how the previous default becomes deletable
        if (row is null) return;
        DisarmActions();
        if (row.IsRunning) { Say(Loc.T("SettingsVM_Profiles_AlreadyUsingRow", row.Name), error: true); return; }
        if (profileSwitcher is { } switcher)
        {
            if (switcher.IsSwitching) return; // a double-tap lands here while the first switch runs: no false error
            Say(""); // a previous refusal must not linger under a switch that is running now
            var result = await switcher.SwitchProfileAsync(row.Name);
            if (result == ProfileSwitchResult.Failed) Say(Loc.T("SettingsVM_Profiles_SwitchFailed"), error: true);
        }
        Refresh();
    }

    ProfileRow? RequireCloneableSource()
    {
        if (Switching()) return null;
        if (RequireSelected() is not { } row) return null;
        if (row.Running)
        {
            Say(Loc.T("SettingsVM_Profiles_CloseOtherBeforeClone", row.Name), error: true);
            return null;
        }
        return row;
    }

    [RelayCommand]
    void FocusSelected()
    {
        DisarmActions();
        if (RequireSelected() is not { } row || !row.Running) return;
        FocusRow(row);
    }

    /// <summary>Makes the selected profile the one a plain launch opens (the active-profile pointer),
    /// without switching now - also fine for a profile running in another instance.</summary>
    [RelayCommand]
    void SetDefault()
    {
        if (Switching() || Selected is not { } row) return; // any existing profile can be the launch default, including the running one
        DisarmActions();
        Guarded(() => Profiles.SetActive(Profiles.BaseDir, row.Name),
            Loc.T("SettingsVM_Profiles_SetDefaultSuccess", row.Name));
    }

    /// <summary>Runs the selected profile in a second app instance (--profile: own mutex, pointer untouched).</summary>
    [RelayCommand]
    void OpenNew()
    {
        if (Switching()) return;
        DisarmActions();
        if (RequireSelected() is not { } row) return;
        if (row.IsRunning) { Say(Loc.T("SettingsVM_Profiles_AlreadyUsingThisWindow"), error: true); return; }
        if (row.Running) { FocusRow(row); return; }
        Relaunch.Self(profile: row.Name);
    }

    void FocusRow(ProfileRow row)
    {
        if (!Program.RaiseInstance(row.Dir))
        {
            Say(Loc.T("SettingsVM_Profiles_FocusFailed", row.Name), error: true);
            return;
        }
        Say(Loc.T("SettingsVM_Profiles_BroughtToFront", row.Name));
    }
}
