using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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
    Window? hostWindow;
    IntPtr hostHandle;
    bool hotkeyRegistered;
    bool clipboardListenerAttached;
    bool rawInputRegistered;
    bool hookAttached;
    bool cKeyDown;
    long cKeyDownAt;
    int hotkeyCaptureGen;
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

        hostWindow = window;
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        hostHandle = handle;
        Win32Properties.AddWndProcHookCallback(window, WndProc);
        hookAttached = true;

        ApplySettings();
    }

    public void Detach()
    {
        if (!OperatingSystem.IsWindows()) return;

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

        if (!settings.GlobalHotkeyEnabled)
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
            RegistrationError = $"Could not register global hotkey {binding.Canonical} (it may already be in use).";
        else
            hotkeyRegistered = true;

        RegistrationStatusChanged?.Invoke(RegistrationError);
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
        uint expectedPid = 0, bool sensitive = false)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var clipboard = hostWindow?.Clipboard ?? fallbackClipboard;
        if (clipboard is null) return false;

        if (OperatingSystem.IsWindows() && targetWindow != IntPtr.Zero && !IsOwnProcessWindow(targetWindow))
        {
            if (!Win32Input.IsWindow(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                return false;
        }

        var isSensitive = sensitive || ContainsDetectedSecret(text);
        SuppressClipboardMonitoring();
        if (!await TrySetClipboardTextAsync(clipboard, text, isSensitive, hostHandle))
            return false;
        var seqAfterSet = OperatingSystem.IsWindows() ? Win32Input.GetClipboardSequenceNumber() : 0u;
        SuppressClipboardMonitoring();

        if (!OperatingSystem.IsWindows() || targetWindow == IntPtr.Zero || IsOwnProcessWindow(targetWindow))
            return true;

        if (!Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
            return false;

        await Task.Delay(40);
        if (disposed || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
            return false;

        _ = Win32Input.SetForegroundWindow(targetWindow);
        for (var i = 0; i < 3 && !Win32Input.IsTargetForeground(targetWindow); i++)
        {
            await Task.Delay(30);
            if (disposed || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
                return false;
            if (i == 0) _ = Win32Input.SetForegroundWindow(targetWindow);
        }

        if (!Win32Input.IsTargetForeground(targetWindow) || !Win32Input.IsTargetWindowMatchingPid(targetWindow, expectedPid))
            return false;

        var sent = Win32Input.SendPasteShortcut();
        if (sent && isSensitive)
        {
            await Task.Delay(150);
            Win32Input.TryClearClipboardIfSequenceUnchanged(hostHandle, seqAfterSet);
        }
        return sent;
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

        var captured = "";
        var clipboard = hostWindow?.Clipboard;
        if (clipboard is not null && foreground != IntPtr.Zero && Win32Input.IsWindow(foreground))
            captured = await CaptureSelectedTextAsync(clipboard, gen);

        if (disposed || hotkeyCaptureGen != gen) return;
        QuickTranslateRequested?.Invoke(BuildGlobalHotkeyTrigger(foreground, ownWindow, cursor, pid, captured));
    }

    [SupportedOSPlatform("windows")]
    async Task<string> CaptureSelectedTextAsync(IClipboard clipboard, int gen)
    {
        var wasEmpty = Win32Copy.CountClipboardFormats() == 0;
        var previousText = wasEmpty ? null : await TryReadClipboardTextOnceAsync(clipboard);
        if (disposed || hotkeyCaptureGen != gen || hostWindow is null) return "";

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        var seqBefore = Win32Input.GetClipboardSequenceNumber();
        if (!Win32Copy.SendCopyShortcut())
            return "";

        for (var i = 0; i < 10; i++)
        {
            if (Win32Input.GetClipboardSequenceNumber() != seqBefore)
                break;
            await Task.Delay(20);
            if (disposed || hotkeyCaptureGen != gen || hostWindow is null) return "";
        }

        if (Win32Input.GetClipboardSequenceNumber() == seqBefore)
            return "";

        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        var copied = (await TryReadClipboardTextAsync(clipboard))?.Trim() ?? "";
        if (disposed || hotkeyCaptureGen != gen || hostWindow is null) return "";

        var seqAfterCopy = Win32Input.GetClipboardSequenceNumber();
        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(900));
        if (!string.IsNullOrEmpty(previousText))
        {
            await TrySetClipboardTextAsync(clipboard, previousText, sensitive: true, hostHandle);
        }
        else if (wasEmpty || Win32Input.IsClipboardMonitoringExcluded() || ContainsDetectedSecret(copied))
        {
            Win32Input.TryClearClipboardIfSequenceUnchanged(hostHandle, seqAfterCopy);
        }
        SuppressClipboardMonitoring(TimeSpan.FromMilliseconds(600));
        return copied;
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

    [SupportedOSPlatform("windows")]
    static class Win32Copy
    {
        const uint INPUT_KEYBOARD = 1;
        const uint KEYEVENTF_KEYUP = 0x0002;
        const ushort VK_SHIFT = 0x10;
        const ushort VK_CONTROL = 0x11;
        const ushort VK_MENU = 0x12;
        const ushort VK_LSHIFT = 0xA0;
        const ushort VK_RSHIFT = 0xA1;
        const ushort VK_LCONTROL = 0xA2;
        const ushort VK_RCONTROL = 0xA3;
        const ushort VK_LMENU = 0xA4;
        const ushort VK_RMENU = 0xA5;
        const ushort VK_LWIN = 0x5B;
        const ushort VK_RWIN = 0x5C;

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT
        {
            public uint Type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll")]
        internal static extern int CountClipboardFormats();

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        internal static bool SendCopyShortcut()
        {
            var inputs = new List<INPUT>(16);
            ReleaseIfDown(inputs, VK_MENU, VK_LMENU, VK_RMENU, VK_SHIFT, VK_LSHIFT, VK_RSHIFT, VK_LWIN, VK_RWIN, VK_CONTROL, VK_LCONTROL, VK_RCONTROL);
            inputs.Add(Key(VK_CONTROL, keyUp: false));
            inputs.Add(Key(Win32Input.VK_C, keyUp: false));
            inputs.Add(Key(Win32Input.VK_C, keyUp: true));
            inputs.Add(Key(VK_CONTROL, keyUp: true));

            var arr = inputs.ToArray();
            return SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) == (uint)arr.Length;
        }

        static void ReleaseIfDown(List<INPUT> inputs, params ushort[] keys)
        {
            foreach (var vk in keys)
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                    inputs.Add(Key(vk, keyUp: true));
            }
        }

        static INPUT Key(ushort vk, bool keyUp) => new()
        {
            Type = INPUT_KEYBOARD,
            U = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                },
            },
        };
    }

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

        // Recover if a prior key-up was missed across UAC, lock screen, or an elevated window.
        if (cKeyDown && !Win32Input.IsKeyCurrentlyDown(Win32Input.VK_C) &&
            Environment.TickCount64 - cKeyDownAt > 500)
        {
            cKeyDown = false;
        }

        if (cKeyDown) return; // ignore key auto-repeat while holding Ctrl+C

        var foreground = Win32Input.GetForegroundWindow();
        if (IsOwnProcessWindow(foreground) || !Win32Input.IsCleanCtrlDown()) return;

        cKeyDown = true;
        cKeyDownAt = Environment.TickCount64;

        var seq = Win32Input.GetClipboardSequenceNumber();
        if (!ctrlCTracker.OnPress(seq, DateTimeOffset.UtcNow, out var seqBeforeFirst)) return;

        doubleCopy.SuppressFor(TimeSpan.FromMilliseconds(600), DateTimeOffset.UtcNow);
        var cursor = Win32Input.GetCursorPosition();
        var pid = Win32Input.GetWindowProcessId(foreground);
        _ = RunGuardedAsync(() => HandleDoubleCtrlCAsync(seqBeforeFirst, foreground, pid, cursor));
    }

    async Task HandleDoubleCtrlCAsync(uint seqBeforeFirst, IntPtr foreground, uint targetPid, PixelPoint cursor)
    {
        if (disposed || !OperatingSystem.IsWindows() || !settingsService.Settings.DoubleCopyEnabled) return;
        var clipboard = hostWindow?.Clipboard;
        if (clipboard is null) return;

        for (var i = 0; i < 6; i++)
        {
            if (Win32Input.GetClipboardSequenceNumber() != seqBeforeFirst)
                break;
            await Task.Delay(20);
            if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
        }

        if (Win32Input.GetClipboardSequenceNumber() == seqBeforeFirst)
            return;

        if (Win32Input.IsClipboardMonitoringExcluded())
            return;

        var text = await TryReadClipboardTextAsync(clipboard);
        if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
        if (string.IsNullOrWhiteSpace(text)) return;

        QuickTranslateRequested?.Invoke(new QuickTranslateTrigger(
            text.Trim(),
            foreground,
            cursor,
            FromDoubleCopy: true,
            TargetPid: targetPid));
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
        var text = await TryReadClipboardTextAsync(clipboard);
        if (disposed || hostWindow is null || !settingsService.Settings.DoubleCopyEnabled) return;
        if (!doubleCopy.OnClipboardText(text, now)) return;

        ctrlCTracker.SuppressFor(TimeSpan.FromMilliseconds(500), DateTimeOffset.UtcNow);
        var pid = Win32Input.GetWindowProcessId(foreground);
        QuickTranslateRequested?.Invoke(new QuickTranslateTrigger(
            text!.Trim(),
            foreground,
            Win32Input.GetCursorPosition(),
            FromDoubleCopy: true,
            TargetPid: pid));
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
        bool sensitive = false, IntPtr ownerHwnd = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (sensitive && OperatingSystem.IsWindows() &&
                    Win32Input.TrySetSensitiveClipboardText(ownerHwnd, text))
                    return true;
                await clipboard.SetTextAsync(text);
                return true;
            }
            catch
            {
                // Another app or clipboard history may briefly hold OpenClipboard; retry shortly.
            }
            if (attempt < 2) await Task.Delay(20);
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
