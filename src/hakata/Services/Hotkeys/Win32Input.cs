using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace Hakata.Services;

[SupportedOSPlatform("windows")]
internal static class Win32Input
{
    internal const uint WM_INPUT = 0x00FF;
    internal const uint WM_HOTKEY = 0x0312;
    internal const uint WM_CLIPBOARDUPDATE = 0x031D;
    internal const uint MOD_NOREPEAT = 0x4000;
    internal const ushort VK_C = 0x43;
    internal const ushort VK_INSERT = 0x2D;
    internal const ushort RI_KEY_BREAK = 0x0001;

    const uint INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const ushort VK_MENU_SUPPRESS = 0xE8; // unassigned VK used to suppress bare-Alt menu activation
    const uint CF_DIB = 8;
    const uint CF_HDROP = 15;
    const uint CF_DIBV5 = 17;
    const long MaxSnapshotTotalBytes = 16L * 1024 * 1024;
    static readonly uint FmtPng = RegisterClipboardFormat("PNG");
    const uint RIM_TYPEKEYBOARD = 1;
    const uint RID_INPUT = 0x10000003;
    const uint RIDEV_REMOVE = 0x00000001;
    const uint RIDEV_INPUTSINK = 0x00000100;

    internal const ushort VK_SHIFT = 0x10;
    const ushort VK_CONTROL = 0x11;
    const ushort VK_MENU = 0x12; // Alt
    const ushort VK_LSHIFT = 0xA0;
    const ushort VK_RSHIFT = 0xA1;
    const ushort VK_LCONTROL = 0xA2;
    const ushort VK_RCONTROL = 0xA3;
    const ushort VK_LMENU = 0xA4;
    const ushort VK_RMENU = 0xA5;
    const ushort VK_LWIN = 0x5B;
    const ushort VK_RWIN = 0x5C;
    const ushort VK_V = 0x56;

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWMOUSE
    {
        public ushort usFlags;
        public uint ulButtons;
        public uint ulRawButtons;
        public int lLastX;
        public int lLastY;
        public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct RAWINPUTDATA
    {
        [FieldOffset(0)] public RAWMOUSE Mouse;
        [FieldOffset(0)] public RAWKEYBOARD Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUT
    {
        public RAWINPUTHEADER Header;
        public RAWINPUTDATA Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, out RAWINPUT pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalFree(IntPtr hMem);

    const uint CF_UNICODETEXT = 13;
    const uint GMEM_MOVEABLE = 0x0002;

    static readonly uint FmtExcludeMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    static readonly uint FmtCanIncludeHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    static readonly uint FmtCanUploadCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
    static readonly uint FmtViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");

    internal static uint GetWindowProcessId(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return 0;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    internal static bool IsTargetWindowMatchingPid(IntPtr hwnd, uint expectedPid)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (expectedPid == 0) return true;
        return GetWindowProcessId(hwnd) == expectedPid;
    }

    internal static bool IsClipboardMonitoringExcluded()
    {
        if (FmtExcludeMonitor != 0 && IsClipboardFormatAvailable(FmtExcludeMonitor))
            return true;
        if (FmtViewerIgnore != 0 && IsClipboardFormatAvailable(FmtViewerIgnore))
            return true;
        if (FmtCanIncludeHistory != 0 && IsClipboardFormatAvailable(FmtCanIncludeHistory))
        {
            if (!OpenClipboard(IntPtr.Zero))
                return true; // fail-closed while held
            try
            {
                var hData = GetClipboardData(FmtCanIncludeHistory);
                if (hData != IntPtr.Zero)
                {
                    var ptr = GlobalLock(hData);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            if (Marshal.ReadInt32(ptr) == 0)
                                return true;
                        }
                        finally { _ = GlobalUnlock(hData); }
                    }
                }
            }
            finally { _ = CloseClipboard(); }
        }
        return false;
    }

    internal static bool TrySetSensitiveClipboardText(IntPtr ownerHwnd, string text)
    {
        if (!OpenClipboard(ownerHwnd)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            var charCount = text.Length;
            var bytes = checked((charCount + 1) * 2);
            var hText = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hText == IntPtr.Zero) return false;
            var ptr = GlobalLock(hText);
            if (ptr == IntPtr.Zero)
            {
                _ = GlobalFree(hText);
                return false;
            }
            try
            {
                var charBuf = text.ToCharArray();
                Marshal.Copy(charBuf, 0, ptr, charBuf.Length);
                Marshal.WriteInt16(ptr, charBuf.Length * 2, 0);
            }
            finally { _ = GlobalUnlock(hText); }

            if (SetClipboardData(CF_UNICODETEXT, hText) == IntPtr.Zero)
            {
                _ = GlobalFree(hText);
                return false;
            }

            SetDwordClipboardFormat(FmtExcludeMonitor, 1);
            SetDwordClipboardFormat(FmtCanIncludeHistory, 0);
            SetDwordClipboardFormat(FmtCanUploadCloud, 0);
            SetDwordClipboardFormat(FmtViewerIgnore, 1);
            return true;
        }
        finally { _ = CloseClipboard(); }
    }

    static void SetDwordClipboardFormat(uint format, int value)
    {
        if (format == 0) return;
        var hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
        if (hMem == IntPtr.Zero) return;
        var ptr = GlobalLock(hMem);
        if (ptr == IntPtr.Zero)
        {
            _ = GlobalFree(hMem);
            return;
        }
        try { Marshal.WriteInt32(ptr, value); }
        finally { _ = GlobalUnlock(hMem); }
        if (SetClipboardData(format, hMem) == IntPtr.Zero)
            _ = GlobalFree(hMem);
    }

    internal sealed record ClipboardSnapshot(List<(uint Format, byte[] Data)> Entries);

    [DllImport("user32.dll")]
    static extern uint EnumClipboardFormats(uint format);

    [DllImport("kernel32.dll")]
    static extern UIntPtr GlobalSize(IntPtr hMem);

    internal static ClipboardSnapshot? TrySnapshotNonTextClipboard(IntPtr ownerHwnd)
    {
        if (!OpenClipboard(ownerHwnd)) return null;
        try
        {
            var entries = new List<(uint Format, byte[] Data)>();
            long totalBytes = 0;
            uint fmt = 0;
            while ((fmt = EnumClipboardFormats(fmt)) != 0)
            {
                if (fmt != CF_HDROP && fmt != CF_DIB && fmt != CF_DIBV5 && (FmtPng == 0 || fmt != FmtPng))
                    continue;
                var hData = GetClipboardData(fmt);
                if (hData == IntPtr.Zero) continue;
                var size = (long)GlobalSize(hData);
                if (size <= 0 || size + totalBytes > MaxSnapshotTotalBytes) continue;
                var ptr = GlobalLock(hData);
                if (ptr == IntPtr.Zero) continue;
                try
                {
                    var buf = new byte[(int)size];
                    Marshal.Copy(ptr, buf, 0, buf.Length);
                    entries.Add((fmt, buf));
                    totalBytes += buf.Length;
                }
                finally { _ = GlobalUnlock(hData); }
            }
            return entries.Count > 0 ? new ClipboardSnapshot(entries) : null;
        }
        finally { _ = CloseClipboard(); }
    }

    internal static void TryRestoreClipboardSnapshot(IntPtr ownerHwnd, ClipboardSnapshot snapshot, uint expectedSeq)
    {
        if (snapshot.Entries.Count == 0 || GetClipboardSequenceNumber() != expectedSeq) return;
        if (!OpenClipboard(ownerHwnd)) return;
        try
        {
            if (GetClipboardSequenceNumber() != expectedSeq) return;
            if (!EmptyClipboard()) return;
            foreach (var (fmt, data) in snapshot.Entries)
            {
                var hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
                if (hMem == IntPtr.Zero) continue;
                var ptr = GlobalLock(hMem);
                if (ptr == IntPtr.Zero)
                {
                    _ = GlobalFree(hMem);
                    continue;
                }
                try { Marshal.Copy(data, 0, ptr, data.Length); }
                finally { _ = GlobalUnlock(hMem); }
                if (SetClipboardData(fmt, hMem) == IntPtr.Zero)
                    _ = GlobalFree(hMem);
            }
        }
        finally { _ = CloseClipboard(); }
    }

    internal static void TryClearClipboardIfSequenceUnchanged(IntPtr ownerHwnd, uint expectedSeq)
    {
        if (GetClipboardSequenceNumber() != expectedSeq) return;
        if (!OpenClipboard(ownerHwnd)) return;
        try
        {
            if (GetClipboardSequenceNumber() == expectedSeq)
                _ = EmptyClipboard();
        }
        finally { _ = CloseClipboard(); }
    }

    [DllImport("user32.dll")]
    internal static extern int CountClipboardFormats();

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindow(IntPtr hWnd);

    internal const uint GA_ROOTOWNER = 3;

    [DllImport("user32.dll")]
    internal static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, char[] lpString, int nMaxCount);

    internal static string? TryGetWindowAppName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                var name = proc.ProcessName?.Trim();
                if (!string.IsNullOrEmpty(name) &&
                    !string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    return char.IsLower(name[0]) ? char.ToUpperInvariant(name[0]) + name[1..] : name;
                }
            }
            catch
            {
                // Process may have exited or disallow inspection; fall back to window title.
            }
        }

        var buffer = new char[128];
        var len = GetWindowText(hwnd, buffer, buffer.Length);
        if (len <= 0) return null;

        var title = new string(buffer, 0, Math.Min(len, buffer.Length)).Trim();
        if (title.Length == 0) return null;
        return title.Length > 40 ? title[..37] + "..." : title;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    internal static PixelPoint GetCursorPosition() =>
        GetCursorPos(out var pt) ? new PixelPoint(pt.X, pt.Y) : new PixelPoint(100, 100);

    internal static bool RegisterRawInputKeyboard(IntPtr hwnd, bool enable)
    {
        var devices = new RAWINPUTDEVICE[]
        {
            new()
            {
                usUsagePage = 0x01,
                usUsage = 0x06,
                dwFlags = enable ? RIDEV_INPUTSINK : RIDEV_REMOVE,
                hwndTarget = enable ? hwnd : IntPtr.Zero,
            },
        };
        return RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    internal static bool TryGetRawKeyboard(IntPtr lParam, out IntPtr device, out ushort vKey, out ushort flags)
    {
        device = IntPtr.Zero;
        vKey = 0;
        flags = 0;

        var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        var maxSize = (uint)Marshal.SizeOf<RAWINPUT>();
        uint size = 0;
        if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 ||
            size < headerSize + (uint)Marshal.SizeOf<RAWKEYBOARD>() ||
            size > maxSize)
            return false;

        if (GetRawInputData(lParam, RID_INPUT, out var raw, ref size, headerSize) == unchecked((uint)-1))
            return false;

        if (raw.Header.dwType != RIM_TYPEKEYBOARD)
            return false;

        device = raw.Header.hDevice;
        vKey = raw.Data.Keyboard.VKey;
        flags = raw.Data.Keyboard.Flags;
        return true;
    }

    internal static bool AreCopyModifiersDown(ushort vKey) =>
        IsCopyShortcut(vKey, ctrl: IsKeyDown(VK_CONTROL), shift: IsKeyDown(VK_SHIFT),
            altOrWin: IsKeyDown(VK_MENU) || IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN));

    /// <summary>Ctrl+C, Ctrl+Shift+C (terminals) or Ctrl+Insert.</summary>
    internal static bool IsCopyShortcut(ushort vKey, bool ctrl, bool shift, bool altOrWin) =>
        ctrl && !altOrWin && (vKey == VK_C || (vKey == VK_INSERT && !shift));

    internal static bool IsKeyCurrentlyDown(int vKey) => IsKeyDown(vKey);

    internal static bool IsTargetForeground(IntPtr targetWindow)
    {
        if (targetWindow == IntPtr.Zero || !IsWindow(targetWindow)) return false;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        return fg == targetWindow || GetAncestor(fg, GA_ROOTOWNER) == targetWindow;
    }

    static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    internal static bool SendCopyShortcut() => SendCtrlShortcut(VK_C);

    internal static bool SendPasteShortcut() => SendCtrlShortcut(VK_V);

    static bool SendCtrlShortcut(ushort keyVk)
    {
        var inputs = new List<INPUT>(16);

        // If Alt is held from the global hotkey, tap an unassigned VK before releasing Alt so
        // Windows does not interpret the bare Alt key-up as menu-bar activation in the target app.
        if (IsKeyDown(VK_MENU) || IsKeyDown(VK_LMENU) || IsKeyDown(VK_RMENU))
        {
            inputs.Add(Key(VK_MENU_SUPPRESS, keyUp: false));
            inputs.Add(Key(VK_MENU_SUPPRESS, keyUp: true));
        }

        // Release any held modifiers from the global hotkey so the target app sees a clean Ctrl+C / Ctrl+V.
        ReleaseIfDown(inputs, VK_MENU, VK_LMENU, VK_RMENU, VK_SHIFT, VK_LSHIFT, VK_RSHIFT, VK_LWIN, VK_RWIN, VK_CONTROL, VK_LCONTROL, VK_RCONTROL);

        inputs.Add(Key(VK_CONTROL, keyUp: false));
        inputs.Add(Key(keyVk, keyUp: false));
        inputs.Add(Key(keyVk, keyUp: true));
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

    static INPUT Key(ushort vk, bool keyUp)
    {
        var flags = keyUp ? KEYEVENTF_KEYUP : 0u;
        if (vk is VK_RMENU or VK_RCONTROL or VK_LWIN or VK_RWIN)
            flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            Type = INPUT_KEYBOARD,
            U = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    dwFlags = flags,
                },
            },
        };
    }
}
