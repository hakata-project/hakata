using System;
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

public sealed record QuickTranslateTrigger(
    string Text,
    IntPtr TargetWindow,
    PixelPoint CursorPosition,
    bool FromDoubleCopy,
    uint TargetPid = 0,
    string? ActivationToken = null);

/// <summary>
/// Registers the configured global hotkey and double-copy listener on Windows and native
/// Linux Wayland sessions, and captures selected text. No-ops gracefully on unsupported platforms.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    const int HotkeyId = 0x484B; // "HK"

    internal static readonly DataFormat<byte[]> SecretHintFormat =
        DataFormat.CreateBytesPlatformFormat(WaylandDataControlClient.SecretHintMimeType);

    readonly SettingsService settingsService;
    readonly DoubleCopyDetector doubleCopy = new(minInterval: OperatingSystem.IsMacOS() ? TimeSpan.FromMilliseconds(40) : null);
    readonly DoubleCtrlCTracker ctrlCTracker = new();
    readonly PasteboardPollTracker macOsPasteboardTracker = new();
    readonly SemaphoreSlim clipboardUpdateGate = new(1, 1);
    readonly SemaphoreSlim waylandPortalGate = new(1, 1);
    readonly IMacOsPermissionService? macOsPermissions;
    readonly Func<bool>? isNativeWaylandOverride;
    readonly Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl;
    readonly Func<XdgPortalGlobalShortcutsClient>? createPortalClient;
    Window? hostWindow;
    IntPtr hostHandle;
    MacOsGlobalHotkeyBackend? macOsHotkeyBackend;
    DispatcherTimer? macOsPasteboardTimer;
    bool hotkeyRegistered;
    bool hotkeySuspended;
    bool clipboardListenerAttached;
    bool rawInputRegistered;
    bool hookAttached;
    bool singleInstanceSubscribed;
    bool cKeyDown;
    long cKeyDownAt;
    IntPtr cKeyDownForeground;
    uint lastObservedClipboardSeq;
    bool hasObservedClipboardSeq;
    int hotkeyCaptureGen;
    int waylandCaptureGen;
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
    bool disposed;

    sealed class WaylandLifecycleScope
    {
        public readonly CancellationTokenSource Cts = new();
        public int ActiveUsers;
        public bool Detached;
    }

    public GlobalHotkeyService(SettingsService settingsService, IMacOsPermissionService? macOsPermissions = null)
        : this(settingsService, macOsPermissions, isNativeWaylandOverride: null, createWaylandDataControl: null, createPortalClient: null)
    {
    }

    internal GlobalHotkeyService(
        SettingsService settingsService,
        Func<bool>? isNativeWaylandOverride,
        Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl = null,
        Func<XdgPortalGlobalShortcutsClient>? createPortalClient = null)
        : this(settingsService, macOsPermissions: null, isNativeWaylandOverride, createWaylandDataControl, createPortalClient)
    {
    }

    internal GlobalHotkeyService(
        SettingsService settingsService,
        IMacOsPermissionService? macOsPermissions,
        Func<bool>? isNativeWaylandOverride,
        Func<DoubleCopyDetector, Func<bool>, WaylandDataControlClient>? createWaylandDataControl,
        Func<XdgPortalGlobalShortcutsClient>? createPortalClient)
    {
        this.settingsService = settingsService;
        this.macOsPermissions = macOsPermissions;
        this.isNativeWaylandOverride = isNativeWaylandOverride;
        this.createWaylandDataControl = createWaylandDataControl;
        this.createPortalClient = createPortalClient;
        this.settingsService.Saved += OnSettingsSaved;
    }

    bool IsNativeWayland => isNativeWaylandOverride?.Invoke() ?? LinuxSession.IsNativeWayland;

    public string? RegistrationError { get; private set; }

    public event Action<QuickTranslateTrigger>? QuickTranslateRequested;
    public event Action<string?>? RegistrationStatusChanged;

    public void Attach(Window window)
    {
        if (disposed) return;
        Detach();

        var isNativeWayland = IsNativeWayland;
        if (OperatingSystem.IsWindows() && !isNativeWayland)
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
            UnregisterCurrentHotkey();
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

        if (OperatingSystem.IsMacOS())
        {
            ApplyMacOsSettings();
            return;
        }

        if (!OperatingSystem.IsWindows() || hostHandle == IntPtr.Zero) return;

        UnregisterCurrentHotkey();
        RegistrationError = null;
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

        if (!settings.GlobalHotkeyEnabled || hotkeySuspended)
        {
            RegistrationStatusChanged?.Invoke(null);
            return;
        }

        if (!GlobalHotkeyParser.TryParse(settings.GlobalHotkey, out var binding, out var parseError) || binding is null)
        {
            RegistrationError = parseError;
            RegistrationStatusChanged?.Invoke(RegistrationError);
            return;
        }

        var mods = (uint)binding.Modifiers | Win32Input.MOD_NOREPEAT;
        if (!Win32Input.RegisterHotKey(hostHandle, HotkeyId, mods, binding.VirtualKey))
            RegistrationError = Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical);
        else
            hotkeyRegistered = true;

        RegistrationStatusChanged?.Invoke(RegistrationError);
    }

    /// <summary>Temporarily unregisters the active OS hotkey while the user records a replacement in Settings.</summary>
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
            return;
        }

        if (!OperatingSystem.IsWindows()) return;
        hotkeySuspended = true;
        UnregisterCurrentHotkey();
    }

    /// <summary>Restores the configured OS hotkey after hotkey recording finishes or cancels.</summary>
    public void ResumeHotkey()
    {
        if (!hotkeySuspended) return;
        hotkeySuspended = false;
        if (disposed) return;

        if (IsNativeWayland || OperatingSystem.IsMacOS())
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
            await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: IsNativeWayland))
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

        if (targetWindow != IntPtr.Zero)
        {
            if (!OperatingSystem.IsWindows() || isNativeWayland)
                return false;
            if (!IsOwnProcessWindow(targetWindow))
            {
                if (!Win32Input.IsWindow(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                    return false;
                // In background PasteResult mode, never steal focus or overwrite the clipboard if the user
                // already switched away from the originating window while waiting on the model.
                if (requireForeground && !Win32Input.IsTargetForeground(targetWindow))
                    return false;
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
            wroteClipboard = await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, attachWaylandSecretHint: isNativeWayland, ct: ct);

        if (!wroteClipboard && isNativeWayland && dataControl is { HasDataControl: true })
        {
            wroteViaDataControl = await dataControl.TrySetSelectionTextAsync(text, isSensitive, ct);
            wroteClipboard = wroteViaDataControl;
        }

        if (!wroteClipboard)
            return false;

        var seqAfterSet = OperatingSystem.IsWindows() && !isNativeWayland ? Win32Input.GetClipboardSequenceNumber() : 0u;
        SuppressClipboardMonitoring();

        if (targetWindow == IntPtr.Zero || (OperatingSystem.IsWindows() && !isNativeWayland && IsOwnProcessWindow(targetWindow)))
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

        var sent = false;
        try
        {
            if (disposed || ct.IsCancellationRequested || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                return false;

            if (requireForeground)
            {
                if (!Win32Input.IsTargetForeground(targetWindow))
                    return false;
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
                    return false;
            }

            if (disposed || ct.IsCancellationRequested)
                return false;

            sent = Win32Input.SendPasteShortcut();
            return sent;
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
        if (hostWindow is null) return;
        Dispatcher.UIThread.Post(ApplySettings);
    }

    void UnregisterCurrentHotkey()
    {
        if (OperatingSystem.IsWindows() && hotkeyRegistered && hostHandle != IntPtr.Zero)
        {
            Win32Input.UnregisterHotKey(hostHandle, HotkeyId);
            hotkeyRegistered = false;
        }
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;

        if (msg == Win32Input.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            try
            {
                HandleGlobalHotkey();
            }
            catch (Exception ex)
            {
                Program.LogCrash(ex);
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
            Program.LogCrash(ex);
        }
    }

    void HandleGlobalHotkey()
    {
        if (disposed || !OperatingSystem.IsWindows()) return;

        var foreground = Win32Input.GetForegroundWindow();
        var ownWindow = IsOwnProcessWindow(foreground);
        var pid = ownWindow ? 0u : Win32Input.GetWindowProcessId(foreground);
        var cursor = Win32Input.GetCursorPosition();
        var gen = ++hotkeyCaptureGen;

        _ = RunGuardedAsync(() => HandleGlobalHotkeyAsync(gen, foreground, ownWindow, pid, cursor));
    }

    async Task HandleGlobalHotkeyAsync(int gen, IntPtr foreground, bool ownWindow, uint pid, PixelPoint cursor)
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
            QuickTranslateRequested?.Invoke(BuildGlobalHotkeyTrigger(foreground, ownWindow, cursor, pid, captured));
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
            return "";

        var changed = await WaitForClipboardChangeAsync(seqBefore, maxAttempts: 10,
            () => disposed || hotkeyCaptureGen != gen || hostWindow is null);
        if (!changed)
        {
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
        if (vKey != Win32Input.VK_C) return;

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

        if (IsOwnProcessWindow(foreground) || !Win32Input.IsCleanCtrlDown()) return;

        cKeyDown = true;
        cKeyDownAt = nowTick;
        cKeyDownForeground = foreground;

        var seq = Win32Input.GetClipboardSequenceNumber();
        var now = DateTimeOffset.UtcNow;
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

    async Task HandleDoubleCtrlCAsync(uint seqBeforeFirst, uint waitSeq, byte[]? firstPressHash, IntPtr foreground, uint targetPid, PixelPoint cursor)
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
                        doubleCopy.SeedCopy(text, DateTimeOffset.UtcNow);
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

    async Task HandleClipboardUpdateAsync()
    {
        if (disposed || !OperatingSystem.IsWindows() || !settingsService.Settings.DoubleCopyEnabled) return;

        var foreground = Win32Input.GetForegroundWindow();
        if (IsOwnProcessWindow(foreground)) return;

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
            var triggered = doubleCopy.OnClipboardText(text, now);
            if (!string.IsNullOrWhiteSpace(text))
            {
                lastObservedClipboardSeq = observedSeq;
                hasObservedClipboardSeq = true;
            }
            if (!triggered) return;

            ctrlCTracker.SuppressFor(TimeSpan.FromMilliseconds(500), DateTimeOffset.UtcNow);
            var pid = Win32Input.GetWindowProcessId(foreground);
            QuickTranslateRequested?.Invoke(new QuickTranslateTrigger(
                text!.Trim(),
                foreground,
                Win32Input.GetCursorPosition(),
                FromDoubleCopy: true,
                TargetPid: pid));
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
        var useWaylandSecretHint = attachWaylandSecretHint ?? LinuxSession.IsNativeWayland;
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

        var backend = new MacOsGlobalHotkeyBackend();
        backend.HotkeyPressed += OnMacOsHotkeyPressed;
        macOsHotkeyBackend = backend;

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
        RegistrationError = null;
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

        if (!settings.GlobalHotkeyEnabled || hotkeySuspended)
        {
            RegistrationStatusChanged?.Invoke(null);
            return;
        }

        if (!GlobalHotkeyParser.TryParse(settings.GlobalHotkey, out var binding, out var parseError) || binding is null)
        {
            RegistrationError = parseError;
            RegistrationStatusChanged?.Invoke(RegistrationError);
            return;
        }

        if (macOsHotkeyBackend is null || !macOsHotkeyBackend.Register(binding))
            RegistrationError = Loc.T("Services_Hotkey_RegisterFailed", GlobalHotkeyParser.FormatDisplay(binding.Canonical, isMacOs: true));

        RegistrationStatusChanged?.Invoke(RegistrationError);
    }

    void OnMacOsHotkeyPressed()
    {
        if (disposed || !OperatingSystem.IsMacOS())
            return;

        var pid = MacOsInput.GetFrontmostProcessId();
        var ownWindow = pid <= 0 || MacOsInput.IsOwnProcess(pid) || MacOsInput.IsOwnApplicationActive();
        var targetWindow = ownWindow ? IntPtr.Zero : new IntPtr(pid);
        var targetPid = ownWindow ? 0u : (uint)pid;
        var cursor = MacOsInput.GetCursorPosition(hostWindow);
        var gen = ++hotkeyCaptureGen;

        _ = RunGuardedAsync(() => HandleMacOsGlobalHotkeyAsync(gen, targetWindow, ownWindow, targetPid, cursor));
    }

    async Task HandleMacOsGlobalHotkeyAsync(int gen, IntPtr targetWindow, bool ownWindow, uint targetPid, PixelPoint cursor)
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

            QuickTranslateRequested?.Invoke(BuildGlobalHotkeyTrigger(targetWindow, ownWindow, cursor, targetPid, captured));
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

        var changeBefore = MacOsInput.GetPasteboardChangeCount();
        var wasEmpty = MacOsInput.IsPasteboardEmpty();
        var previousText = wasEmpty ? null : MacOsInput.TryGetPasteboardString();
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
                    RestoreMacOsClipboard(previousText, wasEmpty, copied: "", changeCurrent);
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
                RestoreMacOsClipboard(previousText, wasEmpty, copied, changeAfterCopy);
                SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
            }
            return "";
        }

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        RestoreMacOsClipboard(previousText, wasEmpty, copied, changeAfterCopy);
        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
        return copied;
    }

    void RestoreMacOsClipboard(string? previousText, bool wasEmpty, string copied, nint changeCountAfterCopy)
    {
        if (!OperatingSystem.IsMacOS())
            return;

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
        QuickTranslateRequested?.Invoke(new QuickTranslateTrigger(
            text.Trim(),
            new IntPtr(pid),
            cursor,
            FromDoubleCopy: true,
            TargetPid: (uint)pid));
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
                return false;

            var rawPid = expectedPid != 0
                ? expectedPid
                : (targetWindow.ToInt64() > 0 && targetWindow.ToInt64() <= uint.MaxValue ? (uint)targetWindow.ToInt64() : 0u);
            if (rawPid == 0 || MacOsInput.IsOwnProcess(unchecked((int)rawPid)) || !MacOsInput.IsProcessAlive(rawPid))
                return false;

            pid = rawPid;
            if (requireForeground && !MacOsInput.IsTargetProcessFrontmost(pid))
                return false;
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
            return false;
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
                    return false;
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
                    return false;
            }

            if (disposed || ct.IsCancellationRequested)
                return false;

            sent = MacOsInput.SendPasteShortcut();
            return sent;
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
        UpdateOwnWindowActiveState();
        isActiveSubscription = WindowBase.IsActiveProperty.Changed.Subscribe(
            new ActionObserver<AvaloniaPropertyChangedEventArgs<bool>>(_ => UpdateOwnWindowActiveState()));

        var dataControl = createWaylandDataControl?.Invoke(doubleCopy, IsOwnWindowActive)
            ?? new WaylandDataControlClient(doubleCopy, IsOwnWindowActive);
        dataControl.DoubleCopyTriggered += OnWaylandDoubleCopyTriggered;
        dataControl.MonitorDoubleCopy = settingsService.Settings.DoubleCopyEnabled;
        waylandDataControl = dataControl;
        waylandConnectTask = RunTrackedWaylandTask(ct => ConnectWaylandDataControlAsync(dataControl, ct));

        var portal = createPortalClient?.Invoke() ?? new XdgPortalGlobalShortcutsClient();
        portal.Activated += OnPortalShortcutActivated;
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
            portal.RegistrationStatusChanged -= OnPortalRegistrationStatusChanged;
            try { portal.Dispose(); } catch (Exception) { }
        }

        appliedWaylandHotkey = null;
        portalProbedOnce = false;
        wasNeedsOnboarding = false;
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
            Program.LogCrash(ex);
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
                _ = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                DispatchRegistrationError(null);
                return;
            }

            var onboardingCompletedNow = wasNeedsOnboarding;
            wasNeedsOnboarding = false;

            if (!settings.GlobalHotkeyEnabled || hotkeySuspended)
            {
                if (!portalProbedOnce)
                {
                    portalProbedOnce = true;
                    _ = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                }
                await portal.CloseSessionAsync(ct).ConfigureAwait(false);
                DispatchRegistrationError(null);
                return;
            }

            if (!GlobalHotkeyParser.TryParse(settings.GlobalHotkey, out var binding, out var parseError) || binding is null)
            {
                portalProbedOnce = true;
                var supported = await portal.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
                await portal.CloseSessionAsync(ct).ConfigureAwait(false);
                appliedWaylandHotkey = null;
                DispatchRegistrationError(supported ? parseError : null);
                return;
            }

            var hotkeyChanged = appliedWaylandHotkey is not null &&
                !string.Equals(appliedWaylandHotkey, binding.Canonical, StringComparison.Ordinal);

            if (portal.IsBound && !hotkeyChanged && !onboardingCompletedNow)
                return;

            portalProbedOnce = true;
            var bound = await portal.EnsureRegisteredAsync(
                binding,
                forceRebind: hotkeyChanged,
                description: Loc.T("Tray_QuickTranslate"),
                ct: ct).ConfigureAwait(false);

            if (disposed || ct.IsCancellationRequested || !ReferenceEquals(portalShortcuts, portal))
                return;

            if (bound)
                appliedWaylandHotkey = binding.Canonical;

            DispatchRegistrationError(portal.IsSupported ? portal.RegistrationError : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested || disposed || !ReferenceEquals(portalShortcuts, portal))
        {
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
        finally
        {
            waylandPortalGate.Release();
        }
    }

    void OnPortalRegistrationStatusChanged(string? error)
    {
        if (disposed) return;
        var portal = portalShortcuts;
        var effectiveError = portal is { IsSupported: true } ? error : null;
        DispatchRegistrationError(effectiveError);
    }

    void DispatchRegistrationError(string? error)
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyRegistrationError(error);
            return;
        }
        Dispatcher.UIThread.Post(() => ApplyRegistrationError(error));
    }

    void ApplyRegistrationError(string? error)
    {
        if (disposed) return;
        if (string.Equals(RegistrationError, error, StringComparison.Ordinal))
            return;
        RegistrationError = error;
        RegistrationStatusChanged?.Invoke(error);
    }

    void OnWaylandDoubleCopyTriggered(string text)
    {
        if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled || string.IsNullOrWhiteSpace(text))
            return;
        if (IsOwnWindowActive())
            return;

        var trigger = new QuickTranslateTrigger(text.Trim(), IntPtr.Zero, default, FromDoubleCopy: true);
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

    void OnPortalShortcutActivated(string? activationToken)
    {
        if (disposed || hostWindow is null || !settingsService.Settings.GlobalHotkeyEnabled || hotkeySuspended)
            return;

        var gen = Interlocked.Increment(ref waylandCaptureGen);
        _ = RunTrackedWaylandTask(ct => HandleWaylandQuickTranslateTriggerAsync(gen, activationToken, requireGlobalHotkeyEnabled: true, ct));
    }

    void OnSingleInstanceQuickTranslateRequested(string? activationToken)
    {
        if (disposed || hostWindow is null)
            return;

        if (IsNativeWayland)
        {
            var gen = Interlocked.Increment(ref waylandCaptureGen);
            _ = RunTrackedWaylandTask(ct => HandleWaylandQuickTranslateTriggerAsync(gen, activationToken, requireGlobalHotkeyEnabled: false, ct));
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

    async Task HandleWaylandQuickTranslateTriggerAsync(int gen, string? activationToken, bool requireGlobalHotkeyEnabled, CancellationToken ct)
    {
        if (disposed || ct.IsCancellationRequested || hostWindow is null)
            return;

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

        var captured = "";
        var dataControl = waylandDataControl;
        if (dataControl is { HasDataControl: true })
        {
            var primary = await dataControl.TryReadPrimarySelectionTextAsync(ct).ConfigureAwait(false);
            captured = primary?.Trim() ?? "";
        }

        if (disposed || ct.IsCancellationRequested || hostWindow is null || Volatile.Read(ref waylandCaptureGen) != gen)
            return;

        var trigger = new QuickTranslateTrigger(
            captured,
            IntPtr.Zero,
            default,
            FromDoubleCopy: false,
            TargetPid: 0,
            ActivationToken: activationToken);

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
