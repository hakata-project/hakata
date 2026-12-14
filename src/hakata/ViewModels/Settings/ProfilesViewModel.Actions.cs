using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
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
        if (Application.Current is App { IsSwitching: true })
        {
            Say("A profile switch is in progress — try again in a moment", error: true);
            return true;
        }
        return false;
    }

    /// <summary>The selected row, or null (after "select a profile first") when nothing is picked.</summary>
    ProfileRow? RequireSelected(bool say = true)
    {
        var row = Selected;
        if (row is null && say) Say("Select a profile first", error: true);
        return row;
    }

    /// <summary>The three refusals Rename and Delete share: the built-in default, running here, running elsewhere.</summary>
    bool GuardRowUsable(ProfileRow row, string verb)
    {
        if (row.IsDefault) { Say($"The default profile is the built-in one and cannot be {verb}", error: true); return false; }
        if (row.IsRunning) { Say($"This instance is running in '{row.Name}' — switch to another profile first", error: true); return false; }
        if (row.Running) { Say($"'{row.Name}' is running in another instance — close it there first", error: true); return false; }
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
        catch (Exception ex) { Say(ex.Message, error: true); }
        Refresh();
        return ok;
    }

    [RelayCommand]
    void Create()
    {
        if (Switching()) return;
        var created = NewName.Trim();
        if (Guarded(() => { Profiles.Create(Profiles.BaseDir, created); NewName = ""; }, $"Created profile '{created}'"))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, created));
    }

    [RelayCommand]
    void StartClone()
    {
        if (RequireCloneableSource() is not { } row) return;
        CloneName = SuggestCloneName(row.Name);
        IsCloning = true;
        Say("");
    }

    [RelayCommand]
    void CancelClone()
    {
        IsCloning = false;
        CloneName = "";
    }

    [RelayCommand]
    void Clone() => CloneSelectedWithKey(sourceDek: null, fallbackSourceSettings: null);

    internal bool CloneSelectedWithKey(byte[]? sourceDek, AppSettings? fallbackSourceSettings)
    {
        if (RequireCloneableSource() is not { } row) return false;
        var target = CloneName.Trim();
        var ok = Guarded(
            () => Profiles.CloneSettings(Profiles.BaseDir, row.Name, target, sourceDek, fallbackSourceSettings),
            $"Cloned settings & API keys from '{row.Name}' into '{target}'");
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
        if (!GuardRowUsable(row, "renamed")) return;
        var nextName = RenameName.Trim();
        if (Guarded(() => Profiles.Rename(Profiles.BaseDir, row.Name, nextName), $"Renamed '{row.Name}' to '{nextName}'"))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, nextName));
    }

    [RelayCommand]
    void Delete()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (!GuardRowUsable(row, "deleted")) return;
        if (row.IsLaunchDefault) { Say($"A plain launch opens '{row.Name}' — set another profile as the startup default before deleting it", error: true); return; }
        if (!DeleteArmed)
        {
            DeleteArmed = true; // the folder goes away recursively: never on one click
            Say($"Click Confirm delete again to remove '{row.Name}' and all its data");
            return;
        }
        Guarded(() => Profiles.Delete(Profiles.BaseDir, row.Name), $"Deleted profile '{row.Name}'");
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
        if (row.IsRunning) { Say($"This window is already using '{row.Name}'", error: true); return; }
        if (Application.Current is App app)
        {
            if (app.IsSwitching) return; // a double-tap lands here while the first switch runs: no false error
            Say(""); // a previous refusal must not linger under a switch that is running now
            var ok = await app.SwitchProfileAsync(row.Name);
            if (!ok) Say("Could not switch — the profile may be open in another window, or the unlock was cancelled", error: true);
        }
        Refresh();
    }

    ProfileRow? RequireCloneableSource()
    {
        if (Switching()) return null;
        if (RequireSelected() is not { } row) return null;
        if (row.Running)
        {
            Say($"Close the other window using '{row.Name}' before cloning it", error: true);
            return null;
        }
        return row;
    }

    [RelayCommand]
    void FocusSelected()
    {
        if (RequireSelected() is not { } row || !row.Running) return;
        FocusRow(row);
    }

    /// <summary>Makes the selected profile the one a plain launch opens (the active-profile pointer),
    /// without switching now — also fine for a profile running in another instance.</summary>
    [RelayCommand]
    void SetDefault()
    {
        if (Switching() || Selected is not { } row) return; // any existing profile can be the launch default, including the running one
        Guarded(() => Profiles.SetActive(Profiles.BaseDir, row.Name),
            $"'{row.Name}' is now the startup default for plain launches");
    }

    /// <summary>Runs the selected profile in a second app instance (--profile: own mutex, pointer untouched).</summary>
    [RelayCommand]
    void OpenNew()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (row.IsRunning) { Say("This window is already using that profile", error: true); return; }
        if (row.Running) { FocusRow(row); return; }
        Relaunch.Self(profile: row.Name);
    }

    void FocusRow(ProfileRow row)
    {
        Program.RaiseInstance(row.Dir);
        Say($"Brought '{row.Name}' window to the front");
    }
}
