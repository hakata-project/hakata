using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>X11 (Linux Mint Cinnamon, i3, XFCE, ...) support: XGrabKey hotkey, XFixes clipboard watching, PRIMARY capture, XTest paste.</summary>
public sealed partial class GlobalHotkeyService
{
    static readonly TimeSpan X11KeyReleaseTimeout = TimeSpan.FromMilliseconds(1500);

    readonly Func<IX11Backend?>? createX11Backend;
    readonly Func<bool>? isX11Override;
    IX11Backend? x11;
    IX11Backend? x11Context; // holds only the context hotkey: a backend grabs one hotkey

    bool IsX11 => !IsNativeWayland && (isX11Override?.Invoke() ?? (isNativeWaylandOverride is null && LinuxSession.IsX11));

    /// <summary>True once the X libraries/extensions were found and the X11 backend is live.</summary>
    internal bool IsX11BackendActive => x11 is not null;

    void AttachX11()
    {
        UpdateOwnWindowActiveState();
        isActiveSubscription = WindowBase.IsActiveProperty.Changed.Subscribe(
            new ActionObserver<AvaloniaPropertyChangedEventArgs<bool>>(_ => UpdateOwnWindowActiveState()));

        var backend = CreateX11BackendSilently();
        if (backend is null)
        {
            // Libraries, extensions or the display are unavailable: capabilities stay false, nothing is logged.
            LinuxSession.SetX11InputCapabilities(false, false, false, false);
            return;
        }

        backend.HotkeyPressed += OnX11HotkeyPressed;
        backend.ClipboardChanged += OnX11ClipboardChanged;
        x11 = backend;
        LinuxSession.SetX11InputCapabilities(
            globalShortcuts: true,
            selectionCapture: true,
            doubleCopy: backend.HasClipboardMonitoring,
            synthesizeInput: backend.CanSynthesizeInput);
    }

    IX11Backend? CreateX11BackendSilently()
    {
        try
        {
            if (createX11Backend is not null)
                return createX11Backend();

            // Never open a live X connection when a test injected its own session probes.
            if (isX11Override is not null || isNativeWaylandOverride is not null)
                return null;

            // XGrabKey/XFixes only see the X server's own clients: a Wayland compositor's XWayland is no substitute.
            if (IsXWayland(LinuxSession.CurrentCapabilities.HasWaylandSocket, Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")))
                return null;

            return X11Backend.TryCreate();
        }
        catch (Exception ex)
        {
            Log.Warn("connecting to the X server failed, hotkeys and pasting are off", ex);
            return null;
        }
    }

    /// <summary>An explicit X11 session wins over an inherited WAYLAND_DISPLAY, the same rule <see cref="LinuxSession.Detect"/> uses.</summary>
    internal static bool IsXWayland(bool hasWaylandSocket, string? sessionType) =>
        hasWaylandSocket && !string.Equals(sessionType?.Trim(), "x11", StringComparison.OrdinalIgnoreCase);

    /// <summary>Pointer position for popups opened without a key event (tray, command line); default when unknown.</summary>
    internal PixelPoint GetX11PointerPosition() => x11?.GetPointerPosition() ?? default;

    void DetachX11()
    {
        DetachX11Context();

        var backend = x11;
        if (backend is null)
            return;

        x11 = null;
        backend.HotkeyPressed -= OnX11HotkeyPressed;
        backend.ClipboardChanged -= OnX11ClipboardChanged;
        try
        {
            backend.UngrabHotkey();
            backend.Dispose();
        }
        catch (Exception)
        {
        }
        LinuxSession.SetX11InputCapabilities(false, false, false, false);
    }

    void DetachX11Context()
    {
        if (x11Context is not { } contextBackend) return;
        x11Context = null;
        contextBackend.HotkeyPressed -= OnX11ContextHotkeyPressed;
        try { contextBackend.Dispose(); } catch (Exception) { }
    }

    void ApplyX11Settings()
    {
        var backend = x11;
        if (backend is null || hostWindow is null)
            return;

        backend.UngrabHotkey();
        var settings = settingsService.Settings;
        var hasValidContextHotkey = settings.GlobalHotkeyEnabled && !hotkeySuspended &&
            !string.IsNullOrWhiteSpace(settings.ContextHotkey) &&
            GlobalHotkeyParser.TryParse(settings.ContextHotkey, out _, out _);
        if (!hasValidContextHotkey)
            DetachX11Context(); // its thread polls the X server
        else
            x11Context?.UngrabHotkey();
        doubleCopy.Reset();
        backend.MonitorClipboard = settings.DoubleCopyEnabled;

        var contextGrabbed = false;
        RegisterHotkeys((binding, asContext) =>
        {
            var target = asContext ? GetOrCreateX11ContextBackend() : backend;
            var grabbed = target?.TryGrabHotkey(binding) == true;
            if (asContext) contextGrabbed = grabbed;
            return grabbed ? null : "the X server refused it, another app may use it";
        });

        if (hasValidContextHotkey && !contextGrabbed)
            DetachX11Context();
    }

    IX11Backend? GetOrCreateX11ContextBackend()
    {
        if (x11Context is null && CreateX11BackendSilently() is { } created)
        {
            created.HotkeyPressed += OnX11ContextHotkeyPressed;
            x11Context = created;
        }
        return x11Context;
    }

    void OnX11HotkeyPressed() => HandleX11Hotkey(x11, asContext: false);
    void OnX11ContextHotkeyPressed() => HandleX11Hotkey(x11Context, asContext: true);

    /// <param name="backend">The one that got the key press: reading the selection needs the time of that press.</param>
    void HandleX11Hotkey(IX11Backend? backend, bool asContext)
    {
        if (disposed || backend is null || hostWindow is null)
            return;
        var settings = settingsService.Settings;
        if (!settings.GlobalHotkeyEnabled || hotkeySuspended)
            return;

        CaptureX11QuickTranslate(backend, activationToken: null, asContext);
    }

    /// <summary>Reads the highlighted text and the window under focus, then opens Quick Translate (hotkey or command line).</summary>
    void CaptureX11QuickTranslate(IX11Backend backend, string? activationToken, bool asContext = false)
    {
        var active = backend.GetActiveWindow();
        var ownWindow = IsOwnX11Window(active) || IsOwnWindowActive();
        var cursor = backend.GetPointerPosition();
        var gen = Interlocked.Increment(ref hotkeyCaptureGen);

        _ = RunGuardedAsync(() => HandleX11HotkeyAsync(backend, gen, active, ownWindow, cursor, activationToken, asContext));
    }

    async Task HandleX11HotkeyAsync(IX11Backend backend, int gen, X11WindowInfo active, bool ownWindow, PixelPoint cursor,
        string? activationToken, bool asContext)
    {
        var captured = "";
        if (!ownWindow)
        {
            // The PRIMARY selection is the text the user just highlighted; no synthetic Ctrl+C, clipboard untouched.
            var primary = await backend.ReadSelectionTextAsync(primary: true).ConfigureAwait(false);
            captured = primary?.Trim() ?? "";
        }

        bool StillCurrent() => !disposed && hostWindow is not null && Volatile.Read(ref hotkeyCaptureGen) == gen;
        if (!StillCurrent())
            return;

        var trigger = BuildGlobalHotkeyTrigger(active.Id, ownWindow, cursor, ownWindow ? 0u : active.Pid, captured) with
        {
            ActivationToken = activationToken,
            AsContext = asContext,
        };
        RaiseQuickTranslateOnUi(trigger, StillCurrent);
    }

    void OnX11ClipboardChanged(DateTimeOffset signalTime, DateTimeOffset? copyKeyPressedAt)
    {
        var backend = x11;
        if (disposed || backend is null || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled)
            return;
        if (IsOwnWindowActive())
            return;

        // Window under focus at copy time, captured before the (asynchronous) read.
        var active = backend.GetActiveWindow();
        if (IsOwnX11Window(active))
            return;
        var cursor = backend.GetPointerPosition();

        _ = RunGuardedAsync(() => HandleX11ClipboardChangedAsync(backend, signalTime, copyKeyPressedAt, active, cursor));
    }

    async Task HandleX11ClipboardChangedAsync(IX11Backend backend, DateTimeOffset signalTime, DateTimeOffset? copyKeyPressedAt,
        X11WindowInfo active, PixelPoint cursor)
    {
        await clipboardUpdateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed || !ReferenceEquals(x11, backend) || !settingsService.Settings.DoubleCopyEnabled)
                return;

            var text = await backend.ReadSelectionTextAsync(primary: false).ConfigureAwait(false);
            if (disposed || hostWindow is null || string.IsNullOrWhiteSpace(text))
                return;
            if (text.Length > WaylandDataControlClient.MaxClipboardReadBytes / 4 || ContainsDetectedSecret(text))
                return;
            if (!settingsService.Settings.DoubleCopyEnabled || IsOwnWindowActive())
                return;

            // Signal-arrival time (not read-completion time) keeps self-write suppression aligned, as on Wayland.
            if (!doubleCopy.OnClipboardText(text, signalTime, copyKeyPressedAt))
                return;

            var trigger = new QuickTranslateTrigger(text.Trim(), active.Id, cursor, FromDoubleCopy: true, TargetPid: active.Pid);
            RaiseQuickTranslateOnUi(trigger,
                () => !disposed && hostWindow is not null && settingsService.Settings.DoubleCopyEnabled && !IsOwnWindowActive());
        }
        finally
        {
            clipboardUpdateGate.Release();
        }
    }

    void RaiseQuickTranslateOnUi(QuickTranslateTrigger trigger, Func<bool> stillValid)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (stillValid())
                QuickTranslateRequested?.Invoke(trigger);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (stillValid())
                QuickTranslateRequested?.Invoke(trigger);
        });
    }

    static bool IsOwnX11Window(X11WindowInfo window) =>
        window.Id != 0 && window.Pid != 0 && window.Pid == (uint)Environment.ProcessId;

    bool TryValidateX11PasteTarget(IX11Backend backend, IntPtr targetWindow, uint expectedPid, bool requireForeground, out bool ownTarget)
    {
        ownTarget = false;
        var window = (nint)targetWindow;
        var pid = backend.GetWindowPid(window);
        if (pid != 0 && pid == (uint)Environment.ProcessId)
        {
            ownTarget = true;
            return true;
        }

        if (!backend.IsWindowAlive(window))
            return false;
        if (expectedPid != 0 && pid != expectedPid)
            return false;
        // Background PasteResult mode: never steal focus or overwrite the clipboard once the user moved on.
        return !requireForeground || backend.GetActiveWindow().Id == window;
    }

    async Task<bool> SendPasteToX11WindowAsync(
        IX11Backend backend,
        IntPtr targetWindow,
        uint expectedPid,
        bool requireForeground,
        bool sensitive,
        IClipboard? clipboard,
        string text,
        CancellationToken ct)
    {
        var window = (nint)targetWindow;
        var sent = false;
        try
        {
            bool TargetStillValid() =>
                !disposed && !ct.IsCancellationRequested && backend.IsWindowAlive(window) &&
                (expectedPid == 0 || backend.GetWindowPid(window) == expectedPid);

            if (!TargetStillValid())
                return false;

            if (!requireForeground)
            {
                await Task.Delay(40, ct);
                if (!TargetStillValid())
                    return false;

                // Ask the window manager (EWMH _NET_ACTIVE_WINDOW) to bring the original window back.
                for (var i = 0; i < 12 && backend.GetActiveWindow().Id != window; i++)
                {
                    if (i % 4 == 0)
                        _ = backend.ActivateWindow(window);
                    await Task.Delay(30, ct);
                    if (!TargetStillValid())
                        return false;
                }
            }

            if (!await WaitForX11KeysReleasedAsync(backend, ct))
                return NotPasted("the hotkey is still held");
            if (!TargetStillValid() || backend.GetActiveWindow().Id != window)
                return NotPasted("the window is gone or not in front");

            SuppressClipboardMonitoring();
            sent = backend.SendPasteShortcut();
            return sent || NotPasted("the X server did not take the key presses");
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (sensitive)
            {
                if (sent)
                    await Task.Delay(150);
                await TryClearClipboardAsync(clipboard, text);
            }
        }
    }

    /// <summary>Wipes a just-pasted secret, but only when the clipboard still holds exactly that text.</summary>
    async Task TryClearClipboardAsync(IClipboard? clipboard, string text)
    {
        if (clipboard is null)
            return;
        try
        {
            var current = await clipboard.TryGetTextAsync();
            if (string.Equals(current, text, StringComparison.Ordinal))
            {
                SuppressClipboardMonitoring();
                await clipboard.ClearAsync();
            }
        }
        catch (Exception)
        {
            // Best effort: the secret hint already kept it out of clipboard managers.
        }
    }

    /// <summary>
    /// Waits until the user lets go of the hotkey and its modifiers: the synthesized Ctrl+V would otherwise arrive as
    /// Ctrl+Alt+V, and while the hotkey is down our own keyboard grab receives it instead of the target. False on timeout.
    /// </summary>
    static async Task<bool> WaitForX11KeysReleasedAsync(IX11Backend backend, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; backend.AreHotkeyKeysHeld(); waited += TimeSpan.FromMilliseconds(20))
        {
            if (waited >= X11KeyReleaseTimeout)
                return false;
            await Task.Delay(20, ct);
        }
        return true;
    }

    async Task<bool> SendPasteToFocusedX11WindowAsync(CancellationToken ct)
    {
        if (x11 is not { CanSynthesizeInput: true } backend)
            return false;
        try
        {
            if (!await WaitForX11KeysReleasedAsync(backend, ct) || disposed)
                return false;
            // Focus may have come back to Hakata's own window rather than to another app.
            if (IsOwnX11Window(backend.GetActiveWindow()))
                return false;
            SuppressClipboardMonitoring();
            return backend.SendPasteShortcut();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn("pasting through X11 failed", ex);
            return false;
        }
    }
}
