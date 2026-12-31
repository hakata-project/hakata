using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <param name="ShellWindowId">Wayland: window to paste into. 0 when there is none, null when unknown.</param>
/// <param name="ShellAppName">KDE Wayland: name of the app that window belongs to, null when unknown.</param>
/// <param name="AsContext">The text is the context of the next translations and is not translated itself.</param>
public sealed record QuickTranslateTrigger(
    string Text,
    IntPtr TargetWindow,
    PixelPoint CursorPosition,
    bool FromDoubleCopy,
    uint TargetPid = 0,
    string? ActivationToken = null,
    ulong? ShellWindowId = null,
    string? ShellAppName = null,
    bool AsContext = false);

/// <summary>
/// Registers the configured global hotkey and double-copy listener on Windows, macOS, native
/// Linux Wayland sessions and Linux X11 sessions, and captures selected text. No-ops gracefully on unsupported platforms.
/// </summary>
public sealed partial class GlobalHotkeyService : IDisposable
{
    const int HotkeyId = 0x484B; // "HK"
    const int ContextHotkeyId = HotkeyId + 1;

    internal static readonly DataFormat<byte[]> SecretHintFormat =
        DataFormat.CreateBytesPlatformFormat(WaylandDataControlClient.SecretHintMimeType);

    static readonly TimeSpan PastedSecretLifetime = TimeSpan.FromSeconds(1); // same as in the GNOME Shell extension
    static readonly TimeSpan OverFullScreenRepeatInterval = TimeSpan.FromMilliseconds(1400); // Plasma hides it after 1.8 s
    // Holding Ctrl+C makes the app copy again on every key repeat, which looks like one double copy after another.
    static readonly TimeSpan HeldCopyConfirmDelay = TimeSpan.FromMilliseconds(200);
    // Longer on macOS: a key can repeat only every 180 ms there, and two repeats make one double copy.
    internal static readonly TimeSpan MacOsHeldCopyConfirmDelay = TimeSpan.FromMilliseconds(450);
    static readonly TimeSpan HeldCopyQuietTime = TimeSpan.FromMilliseconds(500);

    readonly SettingsService settingsService;
    readonly DoubleCopyDetector doubleCopy = new(minInterval: OperatingSystem.IsMacOS() ? TimeSpan.FromMilliseconds(40) : null);
    readonly DoubleCtrlCTracker ctrlCTracker = new();
    readonly PasteboardPollTracker macOsPasteboardTracker = new();
    readonly SemaphoreSlim clipboardUpdateGate = new(1, 1);
    readonly SemaphoreSlim waylandPortalGate = new(1, 1);
    readonly IMacOsPermissionService? macOsPermissions;
    readonly ILinuxDesktopIntegration? desktopIntegration;
    readonly Func<bool>? isNativeWaylandOverride;
    readonly Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl;
    readonly Func<XdgPortalGlobalShortcutsClient>? createPortalClient;
    readonly IHakataShellBridge? shellBridgeOverride;
    readonly XdgPortalRemoteDesktopClient? remoteDesktopOverride;
    IDisposable? shellMonitor;
    Window? hostWindow;
    IntPtr hostHandle;
    MacOsGlobalHotkeyBackend? macOsHotkeyBackend;
    MacOsGlobalHotkeyBackend? macOsContextHotkeyBackend;
    DispatcherTimer? macOsPasteboardTimer;
    bool hotkeyRegistered;
    bool contextHotkeyRegistered;
    bool hotkeySuspended;
    bool clipboardListenerAttached;
    bool rawInputRegistered;
    bool hookAttached;
    bool singleInstanceSubscribed;
    bool cKeyDown; // or Insert, see Win32Input.IsCopyShortcut
    long cKeyDownAt;
    IntPtr cKeyDownForeground;
    uint lastObservedClipboardSeq;
    bool hasObservedClipboardSeq;
    int hotkeyCaptureGen;
    int waylandCaptureGen;
    long lastDoubleCopyCandidateAt;
    int doubleCopyCandidateGen;
    Task? activeCaptureTask;
    WaylandDataControlClient? waylandDataControl;
    XdgPortalGlobalShortcutsClient? portalShortcuts;
    WaylandLifecycleScope? waylandScope;
    readonly Lock waylandLifecycleLock = new();
    Task? waylandConnectTask;
    IDisposable? isActiveSubscription;
    bool anyOwnWindowActive;
    bool wasNeedsOnboarding;
    bool portalProbedOnce;
    string? appliedWaylandHotkey;
    string? lastObservedWaylandSettingHotkey;
    string? lastObservedWaylandContextHotkey;
    string? waylandContextError;
    string? suspendedWaylandContextError;
    bool suspendedWaylandContextRebindPending;
    bool? lastObservedWaylandSettingEnabled;
    int pendingWaylandRebind;
    string? loggedRegistration;
    string? loggedContextRegistration;
    bool syncingExternalWaylandHotkey;
    bool disposed;

    sealed class WaylandLifecycleScope
    {
        public readonly CancellationTokenSource Cts = new();
        public int ActiveUsers;
        public bool Detached;
    }

    public GlobalHotkeyService(
        SettingsService settingsService,
        IMacOsPermissionService? macOsPermissions = null,
        ILinuxDesktopIntegration? desktopIntegration = null)
        : this(settingsService, macOsPermissions, isNativeWaylandOverride: null, createWaylandDataControl: null, createPortalClient: null, desktopIntegration)
    {
    }

    internal GlobalHotkeyService(
        SettingsService settingsService,
        Func<bool>? isNativeWaylandOverride,
        Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl = null,
        Func<XdgPortalGlobalShortcutsClient>? createPortalClient = null,
        ILinuxDesktopIntegration? desktopIntegration = null)
        : this(settingsService, macOsPermissions: null, isNativeWaylandOverride, createWaylandDataControl, createPortalClient, desktopIntegration)
    {
    }

    internal GlobalHotkeyService(
        SettingsService settingsService,
        IMacOsPermissionService? macOsPermissions,
        Func<bool>? isNativeWaylandOverride,
        Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl,
        Func<XdgPortalGlobalShortcutsClient>? createPortalClient,
        ILinuxDesktopIntegration? desktopIntegration = null,
        IHakataShellBridge? shellBridge = null,
        Func<IX11Backend?>? createX11Backend = null,
        Func<bool>? isX11Override = null,
        XdgPortalRemoteDesktopClient? remoteDesktop = null)
    {
        this.createX11Backend = createX11Backend;
        this.isX11Override = isX11Override;
        this.shellBridgeOverride = shellBridge;
        this.remoteDesktopOverride = remoteDesktop;
        this.settingsService = settingsService;
        this.macOsPermissions = macOsPermissions;
        this.desktopIntegration = desktopIntegration;
        this.isNativeWaylandOverride = isNativeWaylandOverride;
        this.createWaylandDataControl = createWaylandDataControl;
        this.createPortalClient = createPortalClient;
        this.settingsService.Saved += OnSettingsSaved;
    }

    bool IsNativeWayland => isNativeWaylandOverride?.Invoke() ?? LinuxSession.IsNativeWayland;

    IHakataShellBridge ShellBridge => shellBridgeOverride ?? HakataShellBridge.Default;

    /// <summary>Null when a test injected a fake shell bridge only: the host's live portal must not be used then.</summary>
    XdgPortalRemoteDesktopClient? RemoteDesktop
    {
        get
        {
            if (remoteDesktopOverride is not null || shellBridgeOverride is not null)
                return remoteDesktopOverride;
            return XdgPortalRemoteDesktopClient.Default;
        }
    }

    /// <summary>
    /// KDE: nothing checks which window receives Ctrl+V except <see cref="TryPasteIntoShellWindowAsync"/>, so
    /// <see cref="TrySendPasteViaShellAsync"/> is only for a paste the user has just asked for.
    /// </summary>
    internal bool PastesThroughPortal => ShellBridge.PastesThroughPortal;

    public string? RegistrationError { get; private set; }
    public string? ActiveWaylandHotkey => portalShortcuts?.ActiveTriggerCanonical ?? appliedWaylandHotkey;
    public string? ActiveWaylandContextHotkey => portalShortcuts?.ActiveContextTriggerCanonical;
    public bool IsWaylandHotkeyBound => portalShortcuts?.IsBound == true && ActiveWaylandHotkey is not null;

    internal bool NeedsWaylandContextRebind(string? requestedContextHotkey) =>
        !string.IsNullOrWhiteSpace(requestedContextHotkey) &&
        (portalShortcuts?.ContextRebindPendingViaDialog == true ||
         waylandContextError is not null ||
         portalShortcuts?.ActiveContextTriggerDescription is "" ||
         (ActiveWaylandContextHotkey is { } active &&
          !string.Equals(active, requestedContextHotkey, StringComparison.Ordinal)));
    public PortalRegistrationFailureKind WaylandPortalFailureKind { get; private set; }
    internal LinuxDesktopIntegrationStatus? DesktopIntegrationStatus => desktopIntegration?.GetStatus();

    public bool IsWaylandDesktopIntegrationMissing =>
        IsNativeWayland && WaylandPortalFailureKind == PortalRegistrationFailureKind.MissingDesktopIntegration;

    internal void RequestWaylandRebind()
    {
        if (disposed || !IsNativeWayland) return;
        Volatile.Write(ref pendingWaylandRebind, 1);
    }

    /// <summary>The settings are applied again on every save, so a result is logged only when it changes.</summary>
    void LogRegistration(string hotkey, string? failure = null, bool asContext = false)
    {
        var result = failure is null ? $"hotkey {hotkey} registered" : $"hotkey {hotkey} not registered: {failure}";
        ref var logged = ref loggedRegistration;
        if (asContext) logged = ref loggedContextRegistration;
        if (Interlocked.Exchange(ref logged, result) == result) return;
        if (failure is null) Log.Info(result);
        else Log.Warn(result);
    }

    /// <summary>Registers both hotkeys on Windows, macOS and X11. One that fails does not stop the other.</summary>
    /// <param name="register">Gets the hotkey and whether it is the context one; returns why the system refused it, or null.</param>
    void RegisterHotkeys(Func<GlobalHotkeyBinding, bool, string?> register)
    {
        var settings = settingsService.Settings;
        RegistrationError = null;
        if (settings.GlobalHotkeyEnabled && !hotkeySuspended)
        {
            var error = RegisterHotkey(settings.GlobalHotkey, asContext: false, register);
            var contextError = string.IsNullOrWhiteSpace(settings.ContextHotkey)
                ? null
                : RegisterHotkey(settings.ContextHotkey, asContext: true, register);
            RegistrationError = JoinRegistrationErrors(error, contextError);
        }
        RegistrationStatusChanged?.Invoke(RegistrationError);
    }

    string? RegisterHotkey(string hotkey, bool asContext, Func<GlobalHotkeyBinding, bool, string?> register)
    {
        if (!GlobalHotkeyParser.TryParse(hotkey, out var binding, out var parseError) || binding is null)
            return parseError;

        var failure = register(binding, asContext);
        LogRegistration(binding.Canonical, failure, asContext);
        return failure is null
            ? null
            : Loc.T(asContext ? "Services_Hotkey_ContextRegisterFailed" : "Services_Hotkey_RegisterFailed",
                GlobalHotkeyParser.FormatDisplay(binding.Canonical));
    }

    public event Action<QuickTranslateTrigger>? QuickTranslateRequested;
    public event Action<string?>? RegistrationStatusChanged;

    public void Attach(Window window)
    {
        if (disposed) return;
        Detach();

        var isNativeWayland = IsNativeWayland;
        if (OperatingSystem.IsWindows() && !isNativeWayland && !IsX11)
        {
            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero) return;

            hostWindow = window;
            hostHandle = handle;
            Win32Properties.AddWndProcHookCallback(window, WndProc);
            hookAttached = true;

            SingleInstanceBridge.QuickTranslateRequested += OnSingleInstanceQuickTranslateRequested;
            singleInstanceSubscribed = true;

            ApplySettings();
            SingleInstanceBridge.DrainPendingQuickTranslate();
            return;
        }

        hostWindow = window;
        SingleInstanceBridge.QuickTranslateRequested += OnSingleInstanceQuickTranslateRequested;
        singleInstanceSubscribed = true;

        if (isNativeWayland)
        {
            AttachWayland();
            ApplySettings();
        }
        else if (OperatingSystem.IsMacOS())
        {
            AttachMacOs();
            ApplySettings();
        }
        else if (IsX11)
        {
            AttachX11();
            ApplySettings();
        }

        SingleInstanceBridge.DrainPendingQuickTranslate();
    }

    public void Detach()
    {
        hotkeyCaptureGen++;
        Interlocked.Increment(ref waylandCaptureGen);

        if (singleInstanceSubscribed)
        {
            SingleInstanceBridge.QuickTranslateRequested -= OnSingleInstanceQuickTranslateRequested;
            singleInstanceSubscribed = false;
        }

        if (OperatingSystem.IsWindows())
        {
            UnregisterHotkeys();
            if (rawInputRegistered && hostHandle != IntPtr.Zero)
            {
                Win32Input.RegisterRawInputKeyboard(hostHandle, enable: false);
                rawInputRegistered = false;
            }
            if (clipboardListenerAttached && hostHandle != IntPtr.Zero)
            {
                Win32Input.RemoveClipboardFormatListener(hostHandle);
                clipboardListenerAttached = false;
            }
            if (hookAttached && hostWindow is not null)
            {
                Win32Properties.RemoveWndProcHookCallback(hostWindow, WndProc);
                hookAttached = false;
            }
        }

        DetachMacOs();
        DetachWayland();
        DetachX11();
        hostWindow = null;
        hostHandle = IntPtr.Zero;
    }

    public void ApplySettings()
    {
        if (disposed) return;

        if (IsNativeWayland)
        {
            if (hostWindow is null) return;
            _ = RunTrackedWaylandTask(ApplyWaylandSettingsAsync);
            return;
        }

        if (IsX11)
        {
            ApplyX11Settings();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            ApplyMacOsSettings();
            return;
        }

        if (!OperatingSystem.IsWindows() || hostHandle == IntPtr.Zero) return;

        UnregisterHotkeys();
        cKeyDown = false;
        ctrlCTracker.Reset();
        doubleCopy.Reset();

        var settings = settingsService.Settings;
        if (settings.DoubleCopyEnabled)
        {
            if (!clipboardListenerAttached)
                clipboardListenerAttached = Win32Input.AddClipboardFormatListener(hostHandle);
            if (!rawInputRegistered)
                rawInputRegistered = Win32Input.RegisterRawInputKeyboard(hostHandle, enable: true);
        }
        else
        {
            if (rawInputRegistered)
            {
                Win32Input.RegisterRawInputKeyboard(hostHandle, enable: false);
                rawInputRegistered = false;
            }
            if (clipboardListenerAttached)
            {
                Win32Input.RemoveClipboardFormatListener(hostHandle);
                clipboardListenerAttached = false;
            }
        }

        RegisterHotkeys(RegisterWindowsHotkey);
    }

    string? RegisterWindowsHotkey(GlobalHotkeyBinding binding, bool asContext)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var mods = (uint)binding.Modifiers | Win32Input.MOD_NOREPEAT;
        if (!Win32Input.RegisterHotKey(hostHandle, asContext ? ContextHotkeyId : HotkeyId, mods, binding.VirtualKey))
            return $"Windows error {Marshal.GetLastPInvokeError()}, another app may use it";
        if (asContext) contextHotkeyRegistered = true;
        else hotkeyRegistered = true;
        return null;
    }

    /// <summary>Temporarily unregisters both hotkeys while the user records a replacement in Settings.</summary>
    public void SuspendHotkey()
    {
        if (disposed) return;

        if (IsNativeWayland)
        {
            hotkeySuspended = true;
            if (hostWindow is not null)
                ApplySettings();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            hotkeySuspended = true;
            macOsHotkeyBackend?.Unregister();
            macOsContextHotkeyBackend?.Unregister();
            return;
        }

        if (IsX11)
        {
            hotkeySuspended = true;
            x11?.UngrabHotkey();
            x11Context?.UngrabHotkey();
            return;
        }

        if (!OperatingSystem.IsWindows()) return;
        hotkeySuspended = true;
        UnregisterHotkeys();
    }

    /// <summary>Restores the configured hotkeys after hotkey recording finishes or cancels.</summary>
    public void ResumeHotkey()
    {
        if (!hotkeySuspended) return;
        hotkeySuspended = false;
        if (disposed) return;

        if (IsNativeWayland || OperatingSystem.IsMacOS() || IsX11)
        {
            if (hostWindow is not null)
                ApplySettings();
            return;
        }

        if (OperatingSystem.IsWindows() && hostHandle != IntPtr.Zero)
            ApplySettings();
    }

    public void SuppressClipboardMonitoring(TimeSpan? duration = null)
    {
        var span = duration ?? TimeSpan.FromMilliseconds(450);
        var now = DateTimeOffset.UtcNow;
        doubleCopy.SuppressFor(span, now);
        ctrlCTracker.SuppressFor(span, now);
    }

    public async Task<bool> TryCopyTextAsync(string text, IClipboard? fallbackClipboard = null, bool sensitive = false)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var clipboard = hostWindow?.Clipboard ?? fallbackClipboard;
        var isSensitive = sensitive || ContainsDetectedSecret(text);
        var dataControl = waylandDataControl;
        if (clipboard is null && dataControl is not { HasDataControl: true } && !(OperatingSystem.IsMacOS() && !IsNativeWayland))
            return false;

        SuppressClipboardMonitoring();

        if (OperatingSystem.IsMacOS() && !IsNativeWayland)
        {
            if (MacOsInput.TrySetPasteboardString(text, isSensitive, out var seqAfterCopy))
            {
                macOsPasteboardTracker.AdvanceObservedChangeCount(seqAfterCopy);
                SuppressClipboardMonitoring();
                return true;
            }
            if (clipboard is not null &&
                await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: false))
            {
                AdvanceMacOsPasteboardChangeCount();
                SuppressClipboardMonitoring();
                return true;
            }
            return false;
        }

        if (IsNativeWayland && !IsOwnWindowActive() && dataControl is { HasDataControl: true })
        {
            if (await dataControl.TrySetSelectionTextAsync(text, isSensitive))
            {
                SuppressClipboardMonitoring();
                return true;
            }
        }

        if (clipboard is not null &&
            await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: IsNativeWayland || IsX11))
        {
            SuppressClipboardMonitoring();
            return true;
        }

        if (IsNativeWayland && dataControl is { HasDataControl: true } &&
            await dataControl.TrySetSelectionTextAsync(text, isSensitive))
        {
            SuppressClipboardMonitoring();
            return true;
        }

        return false;
    }

    static bool NotPasted(string reason)
    {
        Log.Debug($"not pasted: {reason}");
        return false;
    }

    public async Task<bool> PasteToWindowAsync(IntPtr targetWindow, string text, IClipboard? fallbackClipboard = null,
        uint expectedPid = 0, bool sensitive = false, bool requireForeground = false, CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested || string.IsNullOrEmpty(text)) return false;

        var clipboard = hostWindow?.Clipboard ?? fallbackClipboard;
        var dataControl = waylandDataControl;
        var isNativeWayland = IsNativeWayland;
        var isMacOs = !isNativeWayland && OperatingSystem.IsMacOS();
        if (clipboard is null && (!isNativeWayland || dataControl is not { HasDataControl: true }) && !isMacOs)
            return false;

        if (isMacOs)
            return await PasteToMacOsWindowAsync(targetWindow, text, clipboard, expectedPid, sensitive, requireForeground, ct);

        var isX11 = !isNativeWayland && IsX11;
        var x11Backend = isX11 ? x11 : null;
        var x11OwnTarget = false;
        if (targetWindow != IntPtr.Zero && x11Backend is not null)
        {
            if (!TryValidateX11PasteTarget(x11Backend, targetWindow, expectedPid, requireForeground, out x11OwnTarget))
                return NotPasted("the window is gone or the user went to another one");
        }
        else if (targetWindow != IntPtr.Zero)
        {
            if (!OperatingSystem.IsWindows() || isNativeWayland)
                return false;
            if (!IsOwnProcessWindow(targetWindow))
            {
                if (!Win32Input.IsWindow(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                    return NotPasted("the window is gone");
                // In background PasteResult mode, never steal focus or overwrite the clipboard if the user
                // already switched away from the originating window while waiting on the model.
                if (requireForeground && !Win32Input.IsTargetForeground(targetWindow))
                    return NotPasted("the user went to another window");
            }
        }

        if (disposed || ct.IsCancellationRequested) return false;
        var isSensitive = sensitive || ContainsDetectedSecret(text);
        SuppressClipboardMonitoring();

        var wroteViaDataControl = false;
        var wroteClipboard = false;
        if (isNativeWayland && !IsOwnWindowActive() && dataControl is { HasDataControl: true })
        {
            wroteViaDataControl = await dataControl.TrySetSelectionTextAsync(text, isSensitive, ct);
            wroteClipboard = wroteViaDataControl;
        }

        if (!wroteClipboard && clipboard is not null)
            wroteClipboard = await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: isNativeWayland || isX11, ct: ct);

        if (!wroteClipboard && isNativeWayland && dataControl is { HasDataControl: true })
        {
            wroteViaDataControl = await dataControl.TrySetSelectionTextAsync(text, isSensitive, ct);
            wroteClipboard = wroteViaDataControl;
        }

        if (!wroteClipboard)
            return NotPasted("the clipboard is not available");

        var seqAfterSet = OperatingSystem.IsWindows() && !isNativeWayland ? Win32Input.GetClipboardSequenceNumber() : 0u;
        SuppressClipboardMonitoring();

        if (targetWindow == IntPtr.Zero || x11OwnTarget || (OperatingSystem.IsWindows() && !isNativeWayland && IsOwnProcessWindow(targetWindow)))
        {
            if (disposed || ct.IsCancellationRequested)
            {
                if (OperatingSystem.IsWindows() && !isNativeWayland && isSensitive)
                    Win32Input.TryClearClipboardIfSequenceUnchanged(hostHandle, seqAfterSet);
                else if (isNativeWayland && isSensitive && wroteViaDataControl && dataControl is not null)
                    _ = await dataControl.TryClearSelectionAsync(CancellationToken.None);
                return false;
            }
            return true;
        }

        if (x11Backend is not null)
            return await SendPasteToX11WindowAsync(x11Backend, targetWindow, expectedPid, requireForeground, isSensitive, clipboard, text, ct);

        var sent = false;
        try
        {
            if (disposed || ct.IsCancellationRequested || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                return false;

            if (requireForeground)
            {
                if (!Win32Input.IsTargetForeground(targetWindow))
                    return NotPasted("the user went to another window");
            }
            else
            {
                await Task.Delay(40, ct);
                if (disposed || ct.IsCancellationRequested || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                    return false;

                _ = Win32Input.SetForegroundWindow(targetWindow);
                for (var i = 0; i < 3 && !Win32Input.IsTargetForeground(targetWindow); i++)
                {
                    await Task.Delay(30, ct);
                    if (disposed || ct.IsCancellationRequested || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                        return false;
                    if (i == 0) _ = Win32Input.SetForegroundWindow(targetWindow);
                }

                if (disposed || ct.IsCancellationRequested || !Win32Input.IsTargetForeground(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                    return NotPasted("the window did not come to the front");
            }

            if (disposed || ct.IsCancellationRequested)
                return false;

            sent = Win32Input.SendPasteShortcut();
            return sent || NotPasted("Windows did not take the key presses");
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (isSensitive)
            {
                if (sent) await Task.Delay(150);
                Win32Input.TryClearClipboardIfSequenceUnchanged(hostHandle, seqAfterSet);
            }
        }
    }

    bool ContainsDetectedSecret(string text)
    {
        var opts = settingsService.Settings.BuildSecretGuardOptions();
        return opts.Level != SecretProtectionLevel.Off && SecretGuard.Detect(text, opts) is not null;
    }

    void OnSettingsSaved()
    {
        if (hostWindow is null || syncingExternalWaylandHotkey) return;
        if (IsNativeWayland)
        {
            var settings = settingsService.Settings;
            var currentCanonical = NormalizeSettingHotkey(settings.GlobalHotkey);
            var hotkeySettingChanged = lastObservedWaylandSettingHotkey is not null &&
                !string.Equals(lastObservedWaylandSettingHotkey, currentCanonical, StringComparison.Ordinal);
            var contextHotkeyChanged = lastObservedWaylandContextHotkey is not null &&
                !string.Equals(lastObservedWaylandContextHotkey, NormalizeSettingHotkey(settings.ContextHotkey), StringComparison.Ordinal);
            var enabledTurnedOn = lastObservedWaylandSettingEnabled == false && settings.GlobalHotkeyEnabled;
            if (hotkeySettingChanged || contextHotkeyChanged || enabledTurnedOn)
                Volatile.Write(ref pendingWaylandRebind, 1);
        }
        Dispatcher.UIThread.Post(ApplySettings);
    }

    static string? NormalizeSettingHotkey(string? hotkeyText) =>
        GlobalHotkeyParser.TryParse(hotkeyText, out var parsed, out _) && parsed is not null
            ? parsed.Canonical
            : hotkeyText?.Trim();

    void UnregisterHotkeys()
    {
        if (!OperatingSystem.IsWindows() || hostHandle == IntPtr.Zero) return;
        if (hotkeyRegistered)
        {
            Win32Input.UnregisterHotKey(hostHandle, HotkeyId);
            hotkeyRegistered = false;
        }
        if (contextHotkeyRegistered)
        {
            Win32Input.UnregisterHotKey(hostHandle, ContextHotkeyId);
            contextHotkeyRegistered = false;
        }
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;

        if (msg == Win32Input.WM_HOTKEY && wParam.ToInt32() is HotkeyId or ContextHotkeyId)
        {
            handled = true;
            try
            {
                HandleGlobalHotkey(asContext: wParam.ToInt32() == ContextHotkeyId);
            }
            catch (Exception ex)
            {
                Log.Error("the global hotkey failed", ex);
            }
        }
        else if (msg == Win32Input.WM_INPUT)
        {
            HandleRawInput(lParam);
        }
        else if (msg == Win32Input.WM_CLIPBOARDUPDATE)
        {
            _ = RunGuardedAsync(HandleClipboardUpdateAsync);
        }

        return IntPtr.Zero;
    }

    static async Task RunGuardedAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log.Error("hotkey or clipboard handling failed", ex);
        }
    }

    void HandleGlobalHotkey(bool asContext)
    {
        if (disposed || !OperatingSystem.IsWindows()) return;

        var foreground = Win32Input.GetForegroundWindow();
        var ownWindow = IsOwnProcessWindow(foreground);
        var pid = ownWindow ? 0u : Win32Input.GetWindowProcessId(foreground);
        var cursor = Win32Input.GetCursorPosition();
        var gen = ++hotkeyCaptureGen;

        _ = RunGuardedAsync(() => HandleGlobalHotkeyAsync(gen, foreground, ownWindow, pid, cursor, asContext));
    }

    async Task HandleGlobalHotkeyAsync(int gen, IntPtr foreground, bool ownWindow, uint pid, PixelPoint cursor, bool asContext)
    {
        if (disposed || !OperatingSystem.IsWindows()) return;

        var prev = activeCaptureTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activeCaptureTask = tcs.Task;
        try
        {
            if (prev is not null)
                await prev;

            if (disposed || hotkeyCaptureGen != gen) return;

            var captured = "";
            var clipboard = hostWindow?.Clipboard;
            if (!ownWindow && clipboard is not null && foreground != IntPtr.Zero && Win32Input.IsWindow(foreground))
                captured = await CaptureSelectedTextAsync(clipboard, gen);

            if (disposed || hotkeyCaptureGen != gen) return;
            QuickTranslateRequested?.Invoke(
                BuildGlobalHotkeyTrigger(foreground, ownWindow, cursor, pid, captured) with { AsContext = asContext });
        }
        finally
        {
            if (ReferenceEquals(activeCaptureTask, tcs.Task))
                activeCaptureTask = null;
            tcs.TrySetResult();
        }
    }

    [SupportedOSPlatform("windows")]
    async Task<string> CaptureSelectedTextAsync(IClipboard clipboard, int gen)
    {
        var ownerHwnd = hostHandle;
        var wasEmpty = Win32Input.CountClipboardFormats() == 0;
        var previousText = wasEmpty ? null : await TryReadClipboardTextOnceAsync(clipboard);
        var previousSnapshot = !wasEmpty && previousText is null
            ? Win32Input.TrySnapshotNonTextClipboard(ownerHwnd)
            : null;
        if (disposed || hotkeyCaptureGen != gen || hostWindow is null) return "";

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        var seqBefore = Win32Input.GetClipboardSequenceNumber();
        if (!Win32Input.SendCopyShortcut())
        {
            Log.Debug("no selected text: Windows did not take the key presses");
            return "";
        }

        var changed = await WaitForClipboardChangeAsync(seqBefore, maxAttempts: 10,
            () => disposed || hotkeyCaptureGen != gen || hostWindow is null);
        if (!changed)
        {
            Log.Debug("no selected text: the app did not copy anything");
            // Restore if the copy actually landed (including late arrival or after supersession by a newer press).
            if (!disposed)
            {
                var seqCurrent = Win32Input.GetClipboardSequenceNumber();
                if (seqCurrent != seqBefore)
                {
                    SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
                    await RestoreClipboardAsync(clipboard, previousText, previousSnapshot, wasEmpty, copied: "", seqCurrent, ownerHwnd);
                    SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
                }
            }
            return "";
        }

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        var copied = (await TryReadClipboardTextAsync(clipboard))?.Trim() ?? "";
        var seqAfterCopy = Win32Input.GetClipboardSequenceNumber();
        if (disposed || hotkeyCaptureGen != gen || hostWindow is null)
        {
            if (!disposed)
            {
                SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
                await RestoreClipboardAsync(clipboard, previousText, previousSnapshot, wasEmpty, copied, seqAfterCopy, ownerHwnd);
                SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
            }
            return "";
        }

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        await RestoreClipboardAsync(clipboard, previousText, previousSnapshot, wasEmpty, copied, seqAfterCopy, ownerHwnd);
        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
        return copied;
    }

    [SupportedOSPlatform("windows")]
    async Task RestoreClipboardAsync(
        IClipboard clipboard,
        string? previousText,
        Win32Input.ClipboardSnapshot? previousSnapshot,
        bool wasEmpty,
        string copied,
        uint seqAfterCopy,
        IntPtr ownerHwnd = default)
    {
        var effectiveOwner = hostHandle != IntPtr.Zero
            ? hostHandle
            : (ownerHwnd != IntPtr.Zero && Win32Input.IsWindow(ownerHwnd) ? ownerHwnd : IntPtr.Zero);
        if (!string.IsNullOrEmpty(previousText))
        {
            // Only restore if nothing else wrote to the clipboard since our capture.
            if (Win32Input.GetClipboardSequenceNumber() != seqAfterCopy)
                return;
            // Restoring prior clipboard text is a synthetic write; keep it out of clipboard history/cloud sync.
            await TrySetClipboardTextAsync(clipboard, previousText, sensitive: true, effectiveOwner);
        }
        else if (previousSnapshot is { Entries.Count: > 0 })
        {
            Win32Input.TryRestoreClipboardSnapshot(effectiveOwner, previousSnapshot, seqAfterCopy);
        }
        else if (wasEmpty || Win32Input.IsClipboardMonitoringExcluded() || ContainsDetectedSecret(copied))
        {
            Win32Input.TryClearClipboardIfSequenceUnchanged(effectiveOwner, seqAfterCopy);
        }
    }

    static async Task<string?> TryReadClipboardTextOnceAsync(IClipboard clipboard)
    {
        try
        {
            var text = await clipboard.TryGetTextAsync();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    internal static QuickTranslateTrigger BuildGlobalHotkeyTrigger(IntPtr foreground, bool ownWindow, PixelPoint cursor, uint targetPid = 0, string text = "") =>
        new(text, ownWindow ? IntPtr.Zero : foreground, cursor, FromDoubleCopy: false, TargetPid: targetPid);

    internal static bool HasObservedClipboardSince(bool hasObserved, uint lastObservedSeq, uint seqBeforeFirst) =>
        hasObserved && unchecked((int)(lastObservedSeq - seqBeforeFirst)) > 0;

    void HandleRawInput(IntPtr lParam)
    {
        if (disposed || !OperatingSystem.IsWindows() || !settingsService.Settings.DoubleCopyEnabled) return;
        if (!Win32Input.TryGetRawKeyboard(lParam, out var device, out var vKey, out var flags)) return;
        if (vKey is not (Win32Input.VK_C or Win32Input.VK_INSERT)) return;

        if ((flags & Win32Input.RI_KEY_BREAK) != 0)
        {
            cKeyDown = false;
            return;
        }

        if (device == IntPtr.Zero) return;

        var foreground = Win32Input.GetForegroundWindow();
        var nowTick = Environment.TickCount64;

        // Recover if a prior key-up was missed across UAC, lock screen, or an elevated window:
        // OS keyboard auto-repeat stays in the same foreground window and fires within ~1000ms.
        if (cKeyDown && (foreground != cKeyDownForeground || nowTick - cKeyDownAt > 1200))
        {
            cKeyDown = false;
        }

        if (cKeyDown)
        {
            cKeyDownAt = nowTick; // refresh on key auto-repeat while physically holding Ctrl+C
            return;
        }

        if (IsOwnProcessWindow(foreground) || !Win32Input.AreCopyModifiersDown(vKey)) return;

        cKeyDown = true;
        cKeyDownAt = nowTick;
        cKeyDownForeground = foreground;

        var seq = Win32Input.GetClipboardSequenceNumber();
        var now = DateTimeOffset.UtcNow;
        ctrlCTracker.SetShortcut(vKey, shift: Win32Input.IsKeyCurrentlyDown(Win32Input.VK_SHIFT));
        if (!ctrlCTracker.OnPress(seq, foreground, now, out var seqBeforeFirst, out var seqAtSecond)) return;

        // Snapshot press #1's clipboard digest only when it actually came from press #1 (or later),
        // never from an unrelated older copy before press #1.
        byte[]? firstPressHash = null;
        var hasHashFromFirstPress = HasObservedClipboardSince(hasObservedClipboardSeq, lastObservedClipboardSeq, seqBeforeFirst);
        if (hasHashFromFirstPress)
            doubleCopy.TryCopyLastHash(now, out firstPressHash);
        var waitSeq = hasHashFromFirstPress && seqAtSecond == lastObservedClipboardSeq
            ? seqAtSecond
            : seqBeforeFirst;
        doubleCopy.SuppressFor(TimeSpan.FromMilliseconds(600), now);
        var cursor = Win32Input.GetCursorPosition();
        var pid = Win32Input.GetWindowProcessId(foreground);
        _ = RunGuardedAsync(() => HandleDoubleCtrlCAsync(seqBeforeFirst, waitSeq, firstPressHash, foreground, pid, cursor));
    }

    internal async Task HandleDoubleCtrlCAsync(uint seqBeforeFirst, uint waitSeq, byte[]? firstPressHash, IntPtr foreground, uint targetPid, PixelPoint cursor)
    {
        try
        {
            if (disposed || !OperatingSystem.IsWindows() || !settingsService.Settings.DoubleCopyEnabled) return;
            var clipboard = hostWindow?.Clipboard;
            if (clipboard is null) return;

            if (waitSeq == seqBeforeFirst)
            {
                // Press #1 had not advanced the clipboard (or press #2 already landed before WM_INPUT):
                // require the clipboard sequence to differ from seqBeforeFirst so terminal SIGINT never triggers.
                if (!await WaitForClipboardChangeAsync(seqBeforeFirst, maxAttempts: 6,
                        () => disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled))
                    return;
            }
            else
            {
                // Press #1 already advanced the clipboard. Wait briefly for press #2 to land in case it
                // writes different text, while still allowing apps that skip redundant identical writes.
                _ = await WaitForClipboardChangeAsync(waitSeq, maxAttempts: 3,
                    () => disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled);
                if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
                if (Win32Input.GetClipboardSequenceNumber() == seqBeforeFirst)
                    return;
            }

            if (Win32Input.GetForegroundWindow() != foreground)
                return;

            if (Win32Input.IsClipboardMonitoringExcluded())
                return;

            var text = await TryReadClipboardTextAsync(clipboard);
            if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
            if (string.IsNullOrWhiteSpace(text)) return;

            if (firstPressHash is not null)
            {
                var secondHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(firstPressHash, secondHash))
                    {
                        // User copied different text on press #2: treat it as a fresh first copy instead of double-copy.
                        var now = DateTimeOffset.UtcNow;
                        doubleCopy.SeedCopy(text, now);
                        ctrlCTracker.OnPress(waitSeq, foreground, now, out _, out _);
                        return;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secondHash);
                }
            }

            QuickTranslateRequested?.Invoke(new QuickTranslateTrigger(
                text.Trim(),
                foreground,
                cursor,
                FromDoubleCopy: true,
                TargetPid: targetPid));
        }
        finally
        {
            if (firstPressHash is not null)
                CryptographicOperations.ZeroMemory(firstPressHash);
        }
    }

    [SupportedOSPlatform("windows")]
    static async Task<bool> WaitForClipboardChangeAsync(uint baselineSeq, int maxAttempts, Func<bool> shouldCancel)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            if (Win32Input.GetClipboardSequenceNumber() != baselineSeq)
                return true;
            await Task.Delay(20);
            if (shouldCancel())
                return false;
        }

        return Win32Input.GetClipboardSequenceNumber() != baselineSeq;
    }

    /// <summary>Remembers the first copy for <see cref="HandleDoubleCtrlCAsync"/>. Never opens Quick Translate itself:
    /// an app that writes the same text twice looks here just like a double Ctrl+C.</summary>
    internal async Task HandleClipboardUpdateAsync()
    {
        if (disposed || !OperatingSystem.IsWindows() || !settingsService.Settings.DoubleCopyEnabled) return;

        if (IsOwnProcessWindow(Win32Input.GetForegroundWindow())) return;

        if (Win32Input.IsClipboardMonitoringExcluded())
            return;

        var clipboard = hostWindow?.Clipboard;
        if (clipboard is null) return;

        var now = DateTimeOffset.UtcNow;
        await clipboardUpdateGate.WaitAsync();
        try
        {
            if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
            var text = await TryReadClipboardTextAsync(clipboard);
            if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
            var observedSeq = Win32Input.GetClipboardSequenceNumber();
            // A repeated write clears the detector, but the second Ctrl+C still has to be compared with this text.
            if (doubleCopy.OnClipboardText(text, now))
                doubleCopy.SeedCopy(text, now);
            if (!string.IsNullOrWhiteSpace(text))
            {
                lastObservedClipboardSeq = observedSeq;
                hasObservedClipboardSeq = true;
            }
        }
        finally
        {
            clipboardUpdateGate.Release();
        }
    }

    static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return false;
        _ = Win32Input.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    internal async Task<string?> TryReadClipboardTextWithFallbackAsync(IClipboard? clipboard, CancellationToken ct = default)
    {
        var dataControl = waylandDataControl;
        if (IsNativeWayland && (!IsOwnWindowActive() || clipboard is null) && dataControl is { HasDataControl: true })
        {
            var bgText = await dataControl.TryReadSelectionTextAsync(ct);
            if (!string.IsNullOrEmpty(bgText))
                return bgText;
        }

        if (clipboard is not null)
        {
            var text = await TryReadClipboardTextAsync(clipboard);
            if (!string.IsNullOrEmpty(text))
                return text;
        }

        if (IsNativeWayland && dataControl is { HasDataControl: true })
            return await dataControl.TryReadSelectionTextAsync(ct);

        if (OperatingSystem.IsMacOS())
        {
            var pbText = MacOsInput.TryGetPasteboardString();
            if (!string.IsNullOrEmpty(pbText))
                return pbText;
        }

        return null;
    }

    internal static async Task<string?> TryReadClipboardTextAsync(IClipboard clipboard)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var text = await clipboard.TryGetTextAsync();
                if (!string.IsNullOrEmpty(text)) return text;
            }
            catch
            {
                // The copying app or clipboard history may briefly hold OpenClipboard; retry shortly.
            }
            if (attempt < 2) await Task.Delay(20);
        }
        return null;
    }

    internal static DataTransfer BuildSensitiveDataTransfer(string text)
    {
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, text);
        item.Set(SecretHintFormat, Encoding.UTF8.GetBytes(WaylandDataControlClient.SecretHintValue));
        var transfer = new DataTransfer();
        transfer.Add(item);
        return transfer;
    }

    internal static async Task<bool> TrySetClipboardTextAsync(IClipboard clipboard, string text,
        bool sensitive = false, IntPtr ownerHwnd = default, Func<IntPtr, string, bool>? setSensitive = null,
        bool? attachWaylandSecretHint = null, CancellationToken ct = default)
    {
        var useWaylandSecretHint = attachWaylandSecretHint ?? (LinuxSession.IsNativeWayland || LinuxSession.IsX11);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (ct.IsCancellationRequested)
                return false;
            try
            {
                if (sensitive && setSensitive is not null)
                {
                    if (setSensitive(ownerHwnd, text))
                        return true;
                }
                else if (sensitive && OperatingSystem.IsWindows() && !useWaylandSecretHint)
                {
                    // Never fall back to unprotected SetTextAsync for sensitive text on Windows;
                    // retry Win32 sensitive clipboard write on transient OpenClipboard contention.
                    if (Win32Input.TrySetSensitiveClipboardText(ownerHwnd, text))
                        return true;
                }
                else if (sensitive && useWaylandSecretHint)
                {
                    // Attach x-kde-passwordManagerHint="secret" alongside text/plain via DataTransfer.
                    using var transfer = BuildSensitiveDataTransfer(text);
                    await clipboard.SetDataAsync(transfer);
                    return true;
                }
                else
                {
                    await clipboard.SetTextAsync(text);
                    return true;
                }
            }
            catch
            {
                // Another app or clipboard history may briefly hold OpenClipboard; retry shortly.
            }
            if (attempt < 2)
            {
                try
                {
                    await Task.Delay(20, ct);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }
        return false;
    }

    bool IsMacOsAccessibilityGranted() =>
        macOsPermissions is not null
            ? macOsPermissions.Check(MacOsPermissionKind.Accessibility).State == MacOsPermissionState.Granted
            : MacOsInterop.IsAccessibilityTrustedSafe();

    void AdvanceMacOsPasteboardChangeCount()
    {
        if (OperatingSystem.IsMacOS())
            macOsPasteboardTracker.AdvanceObservedChangeCount(MacOsInput.GetPasteboardChangeCount());
    }

    void AttachMacOs()
    {
        UpdateOwnWindowActiveState();
        isActiveSubscription = WindowBase.IsActiveProperty.Changed.Subscribe(
            new ActionObserver<AvaloniaPropertyChangedEventArgs<bool>>(_ => UpdateOwnWindowActiveState()));

        macOsHotkeyBackend = new MacOsGlobalHotkeyBackend(HotkeyId);
        macOsHotkeyBackend.HotkeyPressed += OnMacOsHotkeyPressed;
        macOsContextHotkeyBackend = new MacOsGlobalHotkeyBackend(ContextHotkeyId);
        macOsContextHotkeyBackend.HotkeyPressed += OnMacOsContextHotkeyPressed;

        macOsPasteboardTracker.AdvanceObservedChangeCount(MacOsInput.GetPasteboardChangeCount());
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        timer.Tick += OnMacOsPasteboardTimerTick;
        macOsPasteboardTimer = timer;
    }

    void DetachMacOs()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        if (macOsPasteboardTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnMacOsPasteboardTimerTick;
            macOsPasteboardTimer = null;
        }

        if (macOsHotkeyBackend is { } backend)
        {
            backend.HotkeyPressed -= OnMacOsHotkeyPressed;
            backend.Dispose();
            macOsHotkeyBackend = null;
        }

        if (macOsContextHotkeyBackend is { } contextBackend)
        {
            contextBackend.HotkeyPressed -= OnMacOsContextHotkeyPressed;
            contextBackend.Dispose();
            macOsContextHotkeyBackend = null;
        }

        macOsPasteboardTracker.Reset();

        if (!IsNativeWayland)
        {
            isActiveSubscription?.Dispose();
            isActiveSubscription = null;
            Volatile.Write(ref anyOwnWindowActive, false);
        }
    }

    void ApplyMacOsSettings()
    {
        if (!OperatingSystem.IsMacOS() || hostWindow is null)
            return;

        macOsHotkeyBackend?.Unregister();
        macOsContextHotkeyBackend?.Unregister();
        doubleCopy.Reset();

        var settings = settingsService.Settings;
        if (settings.DoubleCopyEnabled)
        {
            macOsPasteboardTracker.AdvanceObservedChangeCount(MacOsInput.GetPasteboardChangeCount());
            macOsPasteboardTimer?.Start();
        }
        else
        {
            macOsPasteboardTimer?.Stop();
            macOsPasteboardTracker.Reset();
        }

        RegisterHotkeys((binding, asContext) =>
            (asContext ? macOsContextHotkeyBackend : macOsHotkeyBackend)?.Register(binding) == true ? null : "macOS refused it");
    }

    void OnMacOsHotkeyPressed() => HandleMacOsHotkey(asContext: false);
    void OnMacOsContextHotkeyPressed() => HandleMacOsHotkey(asContext: true);

    void HandleMacOsHotkey(bool asContext)
    {
        if (disposed || !OperatingSystem.IsMacOS())
            return;

        var pid = MacOsInput.GetFrontmostProcessId();
        var ownWindow = pid <= 0 || MacOsInput.IsOwnProcess(pid) || MacOsInput.IsOwnApplicationActive();
        var targetWindow = ownWindow ? IntPtr.Zero : new IntPtr(pid);
        var targetPid = ownWindow ? 0u : (uint)pid;
        var cursor = MacOsInput.GetCursorPosition(hostWindow);
        var gen = ++hotkeyCaptureGen;

        _ = RunGuardedAsync(() => HandleMacOsGlobalHotkeyAsync(gen, targetWindow, ownWindow, targetPid, cursor, asContext));
    }

    async Task HandleMacOsGlobalHotkeyAsync(int gen, IntPtr targetWindow, bool ownWindow, uint targetPid, PixelPoint cursor,
        bool asContext)
    {
        if (disposed || !OperatingSystem.IsMacOS())
            return;

        var prev = activeCaptureTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activeCaptureTask = tcs.Task;
        try
        {
            if (prev is not null)
                await prev;

            if (disposed || hotkeyCaptureGen != gen)
                return;

            var captured = "";
            if (!ownWindow && targetWindow != IntPtr.Zero && IsMacOsAccessibilityGranted())
                captured = await CaptureMacOsSelectedTextAsync(gen);

            if (disposed || hotkeyCaptureGen != gen)
                return;

            QuickTranslateRequested?.Invoke(
                BuildGlobalHotkeyTrigger(targetWindow, ownWindow, cursor, targetPid, captured) with { AsContext = asContext });
        }
        finally
        {
            if (ReferenceEquals(activeCaptureTask, tcs.Task))
                activeCaptureTask = null;
            tcs.TrySetResult();
        }
    }

    async Task<string> CaptureMacOsSelectedTextAsync(int gen)
    {
        if (!OperatingSystem.IsMacOS() || disposed || hotkeyCaptureGen != gen || hostWindow is null)
            return "";

        nint changeBefore;
        bool wasEmpty;
        string? previousText;
        MacOsInput.PasteboardSnapshot? previousSnapshot;
        var reads = 0;
        do
        {
            changeBefore = MacOsInput.GetPasteboardChangeCount();
            wasEmpty = MacOsInput.IsPasteboardEmpty();
            previousText = wasEmpty ? null : MacOsInput.TryGetPasteboardString();
            // Taken even when there is text: copied files and formatted text also carry a plain-text version.
            previousSnapshot = wasEmpty ? null : MacOsInput.TrySnapshotPasteboard();
            reads++;
        }
        // The user's own copy can land during a slow read; read once more, or restoring would overwrite it.
        while (reads < 2 && MacOsInput.GetPasteboardChangeCount() != changeBefore);
        if (disposed || hotkeyCaptureGen != gen || hostWindow is null)
            return "";

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        if (!MacOsInput.SendCopyShortcut())
            return "";

        var changed = false;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (MacOsInput.GetPasteboardChangeCount() != changeBefore)
            {
                changed = true;
                break;
            }
            await Task.Delay(20);
            if (disposed || hotkeyCaptureGen != gen || hostWindow is null)
                break;
        }

        if (!changed)
        {
            if (!disposed)
            {
                var changeCurrent = MacOsInput.GetPasteboardChangeCount();
                if (changeCurrent != changeBefore)
                {
                    SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
                    RestoreMacOsClipboard(previousText, previousSnapshot, wasEmpty, copied: "", changeCurrent);
                    SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
                }
            }
            return "";
        }

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        var excluded = MacOsInput.IsClipboardMonitoringExcluded();
        var copied = excluded ? "" : (MacOsInput.TryGetPasteboardString()?.Trim() ?? "");
        var changeAfterCopy = MacOsInput.GetPasteboardChangeCount();

        if (disposed || hotkeyCaptureGen != gen || hostWindow is null)
        {
            if (!disposed)
            {
                SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
                RestoreMacOsClipboard(previousText, previousSnapshot, wasEmpty, copied, changeAfterCopy);
                SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
            }
            return "";
        }

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        RestoreMacOsClipboard(previousText, previousSnapshot, wasEmpty, copied, changeAfterCopy);
        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
        return copied;
    }

    void RestoreMacOsClipboard(
        string? previousText,
        MacOsInput.PasteboardSnapshot? previousSnapshot,
        bool wasEmpty,
        string copied,
        nint changeCountAfterCopy)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        if (previousSnapshot is not null)
        {
            var restored = MacOsInput.TryRestorePasteboardSnapshot(previousSnapshot, changeCountAfterCopy, out var newChangeCount);
            if (restored)
            {
                macOsPasteboardTracker.AdvanceObservedChangeCount(newChangeCount);
                return;
            }
            // Fall back to the plain text below; the count still tells whether another app has written meanwhile.
            changeCountAfterCopy = newChangeCount;
        }

        if (!string.IsNullOrEmpty(previousText))
        {
            if (MacOsInput.GetPasteboardChangeCount() != changeCountAfterCopy)
                return;

            if (MacOsInput.TrySetPasteboardString(previousText, sensitive: true, out var restoredChange))
                macOsPasteboardTracker.AdvanceObservedChangeCount(restoredChange);
        }
        else if (wasEmpty || MacOsInput.IsClipboardMonitoringExcluded() || ContainsDetectedSecret(copied))
        {
            _ = MacOsInput.TryClearPasteboardIfChangeCountUnchanged(changeCountAfterCopy);
            AdvanceMacOsPasteboardChangeCount();
        }
        else
        {
            AdvanceMacOsPasteboardChangeCount();
        }
    }

    void OnMacOsPasteboardTimerTick(object? sender, EventArgs e)
    {
        if (disposed || !OperatingSystem.IsMacOS() || !settingsService.Settings.DoubleCopyEnabled || hostWindow is null)
            return;

        var changeCount = MacOsInput.GetPasteboardChangeCount();
        if (!macOsPasteboardTracker.ShouldProcessChange(changeCount))
            return;

        macOsPasteboardTracker.AdvanceObservedChangeCount(changeCount);

        if (MacOsInput.IsOwnApplicationActive() || IsOwnWindowActive())
            return;

        if (MacOsInput.IsClipboardMonitoringExcluded())
            return;

        var text = MacOsInput.TryGetPasteboardString();
        var triggered = doubleCopy.OnClipboardText(text, DateTimeOffset.UtcNow);
        if (!triggered || string.IsNullOrWhiteSpace(text))
            return;

        var pid = MacOsInput.GetFrontmostProcessId();
        var own = pid <= 0 || MacOsInput.IsOwnProcess(pid);
        if (own)
            return;

        var cursor = MacOsInput.GetCursorPosition(hostWindow);
        var trigger = new QuickTranslateTrigger(
            text.Trim(),
            new IntPtr(pid),
            cursor,
            FromDoubleCopy: true,
            TargetPid: (uint)pid);
        _ = RunGuardedAsync(() => ConfirmMacOsDoubleCopyAsync(trigger));
    }

    async Task ConfirmMacOsDoubleCopyAsync(QuickTranslateTrigger trigger)
    {
        if (!await IsSingleDoubleCopyAsync(MacOsHeldCopyConfirmDelay))
            return;
        if (!disposed && hostWindow is not null && settingsService.Settings.DoubleCopyEnabled && !IsOwnWindowActive())
            QuickTranslateRequested?.Invoke(trigger);
    }

    async Task<bool> PasteToMacOsWindowAsync(
        IntPtr targetWindow,
        string text,
        IClipboard? clipboard,
        uint expectedPid,
        bool sensitive,
        bool requireForeground,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS() || disposed || ct.IsCancellationRequested || string.IsNullOrEmpty(text))
            return false;

        uint pid = 0;
        if (targetWindow != IntPtr.Zero)
        {
            if (!IsMacOsAccessibilityGranted())
                return NotPasted("the Accessibility permission is missing");

            var rawPid = expectedPid != 0
                ? expectedPid
                : (targetWindow.ToInt64() > 0 && targetWindow.ToInt64() <= uint.MaxValue ? (uint)targetWindow.ToInt64() : 0u);
            if (rawPid == 0 || MacOsInput.IsOwnProcess(unchecked((int)rawPid)) || !MacOsInput.IsProcessAlive(rawPid))
                return false;

            pid = rawPid;
            if (requireForeground && !MacOsInput.IsTargetProcessFrontmost(pid))
                return NotPasted("the user went to another app");
        }

        if (disposed || ct.IsCancellationRequested)
            return false;

        var isSensitive = sensitive || ContainsDetectedSecret(text);
        SuppressClipboardMonitoring();

        nint changeCountAfterSet;
        if (MacOsInput.TrySetPasteboardString(text, isSensitive, out changeCountAfterSet))
        {
            macOsPasteboardTracker.AdvanceObservedChangeCount(changeCountAfterSet);
        }
        else if (clipboard is not null &&
                 await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: false, ct: ct))
        {
            changeCountAfterSet = MacOsInput.GetPasteboardChangeCount();
            macOsPasteboardTracker.AdvanceObservedChangeCount(changeCountAfterSet);
        }
        else
        {
            return NotPasted("the clipboard is not available");
        }

        SuppressClipboardMonitoring();

        if (targetWindow == IntPtr.Zero)
        {
            if (disposed || ct.IsCancellationRequested)
            {
                if (isSensitive)
                {
                    _ = MacOsInput.TryClearPasteboardIfChangeCountUnchanged(changeCountAfterSet);
                    AdvanceMacOsPasteboardChangeCount();
                }
                return false;
            }
            return true;
        }

        var sent = false;
        try
        {
            if (disposed || ct.IsCancellationRequested || !MacOsInput.IsProcessAlive(pid))
                return false;

            if (requireForeground)
            {
                if (!MacOsInput.IsTargetProcessFrontmost(pid))
                    return NotPasted("the user went to another app");
            }
            else
            {
                await Task.Delay(40, ct);
                if (disposed || ct.IsCancellationRequested || !MacOsInput.IsProcessAlive(pid))
                    return false;

                _ = MacOsInput.ActivateProcess(pid);
                for (var i = 0; i < 4 && !MacOsInput.IsTargetProcessFrontmost(pid); i++)
                {
                    await Task.Delay(30, ct);
                    if (disposed || ct.IsCancellationRequested || !MacOsInput.IsProcessAlive(pid))
                        return false;
                    if (i == 0)
                        _ = MacOsInput.ActivateProcess(pid);
                }

                if (disposed || ct.IsCancellationRequested || !MacOsInput.IsTargetProcessFrontmost(pid))
                    return NotPasted("the app did not come to the front");
            }

            if (disposed || ct.IsCancellationRequested)
                return false;

            sent = MacOsInput.SendPasteShortcut();
            return sent || NotPasted("macOS did not take the key presses");
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (isSensitive)
            {
                if (sent)
                    await Task.Delay(150);
                _ = MacOsInput.TryClearPasteboardIfChangeCountUnchanged(changeCountAfterSet);
                AdvanceMacOsPasteboardChangeCount();
            }
        }
    }

    void AttachWayland()
    {
        lock (waylandLifecycleLock)
        {
            waylandScope = new WaylandLifecycleScope();
        }
        wasNeedsOnboarding = settingsService.Settings.NeedsOnboarding;
        portalProbedOnce = false;
        appliedWaylandHotkey = null;
        lastObservedWaylandSettingHotkey = null;
        lastObservedWaylandSettingEnabled = null;
        Volatile.Write(ref pendingWaylandRebind, 0);
        WaylandPortalFailureKind = PortalRegistrationFailureKind.None;
        desktopIntegration?.RefreshManagedExecIfOutdated();
        UpdateOwnWindowActiveState();
        isActiveSubscription = WindowBase.IsActiveProperty.Changed.Subscribe(
            new ActionObserver<AvaloniaPropertyChangedEventArgs<bool>>(_ => UpdateOwnWindowActiveState()));

        var dataControl = createWaylandDataControl?.Invoke(doubleCopy, IsOwnWindowActive)
            ?? new WaylandDataControlClient(doubleCopy, IsOwnWindowActive);
        dataControl.DoubleCopyTriggered += OnWaylandDoubleCopyTriggered;
        dataControl.MonitorDoubleCopy = settingsService.Settings.DoubleCopyEnabled;
        waylandDataControl = dataControl;
        waylandConnectTask = RunTrackedWaylandTask(ct => ConnectWaylandDataControlAsync(dataControl, ct));

        // org.freedesktop.portal.RemoteDesktop (auto-paste on KDE, wlroots, GNOME without the extension): a plain
        // availability probe, never a permission dialog. Skipped when tests inject their own fakes.
        if (shellBridgeOverride is null && createWaylandDataControl is null && isNativeWaylandOverride is null)
        {
            _ = RunTrackedWaylandTask(async ct =>
                LinuxSession.SetRemoteDesktopPortalAvailable(
                    await XdgPortalRemoteDesktopClient.Default.ProbeAvailabilityAsync(ct).ConfigureAwait(false)));
        }

        // Optional GNOME Shell extension: lazily detected (it may be enabled after startup); silent when absent.
        shellMonitor = ShellBridge.MonitorSelectionChanges(
            OnShellSelectionChanged,
            available => LinuxSession.SetShellExtensionAvailable(available));

        var portal = createPortalClient?.Invoke() ?? new XdgPortalGlobalShortcutsClient(
            isDesktopIntegrationInstalled: desktopIntegration is null ? null : () => desktopIntegration.GetStatus().IsInstalled);
        portal.Activated += OnPortalShortcutActivated;
        portal.ContextActivated += OnPortalContextShortcutActivated;
        portal.ShortcutsChanged += OnPortalShortcutsChanged;
        portal.RegistrationStatusChanged += OnPortalRegistrationStatusChanged;
        portalShortcuts = portal;
    }

    void DetachWayland()
    {
        isActiveSubscription?.Dispose();
        isActiveSubscription = null;
        Volatile.Write(ref anyOwnWindowActive, false);

        WaylandLifecycleScope? scope;
        var shouldDisposeScope = false;
        lock (waylandLifecycleLock)
        {
            scope = waylandScope;
            waylandScope = null;
            if (scope is not null)
            {
                scope.Detached = true;
                shouldDisposeScope = scope.ActiveUsers == 0;
            }
        }
        waylandConnectTask = null;

        var monitor = shellMonitor;
        shellMonitor = null;
        try { monitor?.Dispose(); } catch (Exception) { }

        if (scope is not null)
        {
            try { scope.Cts.Cancel(); } catch (Exception) { }
            if (shouldDisposeScope)
                scope.Cts.Dispose();
        }

        var dataControl = waylandDataControl;
        waylandDataControl = null;
        if (dataControl is not null)
        {
            dataControl.DoubleCopyTriggered -= OnWaylandDoubleCopyTriggered;
            try { dataControl.Dispose(); } catch (Exception) { }
        }

        var portal = portalShortcuts;
        portalShortcuts = null;
        if (portal is not null)
        {
            portal.Activated -= OnPortalShortcutActivated;
            portal.ContextActivated -= OnPortalContextShortcutActivated;
            portal.ShortcutsChanged -= OnPortalShortcutsChanged;
            portal.RegistrationStatusChanged -= OnPortalRegistrationStatusChanged;
            try { portal.Dispose(); } catch (Exception) { }
        }

        appliedWaylandHotkey = null;
        lastObservedWaylandSettingHotkey = null;
        lastObservedWaylandContextHotkey = null;
        lastObservedWaylandSettingEnabled = null;
        waylandContextError = null;
        suspendedWaylandContextError = null;
        suspendedWaylandContextRebindPending = false;
        Volatile.Write(ref pendingWaylandRebind, 0);
        portalProbedOnce = false;
        wasNeedsOnboarding = false;
        WaylandPortalFailureKind = PortalRegistrationFailureKind.None;
    }

    Task RunTrackedWaylandTask(Func<CancellationToken, Task> work)
    {
        WaylandLifecycleScope scope;
        CancellationToken ct;
        lock (waylandLifecycleLock)
        {
            if (disposed || waylandScope is null || waylandScope.Detached)
                return Task.CompletedTask;
            scope = waylandScope;
            ct = scope.Cts.Token;
            scope.ActiveUsers++;
        }

        return RunTrackedWaylandCoreAsync(work, scope, ct);
    }

    async Task RunTrackedWaylandCoreAsync(Func<CancellationToken, Task> work, WaylandLifecycleScope scope, CancellationToken ct)
    {
        try
        {
            await work(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || scope.Detached || disposed)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested || scope.Detached || disposed)
        {
        }
        catch (Exception ex)
        {
            Log.Error("a Wayland task failed", ex);
        }
        finally
        {
            var shouldDispose = false;
            lock (waylandLifecycleLock)
            {
                if (scope.ActiveUsers > 0)
                    scope.ActiveUsers--;
                if (scope.Detached && scope.ActiveUsers == 0)
                    shouldDispose = true;
            }
            if (shouldDispose)
                scope.Cts.Dispose();
        }
    }

    static async Task ConnectWaylandDataControlAsync(WaylandDataControlClient client, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return;
        await client.ConnectAsync(ct: ct).ConfigureAwait(false);
    }

    async Task ApplyWaylandSettingsAsync(CancellationToken ct)
    {
        var portal = portalShortcuts;
        if (portal is null || disposed || ct.IsCancellationRequested)
            return;

        try
        {
            await waylandPortalGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (disposed || ct.IsCancellationRequested || hostWindow is null || !ReferenceEquals(portalShortcuts, portal))
                return;

            var settings = settingsService.Settings;
            if (waylandDataControl is { } dc)
                dc.MonitorDoubleCopy = settings.DoubleCopyEnabled;

            if (settings.NeedsOnboarding)
            {
                wasNeedsOnboarding = true;
                portalProbedOnce = true;
                var supported = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                DispatchRegistrationState(
                    supported ? PortalRegistrationFailureKind.None : PortalRegistrationFailureKind.PortalUnavailable,
                    null);
                return;
            }

            var onboardingCompletedNow = wasNeedsOnboarding;
            wasNeedsOnboarding = false;

            if (!settings.GlobalHotkeyEnabled || hotkeySuspended)
            {
                if (!settings.GlobalHotkeyEnabled)
                {
                    lastObservedWaylandSettingEnabled = false;
                    lastObservedWaylandSettingHotkey = NormalizeSettingHotkey(settings.GlobalHotkey);
                    Volatile.Write(ref pendingWaylandRebind, 0);
                    suspendedWaylandContextError = null;
                    suspendedWaylandContextRebindPending = false;
                }
                else
                {
                    suspendedWaylandContextError ??= waylandContextError;
                    suspendedWaylandContextRebindPending |= portal.ContextRebindPendingViaDialog;
                }
                if (!portalProbedOnce)
                {
                    portalProbedOnce = true;
                    _ = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                }
                await portal.CloseSessionAsync(ct).ConfigureAwait(false);
                appliedWaylandHotkey = null;
                DispatchRegistrationState(
                    portal.IsSupported ? PortalRegistrationFailureKind.None : PortalRegistrationFailureKind.PortalUnavailable,
                    null);
                return;
            }

            if (!GlobalHotkeyParser.TryParse(settings.GlobalHotkey, out var binding, out var parseError) || binding is null)
            {
                lastObservedWaylandSettingEnabled = true;
                lastObservedWaylandSettingHotkey = settings.GlobalHotkey?.Trim();
                Volatile.Write(ref pendingWaylandRebind, 0);
                portalProbedOnce = true;
                var supported = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                await portal.CloseSessionAsync(ct).ConfigureAwait(false);
                appliedWaylandHotkey = null;
                DispatchRegistrationState(
                    supported ? PortalRegistrationFailureKind.ShortcutConflictOrFailed : PortalRegistrationFailureKind.PortalUnavailable,
                    supported ? parseError : null);
                return;
            }

            var rebindRequested = Interlocked.Exchange(ref pendingWaylandRebind, 0) != 0;
            var hotkeyChanged = rebindRequested ||
                (lastObservedWaylandSettingHotkey is not null &&
                 !string.Equals(lastObservedWaylandSettingHotkey, binding.Canonical, StringComparison.Ordinal)) ||
                lastObservedWaylandSettingEnabled == false;

            lastObservedWaylandSettingEnabled = true;
            lastObservedWaylandSettingHotkey = binding.Canonical;

            if (portal.IsBound && !hotkeyChanged && !onboardingCompletedNow)
                return;

            portalProbedOnce = true;
            var bound = await BindPortalHotkeysAsync(portal, binding, forceRebind: hotkeyChanged, ct).ConfigureAwait(false);

            if (disposed || ct.IsCancellationRequested || !ReferenceEquals(portalShortcuts, portal))
                return;

            if (bound)
            {
                appliedWaylandHotkey = portal.ActiveTriggerCanonical
                    ?? (portal.ActiveTriggerDescription is null &&
                        XdgPortalGlobalShortcutsClient.HasShortcutBound(portal.ActiveShortcuts)
                        ? binding.Canonical
                        : null);

                if (!hotkeyChanged &&
                    !string.IsNullOrEmpty(portal.ActiveTriggerCanonical) &&
                    !string.Equals(portal.ActiveTriggerCanonical, binding.Canonical, StringComparison.Ordinal))
                {
                    SyncExternalWaylandHotkeyToSettings(portal.ActiveTriggerCanonical);
                }
            }
            else
            {
                appliedWaylandHotkey = null;
            }

            var (failureKind, effectiveError) = ClassifyPortalResult(portal, bound);
            LogRegistration(binding.Canonical, bound ? null : $"portal result {failureKind}");
            DispatchRegistrationState(failureKind, effectiveError);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested || disposed || !ReferenceEquals(portalShortcuts, portal))
        {
        }
        catch (Exception ex)
        {
            Log.Error("applying the hotkey settings through the portal failed", ex);
        }
        finally
        {
            waylandPortalGate.Release();
        }
    }

    async Task<bool> BindPortalHotkeysAsync(
        XdgPortalGlobalShortcutsClient portal, GlobalHotkeyBinding binding, bool forceRebind, CancellationToken ct)
    {
        var priorSuspendedError = suspendedWaylandContextError;
        var priorSuspendedPending = suspendedWaylandContextRebindPending;
        suspendedWaylandContextError = null;
        suspendedWaylandContextRebindPending = false;

        var contextHotkey = settingsService.Settings.ContextHotkey;
        GlobalHotkeyBinding? contextBinding = null;
        string? contextParseError = null;
        if (!string.IsNullOrWhiteSpace(contextHotkey) &&
            (!GlobalHotkeyParser.TryParse(contextHotkey, out contextBinding, out contextParseError) || contextBinding is null))
        {
            contextBinding = null;
        }
        lastObservedWaylandContextHotkey = NormalizeSettingHotkey(contextHotkey);
        waylandContextError = contextParseError;

        var bound = await portal.EnsureRegisteredAsync(
            binding,
            forceRebind,
            description: Loc.T("Tray_QuickTranslate"),
            contextBinding: contextBinding,
            contextDescription: Loc.T("Settings_Display_ContextShortcut_Title"),
            ct: ct).ConfigureAwait(false);
        if (!bound || contextBinding is null || disposed)
            return bound;

        if (portal.ContextShortcutRefused)
        {
            Log.Info($"hotkey {contextBinding.Canonical} turned off: the desktop or the user refused it");
            waylandContextError = Loc.T("Services_Hotkey_ContextRegisterFailed", contextBinding.Canonical);
            SyncExternalWaylandHotkeyToSettings("", asContext: true); // otherwise the desktop would ask again on every start
        }
        else if (!portal.ContextRebindPendingViaDialog &&
                 portal.ActiveContextTriggerCanonical is { } actual &&
                 actual != contextBinding.Canonical)
        {
            var collidesWithMain = GlobalHotkeyParser.AreSame(binding.Canonical, actual);
            if (!forceRebind && priorSuspendedPending)
            {
                portal.RestoreContextRebindPendingViaDialog();
            }
            else if (forceRebind || collidesWithMain || priorSuspendedError is not null)
            {
                waylandContextError = Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", actual, contextBinding.Canonical);
            }
            if (!collidesWithMain && !priorSuspendedPending && priorSuspendedError is null)
                SyncExternalWaylandHotkeyToSettings(actual, asContext: true);
        }
        else if (!portal.ContextRebindPendingViaDialog && !portal.HasContextKeys)
        {
            if (!forceRebind && priorSuspendedPending)
                portal.RestoreContextRebindPendingViaDialog();
            else if (forceRebind || priorSuspendedError is not null)
                // Only after a change by the user or when restoring a prior warning across suspend/resume:
                // Hyprland never names the keys on startup, even when they work.
                waylandContextError = Loc.T("Services_Hotkey_WaylandNoContextKeys", contextBinding.Canonical);
        }
        return bound;
    }

    public async Task<bool> TriggerWaylandPortalRegistrationAsync(string? hotkeySpec = null, CancellationToken ct = default)
    {
        if (disposed || !IsNativeWayland || ct.IsCancellationRequested)
            return false;

        try
        {
            await waylandPortalGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        XdgPortalGlobalShortcutsClient? temporaryPortal = null;
        try
        {
            if (disposed || ct.IsCancellationRequested)
                return false;

            var portal = portalShortcuts;
            if (portal is null)
            {
                temporaryPortal = createPortalClient?.Invoke() ?? new XdgPortalGlobalShortcutsClient(
                    isDesktopIntegrationInstalled: desktopIntegration is null ? null : () => desktopIntegration.GetStatus().IsInstalled);
                portal = temporaryPortal;
            }

            portalProbedOnce = true;
            var supported = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
            if (!supported)
            {
                DispatchRegistrationState(PortalRegistrationFailureKind.PortalUnavailable, null);
                return false;
            }

            var settings = settingsService.Settings;
            var effectiveSpec = !string.IsNullOrWhiteSpace(hotkeySpec)
                ? hotkeySpec
                : (!string.IsNullOrWhiteSpace(settings.GlobalHotkey) ? settings.GlobalHotkey : AppSettings.DefaultGlobalHotkey);

            if (!GlobalHotkeyParser.TryParse(effectiveSpec, out var binding, out var parseError) || binding is null)
            {
                DispatchRegistrationState(PortalRegistrationFailureKind.ShortcutConflictOrFailed, parseError);
                return false;
            }

            var registered = await portal.RegisterPortalAppIdAsync(force: true, ct).ConfigureAwait(false);
            if (disposed || ct.IsCancellationRequested)
                return false;

            if (!registered)
            {
                var (regFailureKind, regError) = ClassifyPortalResult(portal, bound: false);
                LogRegistration(binding.Canonical, $"portal result {regFailureKind}");
                DispatchRegistrationState(regFailureKind, regError);
                return false;
            }

            var bound = await BindPortalHotkeysAsync(portal, binding, forceRebind: true, ct).ConfigureAwait(false);

            if (disposed || ct.IsCancellationRequested)
                return false;

            if (bound && ReferenceEquals(portalShortcuts, portal))
            {
                appliedWaylandHotkey = portal.ActiveTriggerCanonical
                    ?? (portal.ActiveTriggerDescription is null &&
                        XdgPortalGlobalShortcutsClient.HasShortcutBound(portal.ActiveShortcuts)
                        ? binding.Canonical
                        : null);
                lastObservedWaylandSettingEnabled = settings.GlobalHotkeyEnabled;
                lastObservedWaylandSettingHotkey = appliedWaylandHotkey ?? binding.Canonical;
            }

            var (failureKind, effectiveError) = ClassifyPortalResult(portal, bound);
            LogRegistration(binding.Canonical, bound ? null : $"portal result {failureKind}");
            DispatchRegistrationState(failureKind, effectiveError);
            return bound;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("registering the hotkey through the portal failed", ex);
            return false;
        }
        finally
        {
            if (temporaryPortal is not null)
            {
                try { await temporaryPortal.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            waylandPortalGate.Release();
        }
    }

    public async Task CloseWaylandPortalSessionAsync(CancellationToken ct = default)
    {
        if (disposed || !IsNativeWayland || ct.IsCancellationRequested)
            return;

        try
        {
            await waylandPortalGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (disposed || ct.IsCancellationRequested)
                return;

            if (portalShortcuts is { } portal)
                await portal.CloseSessionAsync(ct).ConfigureAwait(false);

            appliedWaylandHotkey = null;
            var failureKind = desktopIntegration is not null && !desktopIntegration.GetStatus().IsInstalled
                ? PortalRegistrationFailureKind.MissingDesktopIntegration
                : PortalRegistrationFailureKind.None;
            DispatchRegistrationState(failureKind, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            waylandPortalGate.Release();
        }
    }

    static string? JoinRegistrationErrors(string? primary, string? secondary) => (primary, secondary) switch
    {
        (not null, not null) when !string.Equals(primary, secondary, StringComparison.Ordinal) => $"{primary}\n{secondary}",
        _ => primary ?? secondary,
    };

    (PortalRegistrationFailureKind Kind, string? Error) ClassifyPortalResult(XdgPortalGlobalShortcutsClient portal, bool bound)
    {
        if (bound)
        {
            if (portal.FailureKind == PortalRegistrationFailureKind.DesktopKeptExistingShortcut)
                return (PortalRegistrationFailureKind.DesktopKeptExistingShortcut,
                    JoinRegistrationErrors(portal.RegistrationError, waylandContextError));
            return (PortalRegistrationFailureKind.None, waylandContextError);
        }

        if (!portal.IsSupported || portal.FailureKind == PortalRegistrationFailureKind.PortalUnavailable)
            return (PortalRegistrationFailureKind.PortalUnavailable, null);

        if (portal.FailureKind == PortalRegistrationFailureKind.MissingDesktopIntegration)
            return (PortalRegistrationFailureKind.MissingDesktopIntegration, null);

        if (portal.FailureKind == PortalRegistrationFailureKind.CancelledByUser)
            return (PortalRegistrationFailureKind.CancelledByUser,
                JoinRegistrationErrors(portal.RegistrationError, waylandContextError));

        if (desktopIntegration is not null && !desktopIntegration.GetStatus().IsInstalled)
            return (PortalRegistrationFailureKind.MissingDesktopIntegration, null);

        return (
            portal.FailureKind == PortalRegistrationFailureKind.None
                ? PortalRegistrationFailureKind.ShortcutConflictOrFailed
                : portal.FailureKind,
            JoinRegistrationErrors(portal.RegistrationError, waylandContextError));
    }

    void OnPortalShortcutsChanged(IReadOnlyList<PortalShortcutInfo> shortcuts)
    {
        if (disposed) return;

        string? canonical = null;
        foreach (var item in shortcuts)
        {
            if (!string.Equals(item.Id, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, StringComparison.Ordinal))
                continue;
            if (XdgPortalGlobalShortcutsClient.TryParseTriggerDescription(item.TriggerDescription, out var parsed) &&
                parsed is not null)
            {
                canonical = parsed.Canonical;
            }
            break;
        }

        if (portalShortcuts is { } portal &&
            !string.IsNullOrWhiteSpace(settingsService.Settings.ContextHotkey))
        {
            var configuredContext = settingsService.Settings.ContextHotkey;
            if (!GlobalHotkeyParser.TryParse(configuredContext, out var parsedConfigured, out var contextParseError) ||
                parsedConfigured is null)
            {
                waylandContextError = contextParseError;
            }
            else if (portal.HasContextKeys)
            {
                var effectiveMain = canonical ?? settingsService.Settings.GlobalHotkey;
                if (portal.ActiveContextTriggerCanonical is { } contextCanonical)
                {
                    if (GlobalHotkeyParser.AreSame(effectiveMain, contextCanonical))
                    {
                        waylandContextError = Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", contextCanonical, parsedConfigured.Canonical);
                    }
                    else
                    {
                        SyncExternalWaylandHotkeyToSettings(contextCanonical, asContext: true);
                        waylandContextError = null;
                    }
                }
                else
                {
                    waylandContextError = null;
                }
            }
            else
            {
                var contextBound = XdgPortalGlobalShortcutsClient.HasShortcutBound(
                    portal.ActiveShortcuts, XdgPortalGlobalShortcutsClient.ContextShortcutId);
                var desktopOmitsAllTriggerNames = contextBound &&
                    portal.ActiveTriggerDescription is null &&
                    portal.ActiveContextTriggerDescription is null;
                waylandContextError = desktopOmitsAllTriggerNames
                    ? null
                    : Loc.T("Services_Hotkey_WaylandNoContextKeys", parsedConfigured.Canonical);
            }
            OnPortalRegistrationStatusChanged(null);
        }

        if (string.IsNullOrEmpty(canonical))
        {
            appliedWaylandHotkey = null;
            return;
        }

        appliedWaylandHotkey = canonical;
        SyncExternalWaylandHotkeyToSettings(canonical);
    }

    void SyncExternalWaylandHotkeyToSettings(string canonical, bool asContext = false)
    {
        if (disposed)
            return;

        if (asContext) lastObservedWaylandContextHotkey = canonical;
        else lastObservedWaylandSettingHotkey = canonical;

        void SyncSettings()
        {
            if (disposed) return;
            var settings = settingsService.Settings;
            if (string.Equals(asContext ? settings.ContextHotkey : settings.GlobalHotkey, canonical, StringComparison.Ordinal))
                return;

            syncingExternalWaylandHotkey = true;
            try
            {
                if (asContext) settings.ContextHotkey = canonical;
                else settings.GlobalHotkey = canonical;
                settingsService.Save();
            }
            catch (Exception ex)
            {
                // Best-effort persistence when syncing a desktop-assigned shortcut.
                Log.Warn("saving the hotkey chosen by the desktop failed", ex);
            }
            finally
            {
                syncingExternalWaylandHotkey = false;
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            SyncSettings();
        else
            Dispatcher.UIThread.Post(SyncSettings);
    }

    void OnPortalRegistrationStatusChanged(string? error)
    {
        if (disposed) return;
        var portal = portalShortcuts;
        if (portal is null)
            return;
        var (failureKind, effectiveError) = ClassifyPortalResult(portal, portal.IsBound);
        DispatchRegistrationState(failureKind, effectiveError);
    }

    void DispatchRegistrationState(PortalRegistrationFailureKind failureKind, string? error)
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyRegistrationState(failureKind, error);
            return;
        }
        Dispatcher.UIThread.Post(() => ApplyRegistrationState(failureKind, error));
    }

    void ApplyRegistrationState(PortalRegistrationFailureKind failureKind, string? error)
    {
        if (disposed) return;
        var effectiveError = failureKind is PortalRegistrationFailureKind.MissingDesktopIntegration
            or PortalRegistrationFailureKind.PortalUnavailable
            ? null
            : error;
        var kindChanged = WaylandPortalFailureKind != failureKind;
        var errorChanged = !string.Equals(RegistrationError, effectiveError, StringComparison.Ordinal);
        if (!kindChanged && !errorChanged)
            return;

        WaylandPortalFailureKind = failureKind;
        RegistrationError = effectiveError;
        RegistrationStatusChanged?.Invoke(effectiveError);
    }

    /// <summary>GNOME Shell extension reported a selection owner change (any thread).</summary>
    internal void OnShellSelectionChanged(string selection)
    {
        var signalTime = DateTimeOffset.UtcNow;
        if (disposed || !string.Equals(selection, "clipboard", StringComparison.Ordinal))
            return;
        if (!IsNativeWayland || !settingsService.Settings.DoubleCopyEnabled)
            return;
        // With data-control the detector is already fed from the compositor; never feed it twice.
        if (waylandDataControl is { HasDataControl: true })
            return;
        if (IsOwnWindowActive())
            return;

        _ = RunTrackedWaylandTask(ct => HandleShellClipboardChangedAsync(signalTime, ct));
    }

    async Task HandleShellClipboardChangedAsync(DateTimeOffset signalTime, CancellationToken ct)
    {
        var text = await ShellBridge.GetSelectionTextAsync("clipboard", ct).ConfigureAwait(false);
        if (disposed || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(text))
            return;
        if (text.Length > WaylandDataControlClient.MaxClipboardReadBytes / 4 || ContainsDetectedSecret(text))
            return; // the extension cannot see the password-manager hint, so be conservative
        if (!settingsService.Settings.DoubleCopyEnabled || IsOwnWindowActive())
            return;

        // Signal-arrival time (not read-completion time) feeds the detector so self-write suppression
        // set by SuppressClipboardMonitoring() lines up exactly like on the data-control path.
        if (doubleCopy.OnClipboardText(text, signalTime))
            OnWaylandDoubleCopyTriggered(text.Trim());
    }

    /// <summary>Reads the selected text through the Shell extension or, without it, through data-control.</summary>
    async Task<string> ReadWaylandPrimarySelectionAsync(CancellationToken ct)
    {
        var shellText = await TryReadShellPrimarySelectionAsync(ct).ConfigureAwait(false);
        if (shellText is not null)
            return shellText;

        if (waylandDataControl is not { HasDataControl: true } dataControl)
            return "";

        var text = await dataControl.TryReadPrimarySelectionTextAsync(ct).ConfigureAwait(false);
        return text?.Trim() ?? "";
    }

    /// <summary>Reads the primary selection through the Shell extension; null when unavailable.</summary>
    async Task<string?> TryReadShellPrimarySelectionAsync(CancellationToken ct)
    {
        try
        {
            var text = await ShellBridge.GetSelectionTextAsync("primary", ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("reading the selected text through the desktop extension failed", ex);
            return null;
        }
    }

    /// <summary>
    /// Makes sure Ctrl+V synthesis is ready (GNOME extension present, or the RemoteDesktop portal session granted).
    /// The portal's one-time permission dialog appears here, while the popup is still on screen.
    /// </summary>
    public async Task<bool> PreparePasteViaShellAsync(CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested)
            return false;
        if (IsX11)
            return x11 is { CanSynthesizeInput: true };
        if (!IsNativeWayland)
            return false;
        try
        {
            var shell = ShellBridge;
            if (!shell.PastesThroughPortal && await shell.IsAvailableAsync(ct).ConfigureAwait(false))
                return true;

            var remoteDesktop = RemoteDesktop;
            if (remoteDesktop is null)
                return false;
            return await remoteDesktop.EnsureSessionAsync(ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn("preparing to paste through the desktop failed", ex);
            return false;
        }
    }

    /// <summary>
    /// After the clipboard was set on native Wayland, asks the active desktop integration to press Ctrl+V:
    /// prefers the GNOME Shell extension (no prompt), falling back to <c>org.freedesktop.portal.RemoteDesktop</c>.
    /// False (clipboard-only behaviour) when not on native Wayland or neither is available.
    /// </summary>
    public async Task<bool> TrySendPasteViaShellAsync(CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested)
            return false;
        if (IsX11)
            return await SendPasteToFocusedX11WindowAsync(ct);
        if (!IsNativeWayland)
            return false;
        try
        {
            var shell = ShellBridge;
            if (await shell.SendPasteAsync(ct).ConfigureAwait(false))
                return true;

            var remoteDesktop = RemoteDesktop;
            if (remoteDesktop is null)
                return false;

            var activeWindow = await shell.GetActiveWindowAsync(ct).ConfigureAwait(false);
            if (shell.PastesThroughPortal)
            {
                // Hakata never pastes into itself.
                if (activeWindow is { IsHakata: true })
                    return false;
            }
            else if (activeWindow is not null)
            {
                // This extension reports truthfully, so false means "do not paste now", not "cannot paste".
                return false;
            }

            return await remoteDesktop.SendPasteAsync(ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn("pasting through the desktop failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Pastes into one specific window: through the GNOME Shell extension, which also writes the clipboard because a
    /// Wayland app without focus cannot, or on KDE through the KWin script and the RemoteDesktop portal. The KDE way may
    /// have to wait for the user's permission; <paramref name="ct"/> stops it before anything is pasted.
    /// </summary>
    internal async Task<ShellPasteResult> TryPasteIntoShellWindowAsync(
        string text,
        ulong? windowId,
        bool activateWindow,
        bool sensitive,
        CancellationToken ct = default)
    {
        if (disposed || !IsNativeWayland || string.IsNullOrEmpty(text))
            return ShellPasteResult.Unsupported;
        if (ct.IsCancellationRequested)
            return ShellPasteResult.NotPasted;
        if (windowId is null or 0)
            return ShellPasteResult.Unsupported;

        var isSensitive = sensitive || ContainsDetectedSecret(text);
        var request = new ShellPasteRequest(text, windowId.Value, activateWindow, isSensitive);

        if (ShellBridge.PastesThroughPortal)
            return await PasteThroughPortalAsync(request, ct);

        SuppressClipboardMonitoring();
        var result = await ShellBridge.PasteTextAsync(request);
        SuppressClipboardMonitoring();
        return result;
    }

    async Task<ShellPasteResult> PasteThroughPortalAsync(ShellPasteRequest request, CancellationToken ct)
    {
        var remoteDesktop = RemoteDesktop;
        if (remoteDesktop is null)
            return ShellPasteResult.Unsupported;

        try
        {
            // First of all: this may show the permission dialog, which takes the focus.
            var canPressKeys = await remoteDesktop.EnsureSessionAsync(ct: ct);
            ct.ThrowIfCancellationRequested();
            if (!canPressKeys)
                return ShellPasteResult.Unsupported;

            var isFocused = await ShellBridge.FocusWindowAsync(request.WindowId, request.ActivateWindow, ct);
            ct.ThrowIfCancellationRequested();
            if (!isFocused)
                return ShellPasteResult.NotPasted;

            var copied = await CopyWithoutFocusAsync(request.Text, request.IsSensitive);
            ct.ThrowIfCancellationRequested();
            if (!copied)
                return ShellPasteResult.Unsupported;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ShellPasteResult.NotPasted;
        }

        var pasted = await remoteDesktop.SendPasteAsync(ct: ct);
        if (!pasted)
            return ShellPasteResult.NotPasted;

        ForgetPastedSecret(request.Text, request.IsSensitive);
        return ShellPasteResult.Pasted;
    }

    /// <summary>
    /// Wipes a pasted secret from the clipboard once the target app has had time to read it. Call it only after a
    /// successful paste: otherwise the user still needs the text. Does nothing for other texts.
    /// </summary>
    internal void ForgetPastedSecret(string text, bool sensitive)
    {
        if (sensitive || ContainsDetectedSecret(text))
            _ = ClearPastedSecretAsync(text, waylandDataControl, hostWindow?.Clipboard);
    }

    async Task ClearPastedSecretAsync(string text, WaylandDataControlClient? dataControl, IClipboard? clipboard)
    {
        await Task.Delay(PastedSecretLifetime);
        if (dataControl is not { HasDataControl: true })
        {
            await TryClearClipboardAsync(clipboard, text);
            return;
        }

        try
        {
            await dataControl.TryClearOwnTextAsync(text);
        }
        catch (Exception)
        {
            // Best effort: the secret hint already kept it out of clipboard managers.
        }
    }

    /// <summary>
    /// Prefers data-control, which needs no focus. <see cref="TryCopyTextAsync"/> goes by Avalonia's window state, which
    /// can still say "active" just after the focus was given to another window.
    /// </summary>
    internal async Task<bool> CopyWithoutFocusAsync(string text, bool sensitive, IClipboard? fallbackClipboard = null)
    {
        if (waylandDataControl is { HasDataControl: true } dataControl)
        {
            SuppressClipboardMonitoring();
            var copied = await dataControl.TrySetSelectionTextAsync(text, sensitive || ContainsDetectedSecret(text));
            SuppressClipboardMonitoring();
            if (copied)
                return true;
        }

        return await TryCopyTextAsync(text, fallbackClipboard, sensitive);
    }

    /// <summary>Best effort: Wayland apps cannot position their own windows.</summary>
    /// <param name="userWindowId">Window the user is working in; it gets the focus back if the toast took it.</param>
    /// <returns>Completes when the toast is placed or that has failed; never faults.</returns>
    internal Task PlaceToastViaShell(string title, string text, ulong? userWindowId, Func<bool> isToastClosed)
    {
        if (disposed || !IsNativeWayland)
            return Task.CompletedTask;
        return RunTrackedWaylandTask(ct => PlaceToastAsync(title, text, userWindowId, isToastClosed, ct));
    }

    async Task PlaceToastAsync(
        string title, string text, ulong? userWindowId, Func<bool> isToastClosed, CancellationToken ct)
    {
        await ShellPlacement.PlaceNearPointerAsync(ShellBridge, () => title, isToastClosed, ct).ConfigureAwait(false);

        // KWin gives the focus to every new window, so what the user types would go to the toast.
        // On GNOME the extension keeps the focus away from it.
        if (!ShellBridge.PastesThroughPortal || userWindowId is null or 0 || isToastClosed())
            return;

        await ShellBridge.FocusWindowAsync(userWindowId.Value, activateWindow: false, ct).ConfigureAwait(false);
        // Also when the user has moved on to another window: that one may be fullscreen too.
        if (!isToastClosed())
            await ShellBridge.ShowOverFullScreenAsync(text, ct).ConfigureAwait(false);
    }

    /// <summary>KDE: repeats the toast's text above a fullscreen window, which may cover the toast.</summary>
    internal void ShowOverFullScreenViaShell(string text)
    {
        if (disposed || !IsNativeWayland || !ShellBridge.PastesThroughPortal)
            return;
        _ = RunTrackedWaylandTask(ct => ShellBridge.ShowOverFullScreenAsync(text, ct));
    }

    /// <summary>KDE: keeps the toast's text above a fullscreen window for as long as the toast is busy.</summary>
    /// <param name="getBusyText">Current text of the toast, or null once it is done. Called on any thread.</param>
    internal void KeepOverFullScreenViaShell(Task toastPlacement, Func<string?> getBusyText)
    {
        if (disposed || !IsNativeWayland || !ShellBridge.PastesThroughPortal)
            return;
        _ = RunTrackedWaylandTask(ct => RepeatOverFullScreenAsync(toastPlacement, getBusyText, ct));
    }

    async Task RepeatOverFullScreenAsync(Task toastPlacement, Func<string?> getBusyText, CancellationToken ct)
    {
        await toastPlacement.ConfigureAwait(false); // it shows the text for the first time
        while (true)
        {
            await Task.Delay(OverFullScreenRepeatInterval, ct).ConfigureAwait(false);
            if (getBusyText() is not { } text)
                return;
            // Also after a "no": the user may switch to a fullscreen window at any time.
            await ShellBridge.ShowOverFullScreenAsync(text, ct).ConfigureAwait(false);
        }
    }

    void OnWaylandDoubleCopyTriggered(string text) =>
        _ = RunTrackedWaylandTask(ct => ConfirmWaylandDoubleCopyAsync(text, ct));

    /// <summary>Call it for every double copy. False when another one came just before or follows at once, which means
    /// Ctrl+C is being held.</summary>
    internal async Task<bool> IsSingleDoubleCopyAsync(TimeSpan confirmDelay, CancellationToken ct = default)
    {
        var previousCandidateAt = Interlocked.Exchange(ref lastDoubleCopyCandidateAt, Stopwatch.GetTimestamp());
        var candidateGen = Interlocked.Increment(ref doubleCopyCandidateGen);

        var stillRepeating = previousCandidateAt != 0 &&
            Stopwatch.GetElapsedTime(previousCandidateAt) < HeldCopyQuietTime;
        if (stillRepeating)
            return false;

        await Task.Delay(confirmDelay, ct).ConfigureAwait(false);
        return Volatile.Read(ref doubleCopyCandidateGen) == candidateGen;
    }

    async Task ConfirmWaylandDoubleCopyAsync(string text, CancellationToken ct)
    {
        if (!await IsSingleDoubleCopyAsync(HeldCopyConfirmDelay, ct).ConfigureAwait(false))
            return;

        var activeWindow = await ShellBridge.GetActiveWindowAsync(ct).ConfigureAwait(false);
        RaiseWaylandDoubleCopy(text, activeWindow?.PasteTargetId, activeWindow?.PasteTargetName);
    }

    void RaiseWaylandDoubleCopy(string text, ulong? shellWindowId, string? shellAppName)
    {
        if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled || string.IsNullOrWhiteSpace(text))
            return;
        if (IsOwnWindowActive())
            return;

        var trigger = new QuickTranslateTrigger(
            text.Trim(),
            IntPtr.Zero,
            default,
            FromDoubleCopy: true,
            ShellWindowId: shellWindowId,
            ShellAppName: shellAppName);
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!disposed && hostWindow is not null && settingsService.Settings.DoubleCopyEnabled && !IsOwnWindowActive())
                QuickTranslateRequested?.Invoke(trigger);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && hostWindow is not null && settingsService.Settings.DoubleCopyEnabled && !IsOwnWindowActive())
                QuickTranslateRequested?.Invoke(trigger);
        });
    }

    void OnPortalShortcutActivated(string? activationToken) => HandlePortalShortcut(activationToken, asContext: false);
    void OnPortalContextShortcutActivated(string? activationToken) => HandlePortalShortcut(activationToken, asContext: true);

    void HandlePortalShortcut(string? activationToken, bool asContext)
    {
        if (disposed || hostWindow is null || !settingsService.Settings.GlobalHotkeyEnabled || hotkeySuspended)
            return;
        // The desktop may still know a context hotkey the user has turned off here.
        if (asContext && string.IsNullOrWhiteSpace(settingsService.Settings.ContextHotkey))
            return;

        var gen = Interlocked.Increment(ref waylandCaptureGen);
        _ = RunTrackedWaylandTask(ct => HandleWaylandQuickTranslateTriggerAsync(gen, activationToken, requireGlobalHotkeyEnabled: true, asContext, ct));
    }

    void OnSingleInstanceQuickTranslateRequested(string? activationToken)
    {
        if (disposed || hostWindow is null)
            return;

        if (IsNativeWayland)
        {
            var gen = Interlocked.Increment(ref waylandCaptureGen);
            _ = RunTrackedWaylandTask(ct => HandleWaylandQuickTranslateTriggerAsync(gen, activationToken, requireGlobalHotkeyEnabled: false, asContext: false, ct));
            return;
        }

        if (IsX11 && x11 is { } x11Backend)
        {
            CaptureX11QuickTranslate(x11Backend, activationToken);
            return;
        }

        var trigger = new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false, TargetPid: 0, ActivationToken: activationToken);
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!disposed && hostWindow is not null)
                QuickTranslateRequested?.Invoke(trigger);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && hostWindow is not null)
                QuickTranslateRequested?.Invoke(trigger);
        });
    }

    async Task HandleWaylandQuickTranslateTriggerAsync(int gen, string? activationToken, bool requireGlobalHotkeyEnabled,
        bool asContext, CancellationToken ct)
    {
        if (disposed || ct.IsCancellationRequested || hostWindow is null)
            return;

        // Asked first: the user may move on while the selection is being read.
        var activeWindow = await ShellBridge.GetActiveWindowAsync(ct).ConfigureAwait(false);
        var pressedInsideHakata = activeWindow?.IsHakata ?? IsOwnWindowActive();

        var connectTask = waylandConnectTask;
        if (connectTask is not null && !connectTask.IsCompleted)
        {
            try
            {
                await connectTask.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Best-effort wait; proceed with empty selection if compositor connection is slow/unavailable.
            }
        }

        if (disposed || ct.IsCancellationRequested || hostWindow is null)
            return;
        if (requireGlobalHotkeyEnabled && (!settingsService.Settings.GlobalHotkeyEnabled || hotkeySuspended))
            return;
        if (Volatile.Read(ref waylandCaptureGen) != gen)
            return;

        // Same as on Windows and X11: pressed inside Hakata, a selection made elsewhere is not what the user means.
        var captured = pressedInsideHakata
            ? ""
            : await ReadWaylandPrimarySelectionAsync(ct).ConfigureAwait(false);

        if (disposed || ct.IsCancellationRequested || hostWindow is null || Volatile.Read(ref waylandCaptureGen) != gen)
            return;

        var trigger = new QuickTranslateTrigger(
            captured,
            IntPtr.Zero,
            default,
            FromDoubleCopy: false,
            TargetPid: 0,
            ActivationToken: activationToken,
            ShellWindowId: activeWindow?.PasteTargetId,
            ShellAppName: activeWindow?.PasteTargetName,
            AsContext: asContext);

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!disposed && hostWindow is not null)
                QuickTranslateRequested?.Invoke(trigger);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && hostWindow is not null)
                QuickTranslateRequested?.Invoke(trigger);
        });
    }

    bool UpdateOwnWindowActiveState()
    {
        var active = false;
        try
        {
            if (hostWindow is { IsActive: true })
            {
                active = true;
            }
            else if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var w in desktop.Windows)
                {
                    if (w.IsActive)
                    {
                        active = true;
                        break;
                    }
                }
            }
        }
        catch (Exception)
        {
            active = false;
        }

        Volatile.Write(ref anyOwnWindowActive, active);
        return active;
    }

    bool IsOwnWindowActive()
    {
        if (Dispatcher.UIThread.CheckAccess())
            return UpdateOwnWindowActiveState();
        return Volatile.Read(ref anyOwnWindowActive);
    }

    sealed class ActionObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => onNext(value);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        settingsService.Saved -= OnSettingsSaved;
        Detach();
    }
}
