using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Models;
using Hakata.Services;
using Hakata.Views;

namespace Hakata.Infrastructure;

/// <summary>Coordinates startup profile selection/unlock, in-process hot profile switching, and
/// active-profile pointer updates.</summary>
internal sealed class ProfileSessionCoordinator
{
    bool confirming;
    bool switching;

    public bool IsSwitching => confirming || switching;
    public bool IsCommittingSwitch => switching;

    /// <summary>Runs startup profile selection (manager-only or auto-picker) and password unlock,
    /// returning the initialized DI container or <c>null</c> when startup should exit.</summary>
    public async Task<ServiceProvider?> StartupAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // Defer persisting active-profile until unlock succeeds so cancelling a password prompt never
        // switches the persisted default profile to a locked profile the user didn't unlock.
        string? pendingActiveProfile = null;

        // a second launch lands here when the active profile is already running elsewhere: show the
        // profile manager (running profiles marked). Picking a free profile switches this process into
        // it in-process - no relaunch; the manager flag is cleared so the fall-through runs the app.
        if (Environment.GetEnvironmentVariable("HAKATA_MANAGER_ONLY") == "1")
        {
            Environment.SetEnvironmentVariable("HAKATA_MANAGER_ONLY", null);
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown; // closing the manager must not end the process
            var picked = await ProfilePickerWindow.RunManager(desktop, Profiles.List(Profiles.BaseDir), Profiles.ActiveName(Profiles.BaseDir));
            // RunManager assigns desktop.MainWindow to the picker, and Avalonia leaves it set after close;
            // clear it so deferred StartInTray assignment in App.OnFrameworkInitializationCompleted runs cleanly.
            desktop.MainWindow = null;
            var newDir = picked is null ? null : Profiles.DirOf(Profiles.BaseDir, picked);
            if (newDir is null || !Program.Guard.TryAcquire(newDir))
            {
                if (newDir is not null) Program.RaiseInstance(newDir); // taken meanwhile: raise that instance
                return null;
            }
            AppSettings.DirOverride = newDir;
            Program.CrashLogPath = Path.Combine(newDir, Program.CrashLogFileName);
            pendingActiveProfile = picked!;
            Environment.SetEnvironmentVariable("HAKATA_NO_PICKER", "1"); // the picker already ran
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
        // the picker runs before the password dialog because each profile has its own key file
        else if (Environment.GetEnvironmentVariable("HAKATA_PROFILE_AUTO") == "1"
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HAKATA_NO_PICKER"))
            && Profiles.List(Profiles.BaseDir).Count >= 2)
        {
            var profiles = Profiles.List(Profiles.BaseDir);
            var active = Profiles.ActiveName(Profiles.BaseDir);
            var chosen = await ProfilePickerWindow.PickAsync(null, profiles, active);
            if (chosen is null)
            {
                // X / Esc / Cancel: the user declined to open a profile here.
                // ShutdownMode is OnMainWindowClose and MainWindow is still null, so closing the picker
                // does not end the app on its own - without this, startup falls through and opens the
                // active profile (and its unlock prompt) anyway (issue #0046).
                return null;
            }
            if (chosen != active)
            {
                var newDir = Profiles.DirOf(Profiles.BaseDir, chosen);
                if (newDir is not null && Program.Guard.TrySwitch(newDir))
                {
                    // switch in-process: no services or main window exist yet, so there is nothing to
                    // tear down and no second process to wait for - continue below with the new profile
                    AppSettings.DirOverride = newDir;
                    Program.CrashLogPath = Path.Combine(newDir, Program.CrashLogFileName);
                    pendingActiveProfile = chosen;
                }
                else if (newDir is not null)
                {
                    Program.RaiseInstance(newDir); // another instance owns it: raise its window and exit
                    return null;
                }
            }
        }

        byte[]? profileDek = null;
        while (HistoryCrypto.ReadKey(AppSettings.Dir).Kind == HistoryCrypto.KeyKind.Password)
        {
            var profiles = Profiles.List(Profiles.BaseDir);
            var currentName = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
            var canSwitch = string.IsNullOrEmpty(Environment.GetEnvironmentVariable(AppSettings.HomeEnvVar)) && profiles.Count >= 2;
            var unlock = await PasswordWindow.PromptProfileUnlockAsync(null, AppSettings.Dir, currentName, canSwitch, allowResetProfile: true);
            if (unlock.Dek is { } dek)
            {
                profileDek = dek;
                break;
            }
            if (unlock.ResetProfile)
            {
                Profiles.ResetCurrentDirOnStartup(AppSettings.Dir);
                break;
            }
            if (!unlock.SwitchProfile)
                return null;

            var chosen = await ProfilePickerWindow.PickAsync(null, profiles, currentName);
            if (chosen is null)
                continue;
            var newDir = Profiles.DirOf(Profiles.BaseDir, chosen);
            if (newDir is null || Profiles.SameDir(newDir, AppSettings.Dir)) continue;
            if (Program.Guard.TrySwitch(newDir))
            {
                AppSettings.DirOverride = newDir;
                Program.CrashLogPath = Path.Combine(newDir, Program.CrashLogFileName);
                pendingActiveProfile = chosen;
            }
            else
            {
                Program.RaiseInstance(newDir);
                return null;
            }
        }

        ServiceProvider? sp;
        try
        {
            sp = await CreateServicesAndUnlockAsync(null, profileDek);
        }
        finally
        {
            if (profileDek is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(profileDek);
        }
        if (sp is not null && pendingActiveProfile is not null)
            await SetActivePointerAsync(Profiles.BaseDir, pendingActiveProfile);
        return sp;
    }

    /// <summary>Hot profile switch, no restart: swaps the data dir, the single-instance guard and the
    /// whole service graph (settings/history/providers) in-process, then shows a new MainWindow and
    /// closes the old one. A locked target profile prompts for its history password; a refused switch
    /// (target owned by another instance) or a cancelled unlock rolls back to the old profile.</summary>
    public async Task<ProfileSwitchResult> SwitchProfileAsync(
        string name,
        IClassicDesktopStyleApplicationLifetime? desktop,
        Func<ServiceProvider?> getServices,
        Action<ServiceProvider?> commitServices,
        Action<MainWindow, SettingsService, string> attachTray)
    {
        var baseDir = Profiles.BaseDir;
        var newDir = Profiles.DirOf(baseDir, name);
        if (newDir is null) return ProfileSwitchResult.Failed;
        if (Profiles.SameDir(newDir, AppSettings.Dir)) return ProfileSwitchResult.Switched; // already active
        if (confirming || switching) return ProfileSwitchResult.Cancelled;

        var oldWindow = desktop?.MainWindow;
        var dialogOwner = oldWindow?.OwnedWindows.LastOrDefault(w => w.IsVisible) ?? oldWindow;
        var confirmingQuickPopup = (oldWindow as MainWindow)?.QuickPopup;

        // Confirm before setting switching=true (App.IsTransitioning) so open dialogs and active work
        // are never silently discarded.
        var proceedToSwitch = false;
        confirming = true;
        SetWindowEnabled(confirmingQuickPopup, false);
        try
        {
            if (oldWindow?.OwnedWindows.OfType<SettingsWindow>()
                    .FirstOrDefault(w => w.IsVisible && w.HasUnsavedChanges) is { } dirtySettings)
            {
                var discard = await ConfirmWindow.AskAsync(
                    dirtySettings,
                    Loc.T("Settings_Discard_Title"),
                    Loc.T("Settings_Discard_Message"),
                    Loc.T("Settings_Discard_Confirm"),
                    isDanger: true);
                if (!discard) return ProfileSwitchResult.Cancelled;
            }

            if (oldWindow is MainWindow oldMainBusy &&
                (oldMainBusy.ViewModel.IsBusy || oldMainBusy.ViewModel.IsExtraBusy ||
                 oldMainBusy.ViewModel.Dictation.IsRecording || oldMainBusy.ViewModel.Dictation.IsTranscribing ||
                 oldMainBusy.ViewModel.Speak.IsSpeaking || oldMainBusy.ViewModel.Speak.IsFetching || oldMainBusy.ViewModel.Speak.IsExporting))
            {
                var proceed = await ConfirmWindow.AskAsync(
                    dialogOwner ?? oldWindow,
                    Loc.T("Dialog_SwitchProfileBusyTitle"),
                    Loc.T("Dialog_SwitchProfileBusyMessage"),
                    Loc.T("Dialog_SwitchProfileBusyConfirm"),
                    isDanger: true);
                if (!proceed) return ProfileSwitchResult.Cancelled;
            }
            proceedToSwitch = true;
        }
        finally
        {
            confirming = false;
            if (!proceedToSwitch)
                SetWindowEnabled(confirmingQuickPopup, true);
        }

        switching = true;
        var committed = false;
        QuickTranslateWindow? switchingQuickPopup = null;
        try
        {
            // Keep the old profile's guard held until commit: another instance cannot steal oldDir
            // while a password prompt is open, and rollback is deterministic without retrying locks.
            using var pendingGuard = Program.Guard.TryBeginSwitch(newDir);
            if (pendingGuard is null) return ProfileSwitchResult.Failed; // another instance owns the target; old guard untouched
            var oldDir = AppSettings.Dir;
            AppSettings.DirOverride = newDir;
            oldWindow = desktop?.MainWindow;
            dialogOwner = oldWindow?.OwnedWindows.LastOrDefault(w => w.IsVisible) ?? oldWindow;
            switchingQuickPopup = (oldWindow as MainWindow)?.QuickPopup;
            var oldServices = getServices();
            MainWindow? newWindow = null;
            ServiceProvider? newServices = null;
            try
            {
                // disabling the old window (and any modal dialog above it) and building the new graph
                // must stay inside this try: the catch below is the only rollback path, and a throw
                // before it would leave windows disabled with the dir stuck on the new profile
                SetWindowEnabled(oldWindow, false);
                if (dialogOwner is not null && !ReferenceEquals(dialogOwner, oldWindow))
                    SetWindowEnabled(dialogOwner, false);
                SetWindowEnabled(switchingQuickPopup, false);
                byte[]? targetDek = null;
                try
                {
                    if (HistoryCrypto.ReadKey(newDir).Kind == HistoryCrypto.KeyKind.Password)
                    {
                        var unlock = await PasswordWindow.PromptProfileUnlockAsync(dialogOwner, newDir, name, allowSwitchProfile: false);
                        if (unlock.Dek is null)
                            throw new OperationCanceledException("unlock cancelled"); // roll back to the old profile
                        targetDek = unlock.Dek;
                    }
                    newServices = await CreateServicesAndUnlockAsync(dialogOwner, targetDek)
                        ?? throw new OperationCanceledException("unlock cancelled"); // roll back to the old profile
                }
                finally
                {
                    if (targetDek is not null)
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(targetDek);
                }
                // build and show the new window before committing: everything up to here is still reversible
                newWindow = newServices.GetRequiredService<MainWindow>();
                // release global hotkeys from the old window before showing the new one so OS registration
                // does not collide with the outgoing profile's handle
                if (oldWindow is MainWindow oldMainHotkeys) oldMainHotkeys.DetachHotkeys();
                // assign MainWindow before closing the old window: with OnMainWindowClose, closing the
                // old one first would shut the app down
                desktop!.MainWindow = newWindow;
                newWindow.Show();
                SingleInstanceBridge.DrainPendingRaise(desktop); // a raise that arrived during the swap
                // commit point: hand over the single-instance guard and services; nothing after this
                // line may roll the swap back (a rollback would revive disposed services)
                Program.Guard.CommitSwitch(pendingGuard);
                commitServices(newServices);
                committed = true;
            }
            catch (Exception ex)
            {
                // past the commit point there is nothing left to roll back to; unreachable today because
                // the commit is the last statement of the try, and it must stay that way
                if (committed) return ProfileSwitchResult.Switched;
                if (ex is not OperationCanceledException)
                    Program.LogCrash(ex);
                // oldDir's guard was never released: drop the staged target guard and restore oldDir
                pendingGuard.Dispose();
                AppSettings.DirOverride = oldDir;
                newServices?.Dispose();
                try { newWindow?.Close(); } catch (Exception) { /* a window that never showed */ }
                if (desktop is not null && !ReferenceEquals(desktop.MainWindow, oldWindow))
                    desktop.MainWindow = oldWindow;
                if (oldWindow is MainWindow oldMainHotkeys) oldMainHotkeys.AttachHotkeys();
                SetWindowEnabled(switchingQuickPopup, true);
                if (!ReferenceEquals(confirmingQuickPopup, switchingQuickPopup))
                    SetWindowEnabled(confirmingQuickPopup, true);
                if (dialogOwner is not null && !ReferenceEquals(dialogOwner, oldWindow))
                    SetWindowEnabled(dialogOwner, true);
                SetWindowEnabled(oldWindow, true);
                return ex is OperationCanceledException ? ProfileSwitchResult.Cancelled : ProfileSwitchResult.Failed;
            }
            try { attachTray(newWindow, newServices.GetRequiredService<SettingsService>(), name); }
            catch (Exception) { /* best-effort after commit; post-commit cleanup below must still run */ }
            if (oldWindow is MainWindow oldMainWindow) oldMainWindow.AllowClose();
            try { oldWindow?.Close(); } catch (Exception) { /* the swap stands even if the old window resists */ }
            if (oldServices is not null)
            {
                try
                {
                    if (oldWindow is MainWindow oldMain)
                    {
                        // cancel in-flight work on the live old view model, then wait until it has actually
                        // finished (cancellation ends the requests via their token - no fixed sleep), so
                        // disposing the graph cannot fault a running request into crash.log
                        oldMain.ViewModel.Dictation.DiscardRecording(silent: true);
                        oldMain.ViewModel.Dictation.Cancel(silent: true);
                        oldMain.ViewModel.Speak.Cancel(silent: true);
                        oldMain.ViewModel.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                        await oldMain.ViewModel.WhenIdleAsync();
                        await oldMain.WhenQuickTranslateIdleAsync();
                    }
                }
                catch (Exception) { /* the swap is committed: a stuck old graph cannot undo it */ }
                oldServices.Dispose();
            }
            Program.CrashLogPath = Path.Combine(newDir, Program.CrashLogFileName); // the swap is committed: crashes belong to the new profile
            // the swap is committed, so a pointer failure must not report a failed switch - but the next
            // plain launch would open the old profile; retry, then note it in the launch dir's crash log
            await SetActivePointerAsync(baseDir, name);
            return ProfileSwitchResult.Switched;
        }
        finally
        {
            if (!committed)
            {
                SetWindowEnabled(switchingQuickPopup, true);
                if (!ReferenceEquals(confirmingQuickPopup, switchingQuickPopup))
                    SetWindowEnabled(confirmingQuickPopup, true);
            }
            switching = false;
        }
    }

    static void SetWindowEnabled(Window? window, bool enabled)
    {
        if (window is null) return;
        try { window.IsEnabled = enabled; }
        catch (Exception) { /* ignore closed/disposed window */ }
    }

    internal static async Task ActivateProfileDirAsync(string baseDir, string name, string dir)
    {
        AppSettings.DirOverride = dir;
        Program.CrashLogPath = Path.Combine(dir, Program.CrashLogFileName);
        await SetActivePointerAsync(baseDir, name);
    }

    internal static async Task<ServiceProvider?> CreateServicesAndUnlockAsync(Window? owner, byte[]? dek)
    {
        var sp = AppServices.Create(dek);
        var history = sp.GetRequiredService<History>();
        if (history.NeedsPassword && await PasswordWindow.PromptUnlockAsync(owner, history.LoadWithPassword, lockoutScope: AppSettings.Dir) is null)
        {
            sp.Dispose();
            return null;
        }
        return sp;
    }

    /// <summary>Updates the active-profile pointer with a short retry, and logs a note when it still
    /// fails. The app already runs on the new directory at this point, so a failed write must not
    /// abort the switch - but the next plain launch would silently open the old profile, so the
    /// failure is recorded in the crash log instead of being swallowed.</summary>
    internal static async Task SetActivePointerAsync(string baseDir, string name)
    {
        for (var i = 0; ; i++)
        {
            try { Profiles.SetActive(baseDir, name); break; }
            catch (Exception ex)
            {
                if (i >= 2)
                {
                    var log = Program.ResolveCrashLogPath();
                    Program.LogNote(log, $"active-profile pointer not updated to '{name}': {ex.Message}");
                    break;
                }
                await Task.Delay(200);
            }
        }
    }
}
