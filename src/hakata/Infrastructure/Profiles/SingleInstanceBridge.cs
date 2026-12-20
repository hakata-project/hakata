using System;
using System.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Hakata.Infrastructure;

/// <summary>Bridges second-instance raise and quick-translate signals to the active desktop
/// window, parking early signals until the main window / hotkey service is ready.</summary>
internal static class SingleInstanceBridge
{
    static readonly Lock RaiseLock = new();
    static readonly Lock QuickTranslateLock = new();

    /// <summary>A raise signal that arrived before a MainWindow existed; drained once one does.</summary>
    static bool pendingRaise;
    static string? pendingRaiseActivationToken;

    /// <summary>A quick-translate signal that arrived before GlobalHotkeyService attached; drained once it does.</summary>
    static bool pendingQuickTranslate;
    static string? pendingActivationToken;

    static int linuxListenerStarted;
    static int macOsListenerStarted;

    public static event Action<string?>? QuickTranslateRequested;

    /// <summary>Drains any parked raise signal once a MainWindow is ready.</summary>
    public static void DrainPendingRaise(IClassicDesktopStyleApplicationLifetime desktop)
    {
        string? token;
        lock (RaiseLock)
        {
            if (!pendingRaise) return;
            pendingRaise = false;
            token = pendingRaiseActivationToken;
            pendingRaiseActivationToken = null;
        }

        RaiseMainWindow(desktop, token);
    }

    /// <summary>Brings the running window to the front. Before the window exists (startup, mid-swap)
    /// the raise is parked and drained once a window is shown; a raise on a closed window is
    /// best-effort and swallowed.</summary>
    public static void RaiseMainWindow(IClassicDesktopStyleApplicationLifetime desktop, string? activationToken = null)
    {
        if (desktop.MainWindow is not { } window)
        {
            lock (RaiseLock)
            {
                pendingRaise = true;
                if (!string.IsNullOrWhiteSpace(activationToken))
                    pendingRaiseActivationToken = activationToken;
            }
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                if (window is Views.MainWindow main)
                {
                    main.ShowFromTray();
                }
                else
                {
                    if (!window.IsVisible)
                        window.Show();
                    if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
                        window.WindowState = Avalonia.Controls.WindowState.Normal;
                    window.Activate();
                }

                MacOsInterop.ActivateCurrentApp();
            }
            catch (Exception)
            {
                // Closed or closing window: activation is best-effort.
            }
            return;
        }

        WaylandActivationHelper.ActivateWindow(window, activationToken);
    }

    /// <summary>Dispatches a quick-translate trigger (from <c>--quick-translate</c> or second-instance IPC)
    /// on the UI thread, or parks it until <see cref="GlobalHotkeyService"/> attaches and drains it.</summary>
    public static void RequestQuickTranslate(string? activationToken = null)
    {
        Action<string?>? handler;
        lock (QuickTranslateLock)
        {
            handler = QuickTranslateRequested;
            if (handler is null)
            {
                pendingQuickTranslate = true;
                if (!string.IsNullOrWhiteSpace(activationToken))
                    pendingActivationToken = activationToken;
                return;
            }
        }

        DispatchQuickTranslate(handler, activationToken);
    }

    /// <summary>Drains any parked quick-translate request once a subscriber has attached.</summary>
    public static void DrainPendingQuickTranslate()
    {
        Action<string?>? handler;
        string? token;
        lock (QuickTranslateLock)
        {
            if (!pendingQuickTranslate) return;
            handler = QuickTranslateRequested;
            if (handler is null) return;
            pendingQuickTranslate = false;
            token = pendingActivationToken;
            pendingActivationToken = null;
        }

        DispatchQuickTranslate(handler, token);
    }

    static void DispatchQuickTranslate(Action<string?> handler, string? activationToken)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            handler(activationToken);
            return;
        }

        Dispatcher.UIThread.Post(() => handler(activationToken));
    }

    /// <summary>Starts the OS-appropriate second-instance listener: Windows polls the guard's
    /// <c>ShowEvent</c>; Linux binds a user-private Unix domain socket via <see cref="LinuxInstanceIpc"/>
    /// and rebinds automatically when <see cref="Program.Guard"/> switches profiles.</summary>
    public static void ListenForSecondInstance(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (OperatingSystem.IsWindows())
        {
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
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            if (Interlocked.Exchange(ref linuxListenerStarted, 1) != 0)
                return;

            var shutdown = new ManualResetEventSlim(false);
            desktop.Exit += (_, _) => shutdown.Set();

            var listener = new Thread(() => RunLinuxListenerLoop(desktop, shutdown))
            {
                IsBackground = true,
                Name = "second instance listener",
            };
            listener.Start();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (Interlocked.Exchange(ref macOsListenerStarted, 1) != 0)
                return;

            var shutdown = new ManualResetEventSlim(false);
            desktop.Exit += (_, _) => shutdown.Set();

            var listener = new Thread(() => RunMacOsListenerLoop(desktop, shutdown))
            {
                IsBackground = true,
                Name = "second instance listener",
            };
            listener.Start();
        }
    }

    static void RunLinuxListenerLoop(IClassicDesktopStyleApplicationLifetime desktop, ManualResetEventSlim shutdown)
    {
        LinuxInstanceIpc.Server? activeServer = null;
        string? boundDir = null;
        string? failedDir = null;

        try
        {
            while (!shutdown.IsSet)
            {
                var currentDir = Program.Guard.CurrentDir;
                if (string.IsNullOrWhiteSpace(currentDir))
                {
                    if (activeServer is not null)
                    {
                        activeServer.Dispose();
                        activeServer = null;
                        boundDir = null;
                    }
                    failedDir = null;
                }
                else if (boundDir is null || !Profiles.SameDir(currentDir, boundDir))
                {
                    if (activeServer is not null)
                    {
                        activeServer.Dispose();
                        activeServer = null;
                        boundDir = null;
                    }

                    if (failedDir is null || !Profiles.SameDir(currentDir, failedDir))
                    {
                        if (LinuxInstanceIpc.TryStartServer(
                            currentDir,
                            (command, activationToken) => HandleLinuxCommand(desktop, command, activationToken),
                            out var server,
                            logDiagnostic: msg => Program.LogNote(Program.ResolveCrashLogPath(), msg)))
                        {
                            activeServer = server;
                            boundDir = currentDir;
                            failedDir = null;
                        }
                        else
                        {
                            failedDir = currentDir;
                        }
                    }
                }

                shutdown.Wait(250);
            }
        }
        finally
        {
            activeServer?.Dispose();
        }
    }

    static void HandleLinuxCommand(
        IClassicDesktopStyleApplicationLifetime desktop,
        string command,
        string? activationToken)
    {
        if (string.Equals(command, LinuxInstanceIpc.QuickTranslateCommand, StringComparison.Ordinal))
        {
            RequestQuickTranslate(activationToken);
            return;
        }

        Dispatcher.UIThread.Post(() => RaiseMainWindow(desktop, activationToken));
    }

    static void RunMacOsListenerLoop(IClassicDesktopStyleApplicationLifetime desktop, ManualResetEventSlim shutdown)
    {
        MacOsInstanceIpc.Server? activeServer = null;
        string? boundDir = null;
        string? failedDir = null;

        try
        {
            while (!shutdown.IsSet)
            {
                var currentDir = Program.Guard.CurrentDir;
                if (string.IsNullOrWhiteSpace(currentDir))
                {
                    if (activeServer is not null)
                    {
                        activeServer.Dispose();
                        activeServer = null;
                        boundDir = null;
                    }
                    failedDir = null;
                }
                else if (boundDir is null || !Profiles.SameDir(currentDir, boundDir))
                {
                    if (activeServer is not null)
                    {
                        activeServer.Dispose();
                        activeServer = null;
                        boundDir = null;
                    }

                    if (failedDir is null || !Profiles.SameDir(currentDir, failedDir))
                    {
                        if (MacOsInstanceIpc.TryStartServer(
                            currentDir,
                            command => HandleMacOsCommand(desktop, command),
                            out var server,
                            logDiagnostic: msg => Program.LogNote(Program.ResolveCrashLogPath(), msg)))
                        {
                            activeServer = server;
                            boundDir = currentDir;
                            failedDir = null;
                        }
                        else
                        {
                            failedDir = currentDir;
                        }
                    }
                }

                shutdown.Wait(250);
            }
        }
        finally
        {
            activeServer?.Dispose();
        }
    }

    static void HandleMacOsCommand(IClassicDesktopStyleApplicationLifetime desktop, string command)
    {
        if (string.Equals(command, MacOsInstanceIpc.QuickTranslateCommand, StringComparison.Ordinal))
        {
            RequestQuickTranslate();
            return;
        }

        Dispatcher.UIThread.Post(() => RaiseMainWindow(desktop));
    }
}
