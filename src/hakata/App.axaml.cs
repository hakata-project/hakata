using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.Views;

namespace Hakata;

public partial class App : Application, IProfileSwitcher
{
    ServiceProvider? services;
    TrayController? trayController;
    bool switching;
    bool updating;
    bool exiting;

    /// <summary>A raise signal that arrived before a MainWindow existed; drained once one does.</summary>
    static volatile bool pendingRaise;

    /// <summary>True while a profile hot-swap is in flight; a second Switch call must stay silent
    /// instead of flashing a false "Could not switch" error.</summary>
    public bool IsSwitching => switching;

    /// <summary>True while shutting down to apply a staged Velopack update; open dialogs must not
    /// cancel Shutdown() or Update.exe will time out waiting for the process to exit.</summary>
    public bool IsUpdating
    {
        get => updating;
        internal set => updating = value;
    }

    public bool IsExiting => exiting;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        try
        {
            Loc.Instance.Apply(Loc.SystemCode);
            Loc.PreloadAll();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
            // The unlock dialog and the profile picker are the windows before MainWindow exists, so shut down on main-window close, not last-window close.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            // a second launch lands here when the active profile is already running elsewhere: show the
            // profile manager (running profiles marked). Picking a free profile switches this process into
            // it in-process - no relaunch; the manager flag is cleared so the fall-through runs the app.
            if (Environment.GetEnvironmentVariable("HAKATA_MANAGER_ONLY") == "1")
            {
                Environment.SetEnvironmentVariable("HAKATA_MANAGER_ONLY", null);
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown; // closing the manager must not end the process
                var picked = await ProfilePickerWindow.RunManager(desktop, Profiles.List(Profiles.BaseDir), Profiles.ActiveName(Profiles.BaseDir));
                var newDir = picked is null ? null : Profiles.DirOf(Profiles.BaseDir, picked);
                if (newDir is null || !Program.Guard.TryAcquire(newDir))
                {
                    if (newDir is not null) Program.RaiseInstance(newDir); // taken meanwhile: raise that instance
                    desktop.Shutdown();
                    return;
                }
                await ActivateProfileDirAsync(Profiles.BaseDir, picked!, newDir);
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
                    desktop.Shutdown();
                    return;
                }
                if (chosen != active)
                {
                    var newDir = Profiles.DirOf(Profiles.BaseDir, chosen);
                    if (newDir is not null && Program.Guard.TrySwitch(newDir))
                    {
                        // switch in-process: no services or main window exist yet, so there is nothing to
                        // tear down and no second process to wait for - continue below with the new profile
                        await ActivateProfileDirAsync(Profiles.BaseDir, chosen, newDir);
                    }
                    else if (newDir is not null)
                    {
                        Program.RaiseInstance(newDir); // another instance owns it: raise its window and exit
                        desktop.Shutdown();
                        return;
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
                {
                    desktop.Shutdown();
                    return;
                }
                var chosen = await ProfilePickerWindow.PickAsync(null, profiles, currentName);
                if (chosen is null)
                    continue;
                var newDir = Profiles.DirOf(Profiles.BaseDir, chosen);
                if (newDir is null || Profiles.SameDir(newDir, AppSettings.Dir)) continue;
                if (Program.Guard.TrySwitch(newDir))
                {
                    await ActivateProfileDirAsync(Profiles.BaseDir, chosen, newDir);
                }
                else
                {
                    Program.RaiseInstance(newDir);
                    desktop.Shutdown();
                    return;
                }
            }
            services = await CreateServicesAndUnlockAsync(null, profileDek);
            if (services is null)
            {
                desktop.Shutdown();
                return;
            }
            var mainWindow = services.GetRequiredService<MainWindow>();
            var settingsService = services.GetRequiredService<SettingsService>();
            var profileName = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
            var startInTray = TrayController.ShouldStartInTray(settingsService.Settings, desktop.Args);
            var forceTray = TrayController.HasStartInTrayArg(desktop.Args);

            mainWindow.AttachHotkeys();
            trayController = new TrayController(this, forceTray, () => ExitApplication(desktop));
            trayController.Attach(mainWindow, settingsService, profileName);

            if (startInTray)
            {
                // Defer assigning MainWindow until the message loop starts so Avalonia's
                // post-initialization ShowMainWindow() does not flash the window on startup.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Dispatcher.UIThread.Post(() =>
                {
                    if (exiting || desktop.MainWindow is not null) return;
                    desktop.MainWindow = mainWindow;
                    desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                    if (pendingRaise)
                    {
                        pendingRaise = false;
                        RaiseMainWindow(desktop);
                    }
                }, DispatcherPriority.Send);
            }
            else
            {
                desktop.MainWindow = mainWindow;
                // assigned after an awaited unlock, the lifetime's one-time ShowMainWindow() already ran - show it here
                if (!mainWindow.IsVisible) mainWindow.Show();
                if (pendingRaise) { pendingRaise = false; RaiseMainWindow(desktop); } // a raise that arrived during startup
            }
            desktop.Exit += (_, _) =>
            {
                exiting = true;
                trayController?.Dispose();
                trayController = null;
                services?.Dispose();
            };
                ListenForSecondInstance(desktop);
                CheckForUpdatesInBackground(mainWindow, services);
            }
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(1);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// The opt-in startup check. Silent by design: a missing feed, a network failure and "you are up to
    /// date" never touch the window - a found release lights the settings button in the header and opens
    /// the update window.
    /// </summary>
    static async void CheckForUpdatesInBackground(MainWindow window, ServiceProvider services)
    {
        try
        {
            var settingsService = services.GetRequiredService<SettingsService>();
            if (!settingsService.Settings.CheckUpdatesOnLaunch) return;
            var metadata = new AppMetadata();
            if (metadata.APILink.Length == 0) return; // no feed configured: nothing to ask
            var update = await new UpdateService(metadata, services.GetRequiredService<HttpClient>(),
                    settings: settingsService.Settings)
                .CheckForUpdates();
            if (update is null) return;
            // a release the user chose to ignore stays quiet until a newer one appears
            if (settingsService.Settings.IgnoredUpdateTag == update.Tag) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (window.IsClosed || Application.Current is App { IsSwitching: true } or App { IsUpdating: true } or App { IsExiting: true }) return;
                window.ViewModel.Chrome.ShowUpdate(update.Tag);
                if (!window.IsVisible) return;
                UpdaterWindow.ShowFor(window, update, metadata, tag =>
                {
                    settingsService.TryMutate(s => s.IgnoredUpdateTag = tag, "Could not save the ignored update: ", null);
                    window.ViewModel.Chrome.ShowUpdate("");
                }, settingsService.Settings);
            });
        }
        catch (Exception)
        {
            // a background check must never interrupt startup
        }
    }

    /// <summary>Hot profile switch, no restart: swaps the data dir, the single-instance guard and the
    /// whole service graph (settings/history/providers) in-process, then shows a new MainWindow and
    /// closes the old one. A locked target profile prompts for its history password; a refused switch
    /// (target owned by another instance) or a cancelled unlock rolls back to the old profile.</summary>
    public async Task<bool> SwitchProfileAsync(string name)
    {
        var baseDir = Profiles.BaseDir;
        var newDir = Profiles.DirOf(baseDir, name);
        if (newDir is null) return false;
        if (Profiles.SameDir(newDir, AppSettings.Dir)) return true; // already active
        if (switching) return false;
        switching = true;
        try
        {
            if (!Program.Guard.TrySwitch(newDir)) return false; // another instance owns the target; old guard untouched
            var oldDir = AppSettings.Dir;
            AppSettings.DirOverride = newDir;
            // invariant from here on: Program.Guard.CurrentDir == AppSettings.Dir - every failure
            // path below restores the two together, they never diverge
            var desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            var oldWindow = desktop?.MainWindow;
            var oldServices = services;
            var committed = false;
            MainWindow? newWindow = null;
            ServiceProvider? newServices = null;
            try
            {
                // disabling the old window and building the new graph must stay inside this try:
                // the catch below is the only rollback path, and a throw before it would leave the
                // old window disabled with the guard and dir stuck on the new profile
                if (oldWindow is not null) oldWindow.IsEnabled = false; // no input on the old window during the swap
                byte[]? targetDek = null;
                if (HistoryCrypto.ReadKey(newDir).Kind == HistoryCrypto.KeyKind.Password)
                {
                    var unlock = await PasswordWindow.PromptProfileUnlockAsync(oldWindow, newDir, name, allowSwitchProfile: false);
                    if (unlock.Dek is null)
                        throw new OperationCanceledException("unlock cancelled"); // roll back to the old profile
                    targetDek = unlock.Dek;
                }
                newServices = await CreateServicesAndUnlockAsync(oldWindow, targetDek)
                    ?? throw new OperationCanceledException("unlock cancelled"); // roll back to the old profile
                // build and show the new window before committing: everything up to here is still reversible
                newWindow = newServices.GetRequiredService<MainWindow>();
                // release global hotkeys from the old window before showing the new one so OS registration
                // does not collide with the outgoing profile's handle
                if (oldWindow is MainWindow oldMainHotkeys) oldMainHotkeys.DetachHotkeys();
                // assign MainWindow before closing the old window: with OnMainWindowClose, closing the
                // old one first would shut the app down
                desktop!.MainWindow = newWindow;
                newWindow.Show();
                if (pendingRaise) { pendingRaise = false; RaiseMainWindow(desktop); } // a raise that arrived during the swap
                // commit point: the old graph gets closed and disposed below, so nothing after this
                // line may roll the swap back (a rollback would revive disposed services)
                services = newServices;
                committed = true;
            }
            catch (Exception)
            {
                // past the commit point there is nothing left to roll back to; unreachable today because
                // the commit is the last statement of the try, and it must stay that way
                if (committed) return true;
                // any exception or cancel: roll the dir and the guard back together, keep the old window;
                // re-take the guard FIRST - while it still points at the new profile, the dir must stay
                // there too, or the guard and AppSettings.Dir diverge (invariant above)
                for (var i = 0; ; i++)
                {
                    if (Program.Guard.TrySwitch(oldDir))
                    {
                        AppSettings.DirOverride = oldDir;
                        break;
                    }
                    if (i >= 30)
                    {
                        // the old guard could not be re-taken: the dir follows the guard (invariant above)
                        AppSettings.DirOverride = Program.Guard.CurrentDir;
                        break;
                    }
                    await Task.Delay(100);
                }
                newServices?.Dispose();
                try { newWindow?.Close(); } catch (Exception) { /* a window that never showed */ }
                if (desktop is not null && !ReferenceEquals(desktop.MainWindow, oldWindow))
                    desktop.MainWindow = oldWindow;
                if (oldWindow is MainWindow oldMainHotkeys) oldMainHotkeys.AttachHotkeys();
                if (oldWindow is not null) oldWindow.IsEnabled = true;
                return false;
            }
            try { trayController?.Attach(newWindow, newServices.GetRequiredService<SettingsService>(), name); }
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
                        oldMain.ViewModel.Cancel();
                        await oldMain.ViewModel.WhenIdleAsync();
                    }
                }
                catch (Exception) { /* the swap is committed: a stuck old graph cannot undo it */ }
                oldServices.Dispose();
            }
            Program.CrashLogPath = Path.Combine(newDir, Program.CrashLogFileName); // the swap is committed: crashes belong to the new profile
            // the swap is committed, so a pointer failure must not report a failed switch - but the next
            // plain launch would open the old profile; retry, then note it in the launch dir's crash log
            await SetActivePointerAsync(baseDir, name);
            return true;
        }
        finally
        {
            switching = false;
        }
    }

    static async Task ActivateProfileDirAsync(string baseDir, string name, string dir)
    {
        AppSettings.DirOverride = dir;
        Program.CrashLogPath = Path.Combine(dir, Program.CrashLogFileName);
        await SetActivePointerAsync(baseDir, name);
    }

    static async Task<ServiceProvider?> CreateServicesAndUnlockAsync(Window? owner, byte[]? dek)
    {
        var sp = AppServices.Create(dek);
        var history = sp.GetRequiredService<History>();
        if (history.NeedsPassword && await PasswordWindow.PromptUnlockAsync(owner, history.LoadWithPassword) is null)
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

    void ExitApplication(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (exiting) return;
        exiting = true;
        trayController?.Dispose();
        trayController = null;
        if (desktop.MainWindow is MainWindow main)
            main.ForceClose();
        desktop.Shutdown();
    }

    /// <summary>Brings the running window to the front. Before the window exists (startup, mid-swap)
    /// the raise is parked in <see cref="pendingRaise"/> and drained once a window is shown; a raise
    /// on a closed window is best-effort and swallowed.</summary>
    static void RaiseMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (desktop.MainWindow is not { } window) { pendingRaise = true; return; } // startup: not built yet
        try
        {
            if (window is MainWindow main)
            {
                main.ShowFromTray();
                return;
            }
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
        }
        catch (Exception) { /* closed or closing: a raise is best-effort */ }
    }

    /// <summary>Windows: a second launch signals this one instead of running beside it and rewriting the
    /// same history. Polls the guard's current show event, so a hot profile switch is picked up within ~250 ms.</summary>
    static void ListenForSecondInstance(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (!OperatingSystem.IsWindows()) return;

        var listener = new Thread(() =>
        {
            while (true)
            {
                var show = Program.Guard.ShowEvent;
                if (show is null) { Thread.Sleep(200); continue; }
                bool signaled;
                try { signaled = show.WaitOne(250); }
                catch (ObjectDisposedException) { continue; } // the event was swapped out mid-wait
                if (signaled)
                    Dispatcher.UIThread.Post(() => RaiseMainWindow(desktop));
            }
        }) { IsBackground = true, Name = "second instance listener" };
        listener.Start();
    }
}
