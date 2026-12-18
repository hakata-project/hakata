using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Hakata.Views;

namespace Hakata.Infrastructure;

/// <summary>Bridges second-instance raise signals to the active desktop window, parking early
/// raises until a main window exists.</summary>
internal static class SingleInstanceBridge
{
    /// <summary>A raise signal that arrived before a MainWindow existed; drained once one does.</summary>
    static volatile bool pendingRaise;

    /// <summary>Drains any parked raise signal once a MainWindow is ready.</summary>
    public static void DrainPendingRaise(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (!pendingRaise) return;
        pendingRaise = false;
        RaiseMainWindow(desktop);
    }

    /// <summary>Brings the running window to the front. Before the window exists (startup, mid-swap)
    /// the raise is parked in <see cref="pendingRaise"/> and drained once a window is shown; a raise
    /// on a closed window is best-effort and swallowed.</summary>
    public static void RaiseMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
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
    public static void ListenForSecondInstance(IClassicDesktopStyleApplicationLifetime desktop)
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
