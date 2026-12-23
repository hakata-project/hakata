using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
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
using Hakata.ViewModels;
using Hakata.Views;

namespace Hakata;

public partial class App : Application, IProfileSwitcher
{
    readonly ProfileSessionCoordinator profileSession = new();
    ServiceProvider? services;
    TrayController? trayController;
    bool updating;
    bool exiting;

    /// <summary>True while a profile hot-swap is in flight; a second Switch call must stay silent
    /// instead of flashing a false "Could not switch" error.</summary>
    public bool IsSwitching => profileSession.IsSwitching;

    /// <summary>True while shutting down to apply a staged Velopack update; open dialogs must not
    /// cancel Shutdown() or Update.exe will time out waiting for the process to exit.</summary>
    public bool IsUpdating
    {
        get => updating;
        internal set => updating = value;
    }

    public bool IsExiting => exiting;

    /// <summary>True while committing a profile switch, applying an update, or shutting down.</summary>
    public bool IsTransitioning => profileSession.IsCommittingSwitch || updating || exiting;

    public override void Initialize()
    {
        WindowChromeHelper.Register();
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        try
        {
            Loc.Instance.Apply(Loc.SystemCode);
            Loc.PreloadAll();
            LinuxSession.RefreshRuntimeBackend();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var wantQuickTranslate = Program.HasQuickTranslateArg(desktop.Args);
                // The unlock dialog and the profile picker are the windows before MainWindow exists, so shut down on main-window close, not last-window close.
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                services = await profileSession.StartupAsync(desktop);
                if (services is null)
                {
                    desktop.Shutdown();
                    return;
                }
                Log.Info($"Hakata {new AppMetadata().Version} started: {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, " +
                    RuntimeInformation.FrameworkDescription +
                    (OperatingSystem.IsLinux() ? $", display server {LinuxSession.CurrentCapabilities.DisplayServer}" : ""));
                var mainWindow = services.GetRequiredService<MainWindow>();
                var settingsService = services.GetRequiredService<SettingsService>();
                var profileName = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
                var startInTray = TrayController.ShouldStartInTray(settingsService.Settings, desktop.Args);
                var forceTray = TrayController.HasStartInTrayArg(desktop.Args);

                mainWindow.AttachHotkeys();
                trayController = new TrayController(this, forceTray, () => ExitApplication(desktop));
                trayController.Attach(mainWindow, settingsService, profileName);
                ConfigureMacOsApplicationIntegration(desktop, mainWindow);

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
                        SingleInstanceBridge.DrainPendingRaise(desktop);
                    }, DispatcherPriority.Send);
                }
                else
                {
                    desktop.MainWindow = mainWindow;
                    // assigned after an awaited unlock, the lifetime's one-time ShowMainWindow() already ran - show it here
                    if (!mainWindow.IsVisible) mainWindow.Show();
                    SingleInstanceBridge.DrainPendingRaise(desktop); // a raise that arrived during startup
                }

                if (wantQuickTranslate && !settingsService.Settings.NeedsOnboarding)
                {
                    var activationToken = Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN");
                    Dispatcher.UIThread.Post(() => SingleInstanceBridge.RequestQuickTranslate(activationToken));
                }
                desktop.Exit += (_, _) =>
                {
                    exiting = true;
                    trayController?.Dispose();
                    trayController = null;
                    services?.Dispose();
                    Log.Info("exit");
                };
                SingleInstanceBridge.ListenForSecondInstance(desktop);
                RunUpdateTasksInBackground(mainWindow, services);
            }
        }
        catch (Exception ex)
        {
            Log.Error("startup failed", ex);
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(1);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The notes come first: while they are open, a found update only lights the settings button.</summary>
    static async void RunUpdateTasksInBackground(MainWindow window, ServiceProvider services)
    {
        await ShowWhatsNewAfterUpdateAsync(window, services);
        await CheckForUpdatesAsync(window, services);
    }

    /// <summary>
    /// Opens the release notes once after an update. Without a network they are tried again on the next
    /// launch; with the notes or the launch check turned off nothing is requested.
    /// </summary>
    internal static async Task ShowWhatsNewAfterUpdateAsync(MainWindow window, ServiceProvider services)
    {
        try
        {
            var settingsService = services.GetRequiredService<SettingsService>();
            var settings = settingsService.Settings;
            var metadata = new AppMetadata();
            var version = metadata.Version.ToString();
            if (settings.PersistenceDisabled || settings.NeedsOnboarding || settings.LastNotesVersion == version) return;

            void MarkShown() => settingsService.TryMutate(s => s.LastNotesVersion = version, "", report: null);

            if (!settings.CheckUpdatesOnLaunch || !settings.ShowNotesAfterUpdate || !UpdateService.IsNewVersion(settings, metadata))
            {
                MarkShown();
                return;
            }
            var release = await new UpdateService(metadata, services.GetRequiredService<HttpClient>(), settings: settings)
                .FetchRunningRelease();
            if (release is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(release.ReleaseNotes))
                {
                    MarkShown();
                    return;
                }
                window.RunWhenVisible(() =>
                {
                    if (window.IsClosed || window.IsSettingsOpen || Current is App { IsTransitioning: true } ||
                        window.OwnedWindows.Any(w => w.IsVisible))
                        return;
                    MarkShown();
                    _ = SafeUi.Guard(() => new WhatsNewWindow(release).ShowDialog(window));
                });
            });
        }
        catch (Exception ex)
        {
            // release notes must never interrupt startup
            Log.Warn("the release notes did not load", ex);
        }
    }

    /// <summary>
    /// The opt-in startup check. Silent by design: a missing feed, a network failure and "you are up to
    /// date" never touch the window - a found release lights the settings button in the header and opens
    /// the update window.
    /// </summary>
    static async Task CheckForUpdatesAsync(MainWindow window, ServiceProvider services)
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
            if (AboutViewModel.IsSameTag(settingsService.Settings.IgnoredUpdateTag, update.Tag)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (window.IsClosed || Application.Current is App { IsTransitioning: true }) return;
                settingsService.DiscoveredUpdate = update;
                window.ViewModel.Chrome.ShowUpdate(update.Tag);
                if (!window.IsVisible || window.IsSettingsOpen || settingsService.Settings.NeedsOnboarding ||
                    window.OwnedWindows.Any(w => w.IsVisible))
                    return;
                UpdaterWindow.ShowFor(window, update, metadata, tag =>
                {
                    settingsService.DiscoveredUpdate = null;
                    settingsService.TryMutate(s => s.IgnoredUpdateTag = tag, Loc.T("Settings_IgnoreUpdateFailed"), msg =>
                    {
                        window.ViewModel.IsError = true;
                        window.ViewModel.Status = msg;
                    });
                    window.ViewModel.Chrome.ShowUpdate("");
                }, settingsService.Settings);
            });
        }
        catch (Exception ex)
        {
            // a background check must never interrupt startup
            Log.Warn("the update check at launch failed", ex);
        }
    }

    /// <summary>Hot profile switch, no restart: swaps the data dir, the single-instance guard and the
    /// whole service graph (settings/history/providers) in-process, then shows a new MainWindow and
    /// closes the old one. A locked target profile prompts for its history password; a refused switch
    /// (target owned by another instance) or a cancelled unlock rolls back to the old profile.</summary>
    public Task<ProfileSwitchResult> SwitchProfileAsync(string name) =>
        profileSession.SwitchProfileAsync(
            name,
            ApplicationLifetime as IClassicDesktopStyleApplicationLifetime,
            () => services,
            sp => services = sp,
            (window, settings, profileName) => trayController?.Attach(window, settings, profileName));

    internal static Task SetActivePointerAsync(string baseDir, string name) =>
        ProfileSessionCoordinator.SetActivePointerAsync(baseDir, name);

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

    void ConfigureMacOsApplicationIntegration(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        desktop.ShutdownRequested += (_, _) =>
        {
            exiting = true;
            if (desktop.MainWindow is MainWindow currentMain)
                currentMain.AllowClose();
        };

        if (this.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            void OnActivated(object? sender, ActivatedEventArgs e)
            {
                if (e.Kind == ActivationKind.Reopen)
                    Dispatcher.UIThread.Post(() => SingleInstanceBridge.RaiseMainWindow(desktop));
            }

            activatable.Activated += OnActivated;
            desktop.Exit += (_, _) => activatable.Activated -= OnActivated;
        }

        var settingsItem = new NativeMenuItem(Loc.T("Tray_Settings"));
        settingsItem.Click += (_, _) =>
        {
            if (desktop.MainWindow is MainWindow currentMain && !currentMain.IsClosed)
                currentMain.OpenSettingsFromTray();
        };

        var quickTranslateItem = new NativeMenuItem(Loc.T("Tray_QuickTranslate"));
        quickTranslateItem.Click += (_, _) =>
        {
            if (desktop.MainWindow is MainWindow currentMain && !currentMain.IsClosed)
                currentMain.OpenQuickTranslateFromTray(fromClipboard: false);
        };

        var appMenu = new NativeMenu();
        appMenu.Items.Add(settingsItem);
        appMenu.Items.Add(quickTranslateItem);
        NativeMenu.SetMenu(this, appMenu);

        void OnLanguageChanged()
        {
            Dispatcher.UIThread.Post(() =>
            {
                settingsItem.Header = Loc.T("Tray_Settings");
                quickTranslateItem.Header = Loc.T("Tray_QuickTranslate");
            });
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
        desktop.Exit += (_, _) => Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }
}
