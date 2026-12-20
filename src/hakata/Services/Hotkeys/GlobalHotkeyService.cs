using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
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
    uint TargetPid = 0);

/// <summary>
/// Registers the configured global hotkey and double-copy listener on Windows and captures
/// selected text from the foreground window. No-ops gracefully on non-Windows platforms.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    const int HotkeyId = 0x484B; // "HK"

    readonly SettingsService settingsService;
    readonly DoubleCopyDetector doubleCopy = new();
    readonly DoubleCtrlCTracker ctrlCTracker = new();
    readonly SemaphoreSlim clipboardUpdateGate = new(1, 1);
    Window? hostWindow;
    IntPtr hostHandle;
    bool hotkeyRegistered;
    bool hotkeySuspended;
    bool clipboardListenerAttached;
    bool rawInputRegistered;
    bool hookAttached;
    bool cKeyDown;
    long cKeyDownAt;
    IntPtr cKeyDownForeground;
    uint lastObservedClipboardSeq;
    bool hasObservedClipboardSeq;
    int hotkeyCaptureGen;
    Task? activeCaptureTask;
    bool disposed;

    public GlobalHotkeyService(SettingsService settingsService)
    {
        this.settingsService = settingsService;
        this.settingsService.Saved += OnSettingsSaved;
    }

    public string? RegistrationError { get; private set; }

    public event Action<QuickTranslateTrigger>? QuickTranslateRequested;
    public event Action<string?>? RegistrationStatusChanged;

    public void Attach(Window window)
    {
        if (disposed || !OperatingSystem.IsWindows()) return;
        Detach();

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        hostWindow = window;
        hostHandle = handle;
        Win32Properties.AddWndProcHookCallback(window, WndProc);
        hookAttached = true;

        ApplySettings();
    }

    public void Detach()
    {
        if (!OperatingSystem.IsWindows()) return;

        hotkeyCaptureGen++;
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
        hostWindow = null;
        hostHandle = IntPtr.Zero;
    }

    public void ApplySettings()
    {
        if (disposed || !OperatingSystem.IsWindows() || hostHandle == IntPtr.Zero) return;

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
        if (disposed || !OperatingSystem.IsWindows()) return;
        hotkeySuspended = true;
        UnregisterCurrentHotkey();
    }

    /// <summary>Restores the configured OS hotkey after hotkey recording finishes or cancels.</summary>
    public void ResumeHotkey()
    {
        if (!hotkeySuspended) return;
        hotkeySuspended = false;
        if (!disposed && OperatingSystem.IsWindows() && hostHandle != IntPtr.Zero)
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
        if (clipboard is null) return false;

        var isSensitive = sensitive || ContainsDetectedSecret(text);
        SuppressClipboardMonitoring();
        if (!await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle))
            return false;
        SuppressClipboardMonitoring();
        return true;
    }

    public async Task<bool> PasteToWindowAsync(IntPtr targetWindow, string text, IClipboard? fallbackClipboard = null,
        uint expectedPid = 0, bool sensitive = false, bool requireForeground = false, CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested || string.IsNullOrEmpty(text)) return false;

        var clipboard = hostWindow?.Clipboard ?? fallbackClipboard;
        if (clipboard is null) return false;

        if (OperatingSystem.IsWindows() && targetWindow != IntPtr.Zero && !IsOwnProcessWindow(targetWindow))
        {
            if (!Win32Input.IsWindow(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                return false;
            // In background PasteResult mode, never steal focus or overwrite the clipboard if the user
            // already switched away from the originating window while waiting on the model.
            if (requireForeground && !Win32Input.IsTargetForeground(targetWindow))
                return false;
        }

        if (disposed || ct.IsCancellationRequested) return false;
        var isSensitive = sensitive || ContainsDetectedSecret(text);
        SuppressClipboardMonitoring();
        if (!await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle, ct: ct))
            return false;
        var seqAfterSet = OperatingSystem.IsWindows() ? Win32Input.GetClipboardSequenceNumber() : 0u;
        SuppressClipboardMonitoring();

        if (!OperatingSystem.IsWindows() || targetWindow == IntPtr.Zero || IsOwnProcessWindow(targetWindow))
        {
            if (disposed || ct.IsCancellationRequested)
            {
                if (OperatingSystem.IsWindows() && isSensitive)
                    Win32Input.TryClearClipboardIfSequenceUnchanged(hostHandle, seqAfterSet);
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

    internal static async Task<bool> TrySetClipboardTextAsync(IClipboard clipboard, string text,
        bool sensitive = false, IntPtr ownerHwnd = default, Func<IntPtr, string, bool>? setSensitive = null,
        CancellationToken ct = default)
    {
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
                else if (sensitive && OperatingSystem.IsWindows())
                {
                    // Never fall back to unprotected SetTextAsync for sensitive text on Windows;
                    // retry Win32 sensitive clipboard write on transient OpenClipboard contention.
                    if (Win32Input.TrySetSensitiveClipboardText(ownerHwnd, text))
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

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        settingsService.Saved -= OnSettingsSaved;
        Detach();
    }
}
