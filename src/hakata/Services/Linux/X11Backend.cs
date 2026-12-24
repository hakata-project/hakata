using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Hakata.Infrastructure;

namespace Hakata.Services;

internal readonly record struct X11WindowInfo(nint Id, uint Pid);

/// <summary>
/// Everything <see cref="GlobalHotkeyService"/> needs from an X11 session. The real implementation is
/// <see cref="X11Backend"/>; tests inject fakes so no unit test ever talks to a live X server.
/// Events are raised on a backend thread.
/// </summary>
internal interface IX11Backend : IDisposable
{
    event Action? HotkeyPressed;

    /// <summary>The CLIPBOARD selection got a new owner (a copy happened). Arguments are the signal arrival time and the
    /// last press of C or Insert, null when the keyboard layout has no C.</summary>
    event Action<DateTimeOffset, DateTimeOffset?>? ClipboardChanged;

    bool HasClipboardMonitoring { get; }
    bool CanSynthesizeInput { get; }

    /// <summary>Enables/disables delivery of <see cref="ClipboardChanged"/>.</summary>
    bool MonitorClipboard { get; set; }

    bool TryGrabHotkey(GlobalHotkeyBinding binding);
    void UngrabHotkey();

    /// <summary>Reads UTF-8 text of PRIMARY or CLIPBOARD; null when empty, too large, not text or password-manager flagged.</summary>
    Task<string?> ReadSelectionTextAsync(bool primary, CancellationToken ct = default);

    /// <summary>Window currently active according to the window manager (Id 0 when unknown).</summary>
    X11WindowInfo GetActiveWindow();

    uint GetWindowPid(nint window);
    PixelPoint GetPointerPosition();
    bool IsWindowAlive(nint window);
    bool ActivateWindow(nint window);
    bool SendPasteShortcut();

    /// <summary>True while the hotkey itself or Ctrl/Alt/Shift/Super is physically down, which would corrupt a synthesized Ctrl+V.</summary>
    bool AreHotkeyKeysHeld();
}

/// <summary>Pure helpers translating the app's (Windows-style) hotkey bindings to X11 keysyms and modifier masks.</summary>
internal static class X11KeyMap
{
    public static bool TryGetKeysym(uint virtualKey, out nuint keysym)
    {
        keysym = 0;
        switch (virtualKey)
        {
            case >= 'A' and <= 'Z':
                keysym = virtualKey + 0x20; // XK_a..XK_z (Latin-1 keysyms equal their code points)
                return true;
            case >= '0' and <= '9':
                keysym = virtualKey;
                return true;
            case >= 0x70 and <= 0x87: // VK_F1..VK_F24 -> XK_F1 (0xffbe) ..
                keysym = 0xffbe + (virtualKey - 0x70);
                return true;
        }

        keysym = virtualKey switch
        {
            0x20 => 0x0020,  // Space
            0x0D => 0xff0d,  // Return
            0x09 => 0xff09,  // Tab
            0x2D => 0xff63,  // Insert
            0x2E => 0xffff,  // Delete
            0x24 => 0xff50,  // Home
            0x23 => 0xff57,  // End
            0x21 => 0xff55,  // Prior (Page Up)
            0x22 => 0xff56,  // Next (Page Down)
            0x26 => 0xff52,  // Up
            0x28 => 0xff54,  // Down
            0x25 => 0xff51,  // Left
            0x27 => 0xff53,  // Right
            0xBA => 0x003b,  // ;
            0xBB => 0x003d,  // =
            0xBC => 0x002c,  // ,
            0xBD => 0x002d,  // -
            0xBE => 0x002e,  // .
            0xBF => 0x002f,  // /
            0xC0 => 0x0060,  // `
            _ => 0,
        };
        return keysym != 0;
    }

    public static uint ToX11Modifiers(HotkeyModifiers modifiers)
    {
        uint mask = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) mask |= X11Native.ShiftMask;
        if (modifiers.HasFlag(HotkeyModifiers.Control)) mask |= X11Native.ControlMask;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) mask |= X11Native.Mod1Mask;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) mask |= X11Native.Mod4Mask;
        return mask;
    }

    /// <summary>
    /// Every combination of the "ignored" lock modifiers (CapsLock, NumLock, ScrollLock), always including 0,
    /// so the grab fires regardless of the lock state.
    /// </summary>
    public static uint[] LockCombinations(uint numLockMask, uint scrollLockMask)
    {
        var locks = new List<uint> { X11Native.LockMask };
        if (numLockMask != 0 && !locks.Contains(numLockMask)) locks.Add(numLockMask);
        if (scrollLockMask != 0 && !locks.Contains(scrollLockMask)) locks.Add(scrollLockMask);

        var result = new List<uint>();
        for (var subset = 0; subset < 1 << locks.Count; subset++)
        {
            uint combo = 0;
            for (var i = 0; i < locks.Count; i++)
            {
                if ((subset & (1 << i)) != 0) combo |= locks[i];
            }
            result.Add(combo);
        }
        return [.. result];
    }
}

/// <summary>
/// Real X11 implementation over libX11/libXfixes/libXtst on its own connection (the UI toolkit's connection is never
/// touched). One event thread owns reading events; every Xlib call is serialized by <see cref="gate"/>.
/// Creation fails silently (null) when libraries, the display or both extensions are missing.
/// </summary>
internal sealed class X11Backend : IX11Backend
{
    const int MaxSelectionBytes = 512 * 1024;
    static readonly TimeSpan SelectionTimeout = TimeSpan.FromMilliseconds(1500);

    // Holding Ctrl+C makes the app copy again on every key repeat, which looks like a double copy.
    static readonly TimeSpan SameCopyWindow = TimeSpan.FromMilliseconds(200);

    // The Xlib error handler is process-global: install it only around our own calls and chain foreign errors.
    static readonly object ErrorScopeLock = new();
    static readonly X11Native.XErrorHandler ErrorHandler = OnXError;
    static IntPtr errorDisplay;
    static IntPtr previousErrorHandler;
    static int capturedError;

    readonly object gate = new();
    readonly SemaphoreSlim readGate = new(1, 1);
    readonly Thread eventThread;
    IntPtr display;
    nuint root;
    nuint window;
    nuint atomClipboard, atomPrimary, atomUtf8, atomString, atomTargets, atomAtom, atomProperty, atomIncr;
    nuint atomActive, atomPid, atomWindowType, atomCardinal;
    int fixesEventBase;
    bool hasXfixes;
    bool hasXtest;
    bool monitorClipboard;
    int grabbedKeycode;
    uint grabbedModifiers;
    uint[] grabbedLockCombos = [];
    uint lockMaskIgnored;
    GlobalHotkeyBinding? requestedHotkey;
    // Server times of the events that trigger selection reads: ICCCM 2.4 asks for these instead of CurrentTime.
    nuint hotkeyTime;
    nuint clipboardTime;
    bool hotkeyDown;
    readonly byte[] keymap = new byte[32];
    bool copyKeyHeld; // C or Insert has been down ever since the last reported clipboard change
    long lastClipboardRaise;
    byte[] copyKeycodes = [];
    bool copyKeyDown;
    DateTimeOffset copyKeyPressedAt; // only presses seen by WatchCopyKey
    PendingConversion? pending;
    volatile bool stopping;
    bool disposed;

    sealed record PendingConversion(nuint Selection, nuint Target, TaskCompletionSource<SelectionResult> Tcs);

    readonly record struct SelectionResult(bool Ok, byte[]? Bytes, nuint[]? Atoms)
    {
        public static SelectionResult Fail => new(false, null, null);
    }

    public event Action? HotkeyPressed;
    public event Action<DateTimeOffset, DateTimeOffset?>? ClipboardChanged;

    public bool HasClipboardMonitoring => hasXfixes;
    public bool CanSynthesizeInput => hasXtest;

    /// <summary>Time the next PRIMARY read will request; CurrentTime (0) unless a hotkey press is waiting for its read.</summary>
    internal nuint PrimaryRequestTime
    {
        get
        {
            lock (gate)
                return hotkeyTime;
        }
    }

    X11Backend()
    {
        eventThread = new Thread(EventLoop) { IsBackground = true, Name = "hakata-x11" };
    }

    /// <summary>Opens a private connection; returns null (silently) when X11 input support is not usable.</summary>
    public static X11Backend? TryCreate()
    {
        X11Backend? backend = null;
        try
        {
            if (!X11Native.TryLoadLibraries(out var hasXfixesLibrary, out var hasXtstLibrary))
                return null;

            backend = new X11Backend { hasXfixes = hasXfixesLibrary, hasXtest = hasXtstLibrary };
            if (!backend.Initialize())
            {
                backend.Dispose();
                return null;
            }

            backend.eventThread.Start();
            return backend;
        }
        catch (Exception)
        {
            try { backend?.Dispose(); } catch (Exception) { }
            return null;
        }
    }

    bool Initialize()
    {
        display = X11Native.XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
            return false;

        root = X11Native.XDefaultRootWindow(display);

        // Holding the hotkey must fire once: with this set, auto-repeat sends no fake KeyRelease between its KeyPresses.
        X11Native.XkbSetDetectableAutoRepeat(display, 1, IntPtr.Zero);

        hasXtest = hasXtest && X11Native.XTestQueryExtension(display, out _, out _, out _, out _) != 0;
        var mayUseXfixes = hasXfixes;
        hasXfixes = false;
        if (mayUseXfixes && X11Native.XFixesQueryExtension(display, out fixesEventBase, out _) != 0)
        {
            // Selection owner events were added in XFixes 2.0; the version query is required before using them.
            int major = 2, minor = 0;
            hasXfixes = X11Native.XFixesQueryVersion(display, ref major, ref minor) != 0 && major >= 2;
        }

        // Without XFixes we can still grab the hotkey and read PRIMARY; without any of them there is nothing to offer.
        window = X11Native.XCreateWindow(display, root, 0, 0, 1, 1, 0, 0, X11Native.InputOnly, IntPtr.Zero, 0, IntPtr.Zero);
        if (window == 0)
            return false;

        atomClipboard = Intern("CLIPBOARD");
        atomPrimary = Intern("PRIMARY");
        atomUtf8 = Intern("UTF8_STRING");
        atomString = Intern("STRING");
        atomTargets = Intern("TARGETS");
        atomAtom = Intern("ATOM");
        atomProperty = Intern("HAKATA_SELECTION");
        atomIncr = Intern("INCR");
        atomActive = Intern("_NET_ACTIVE_WINDOW");
        atomPid = Intern("_NET_WM_PID");
        atomWindowType = Intern("WINDOW");
        atomCardinal = Intern("CARDINAL");

        lock (gate)
        {
            RefreshLockMasks();
            RefreshCopyKeycodes();
        }

        X11Native.XFlush(display);
        return true;
    }

    void RefreshLockMasks()
    {
        var (num, scroll) = QueryLockMasks();
        lockMaskIgnored = X11Native.LockMask | num | scroll;
        grabbedLockCombos = X11KeyMap.LockCombinations(num, scroll);
    }

    nuint Intern(string name) => X11Native.XInternAtom(display, name, 0);

    public bool MonitorClipboard
    {
        get => monitorClipboard;
        set
        {
            lock (gate)
            {
                if (disposed || !hasXfixes || monitorClipboard == value)
                    return;
                monitorClipboard = value;
                clipboardTime = X11Native.CurrentTime; // unknown again until the next owner change is seen
                Guarded(() =>
                {
                    X11Native.XFixesSelectSelectionInput(display, window, atomClipboard,
                        value ? X11Native.XFixesSetSelectionOwnerNotifyMask : 0);
                    return 0;
                }, out _);
                X11Native.XFlush(display);
            }
        }
    }

    // ---- hotkey ----

    public bool TryGrabHotkey(GlobalHotkeyBinding binding)
    {
        lock (gate)
        {
            if (disposed)
                return false;
            UngrabCore();
            requestedHotkey = GrabCore(binding) ? binding : null;
            return requestedHotkey is not null;
        }
    }

    bool GrabCore(GlobalHotkeyBinding binding)
    {
        if (!X11KeyMap.TryGetKeysym(binding.VirtualKey, out var keysym))
            return false;
        var keycode = X11Native.XKeysymToKeycode(display, keysym);
        if (keycode == 0)
            return false;

        var mods = X11KeyMap.ToX11Modifiers(binding.Modifiers);
        var combos = grabbedLockCombos;
        Guarded(() =>
        {
            foreach (var combo in combos)
            {
                X11Native.XGrabKey(display, keycode, mods | combo, root, 0, X11Native.GrabModeAsync,
                    X11Native.GrabModeAsync);
            }
            return 0;
        }, out var error);

        grabbedKeycode = keycode;
        grabbedModifiers = mods;
        if (error != 0)
        {
            // BadAccess: another client (usually the desktop's own keybinding) owns this combination.
            UngrabCore();
            return false;
        }
        return true;
    }

    public void UngrabHotkey()
    {
        lock (gate)
        {
            requestedHotkey = null;
            if (!disposed)
                UngrabCore();
        }
    }

    void UngrabCore()
    {
        hotkeyDown = false;
        hotkeyTime = X11Native.CurrentTime;
        if (grabbedKeycode == 0)
            return;
        var keycode = grabbedKeycode;
        var mods = grabbedModifiers;
        var combos = grabbedLockCombos;
        grabbedKeycode = 0;
        grabbedModifiers = 0;
        Guarded(() =>
        {
            foreach (var combo in combos)
                X11Native.XUngrabKey(display, keycode, mods | combo, root);
            return 0;
        }, out _);
        X11Native.XFlush(display);
    }

    /// <summary>
    /// Keycodes and modifier bits move when the layout changes, and passive grabs are per keycode: refresh Xlib's cached
    /// map (as Xlib requires on MappingNotify) and move the grab along. The binding is kept if the new layout cannot
    /// express it, so switching back restores the hotkey.
    /// </summary>
    void HandleMappingNotify(ref X11Native.XEvent ev)
    {
        if (ev.map_request == X11Native.MappingPointer)
            return;
        X11Native.XRefreshKeyboardMapping(ref ev);
        RefreshCopyKeycodes();

        // The server also sends this whenever another keyboard becomes the active one, usually with an identical map and
        // right as its first key goes down: releasing the grab then would leak the hotkey to the focused app.
        var (num, scroll) = QueryLockMasks();
        if (grabbedKeycode != 0 && requestedHotkey is { } current &&
            X11KeyMap.TryGetKeysym(current.VirtualKey, out var keysym) &&
            X11Native.XKeysymToKeycode(display, keysym) == grabbedKeycode &&
            lockMaskIgnored == (X11Native.LockMask | num | scroll))
            return;

        UngrabCore(); // with the old keycode and lock combinations
        RefreshLockMasks();
        if (requestedHotkey is { } binding)
            GrabCore(binding);
    }

    (uint NumLock, uint ScrollLock) QueryLockMasks()
    {
        uint num = 0, scroll = 0;
        var map = X11Native.XGetModifierMapping(display);
        if (map == IntPtr.Zero)
            return (X11Native.Mod2Mask, 0);
        try
        {
            // XModifierKeymap { int max_keypermod; KeyCode *modifiermap; } (8 modifiers x max_keypermod keycodes)
            var perMod = Marshal.ReadInt32(map, 0);
            var keys = Marshal.ReadIntPtr(map, IntPtr.Size);
            var numCode = X11Native.XKeysymToKeycode(display, X11Native.XK_Num_Lock);
            var scrollCode = X11Native.XKeysymToKeycode(display, X11Native.XK_Scroll_Lock);
            if (perMod > 0 && keys != IntPtr.Zero)
            {
                for (var mod = 3; mod < 8; mod++) // Mod1..Mod5 only: Shift/Lock/Control are never lock keys here
                {
                    for (var i = 0; i < perMod; i++)
                    {
                        var code = Marshal.ReadByte(keys, mod * perMod + i);
                        if (code == 0) continue;
                        if (numCode != 0 && code == numCode) num |= 1u << mod;
                        if (scrollCode != 0 && code == scrollCode) scroll |= 1u << mod;
                    }
                }
            }
        }
        finally
        {
            X11Native.XFreeModifiermap(map);
        }

        // Conventional default when the map does not list Num_Lock.
        return (num == 0 ? X11Native.Mod2Mask : num, scroll);
    }

    // ---- event loop ----

    void EventLoop()
    {
        var fd = 0;
        lock (gate)
        {
            if (!disposed)
                fd = X11Native.XConnectionNumber(display);
        }
        var fds = new X11Native.PollFd[1];

        while (!stopping)
        {
            try
            {
                var raiseHotkey = false;
                var raiseClipboard = false;
                var watchCopyKey = false;
                DateTimeOffset? copyKeyPress = null;
                lock (gate)
                {
                    if (disposed) return;
                    if (copyKeyHeld || IsSecondCopyPossible())
                        WatchCopyKey();
                    while (X11Native.XPending(display) > 0)
                    {
                        X11Native.XNextEvent(display, out var ev);
                        if (ev.type == X11Native.KeyPress)
                        {
                            if (grabbedKeycode != 0 && ev.key_keycode == (uint)grabbedKeycode &&
                                (ev.key_state & ~lockMaskIgnored) == grabbedModifiers)
                            {
                                if (!hotkeyDown) // not on key repeat: the time belongs to the press that triggers the read
                                {
                                    hotkeyTime = ev.key_time;
                                    raiseHotkey = true;
                                }
                                hotkeyDown = true;
                            }
                        }
                        else if (ev.type == X11Native.KeyRelease)
                        {
                            if (ev.key_keycode == (uint)grabbedKeycode)
                            {
                                hotkeyDown = false;
                                hotkeyTime = X11Native.CurrentTime; // also covers presses that never led to a read
                            }
                        }
                        else if (ev.type == X11Native.SelectionNotify)
                        {
                            HandleSelectionNotify(in ev);
                        }
                        else if (ev.type == X11Native.MappingNotify)
                        {
                            HandleMappingNotify(ref ev);
                        }
                        else if (hasXfixes && ev.type == fixesEventBase + X11Native.XFixesSelectionNotify)
                        {
                            if (monitorClipboard && ev.fixes_selection == atomClipboard &&
                                ev.fixes_subtype == 0 /* XFixesSetSelectionOwnerNotify */ &&
                                ev.fixes_owner != 0 && ev.fixes_owner != window)
                            {
                                clipboardTime = ev.fixes_timestamp;
                                raiseClipboard = true;
                            }
                        }
                    }

                    if (raiseClipboard)
                    {
                        WatchCopyKey();
                        if (copyKeyHeld && Stopwatch.GetElapsedTime(lastClipboardRaise) > SameCopyWindow)
                        {
                            raiseClipboard = false;
                        }
                        else
                        {
                            copyKeyHeld = copyKeyDown;
                            lastClipboardRaise = Stopwatch.GetTimestamp();
                            copyKeyPress = copyKeycodes.Length == 0 ? null : copyKeyPressedAt;
                        }
                    }
                    watchCopyKey = copyKeyHeld || IsSecondCopyPossible();
                }

                var arrival = DateTimeOffset.UtcNow;
                if (raiseHotkey) HotkeyPressed?.Invoke();
                if (raiseClipboard) ClipboardChanged?.Invoke(arrival, copyKeyPress);

                fds[0] = new X11Native.PollFd { fd = fd, events = X11Native.POLLIN };
                // Short timeout: a reply read by another thread's round trip may already sit in Xlib's queue.
                // Shorter still while watching for the release and the new press between two quick copies.
                X11Native.poll(fds, 1, watchCopyKey ? 10 : 25);
            }
            catch (Exception)
            {
                Thread.Sleep(50);
            }
        }
    }

    bool IsSecondCopyPossible() => Stopwatch.GetElapsedTime(lastClipboardRaise) <= DoubleCopyDetector.DefaultMaxInterval;

    void WatchCopyKey()
    {
        var down = IsCopyKeyDown();
        if (down && !copyKeyDown)
            copyKeyPressedAt = DateTimeOffset.UtcNow;
        if (!down)
            copyKeyHeld = false;
        copyKeyDown = down;
    }

    /// <summary>The keys of Ctrl+C and Ctrl+Insert. C sits on another key in some layouts, and any of the user's layouts
    /// can be the active one.</summary>
    void RefreshCopyKeycodes()
    {
        const int maxLayouts = 4;
        var codes = new List<byte>();
        for (var code = 8; code <= 255; code++) // the range the X protocol allows
        {
            for (var layout = 0; layout < maxLayouts; layout++)
            {
                if (X11Native.XkbKeycodeToKeysym(display, (byte)code, layout, 0) != X11Native.XK_c)
                    continue;
                codes.Add((byte)code);
                break;
            }
        }
        var insert = X11Native.XKeysymToKeycode(display, X11Native.XK_Insert);
        if (codes.Count > 0 && insert != 0) // without a known C no press can be required, see ClipboardChanged
            codes.Add(insert);
        copyKeycodes = [.. codes];
    }

    bool IsCopyKeyDown()
    {
        if (copyKeycodes.Length == 0)
            return false;
        X11Native.XQueryKeymap(display, keymap); // bit N of the 32 bytes is the key with keycode N
        foreach (var code in copyKeycodes)
        {
            if ((keymap[code / 8] & (1 << (code % 8))) != 0)
                return true;
        }
        return false;
    }

    void HandleSelectionNotify(in X11Native.XEvent ev)
    {
        var current = pending;
        if (current is null || ev.sel_selection != current.Selection || ev.sel_target != current.Target)
            return;
        pending = null;

        var result = SelectionResult.Fail;
        if (ev.sel_property != 0)
        {
            var property = ev.sel_property;
            result = Guarded(() => ReadProperty(window, property, MaxSelectionBytes / 4), out _);
            Guarded(() => X11Native.XDeleteProperty(display, window, property), out _);
        }
        current.Tcs.TrySetResult(result);
    }

    SelectionResult ReadProperty(nuint win, nuint property, int maxLongs)
    {
        var status = X11Native.XGetWindowProperty(display, win, property, 0, maxLongs, 0, 0 /* AnyPropertyType */,
            out var type, out var format, out var count, out var bytesAfter, out var data);
        if (status != X11Native.Success || data == IntPtr.Zero)
            return SelectionResult.Fail;

        try
        {
            if (type == atomIncr || bytesAfter != 0 || format == 0)
                return SelectionResult.Fail; // INCR transfers and oversized payloads are intentionally unsupported

            var n = checked((int)count);
            if (format == 8)
            {
                var bytes = new byte[n];
                Marshal.Copy(data, bytes, 0, n);
                return new SelectionResult(true, bytes, null);
            }
            if (format == 32)
            {
                var items = new nuint[n]; // format-32 items are C longs (8 bytes) in client memory
                for (var i = 0; i < n; i++)
                    items[i] = (nuint)Marshal.ReadInt64(data, i * 8);
                return new SelectionResult(true, null, items);
            }
            return SelectionResult.Fail;
        }
        finally
        {
            X11Native.XFree(data);
        }
    }

    // ---- selection reads ----

    public async Task<string?> ReadSelectionTextAsync(bool primary, CancellationToken ct = default)
    {
        try
        {
            await readGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            if (disposed)
                return null;
            var selection = primary ? atomPrimary : atomClipboard;
            // The press belongs to this one read; a later read without a key event (command line, tray) must not reuse
            // it, because owners refuse requests older than their ownership.
            var time = primary ? hotkeyTime : clipboardTime;
            if (primary)
                hotkeyTime = X11Native.CurrentTime;
            var target = atomUtf8;

            var targets = await ConvertAsync(selection, atomTargets, time, ct).ConfigureAwait(false);
            if (targets.Ok && targets.Atoms is { } atoms)
            {
                if (!primary && ContainsPasswordManagerHint(atoms))
                    return null;
                if (Array.IndexOf(atoms, atomUtf8) < 0)
                {
                    if (Array.IndexOf(atoms, atomString) < 0)
                        return null;
                    target = atomString;
                }
            }

            var data = await ConvertAsync(selection, target, time, ct).ConfigureAwait(false);
            if (!data.Ok || data.Bytes is not { Length: > 0 } bytes)
                return null;

            var text = (target == atomUtf8 ? Encoding.UTF8 : Encoding.Latin1).GetString(bytes).TrimEnd('\0');
            return string.IsNullOrEmpty(text) ? null : text;
        }
        finally
        {
            try { readGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    bool ContainsPasswordManagerHint(nuint[] targetAtoms)
    {
        nuint hint;
        lock (gate)
        {
            if (disposed) return true;
            hint = X11Native.XInternAtom(display, WaylandDataControlClient.SecretHintMimeType, 1 /* only if exists */);
        }
        return hint != 0 && Array.IndexOf(targetAtoms, hint) >= 0;
    }

    async Task<SelectionResult> ConvertAsync(nuint selection, nuint target, nuint time, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<SelectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (disposed || X11Native.XGetSelectionOwner(display, selection) == 0)
                return SelectionResult.Fail;
            pending = new PendingConversion(selection, target, tcs);
            Guarded(() =>
            {
                X11Native.XDeleteProperty(display, window, atomProperty);
                X11Native.XConvertSelection(display, selection, target, atomProperty, window, time);
                return 0;
            }, out _);
            X11Native.XFlush(display);
        }

        try
        {
            return await tcs.Task.WaitAsync(SelectionTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return SelectionResult.Fail;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(pending?.Tcs, tcs))
                    pending = null;
            }
        }
    }

    // ---- windows / pointer / input ----

    public X11WindowInfo GetActiveWindow()
    {
        lock (gate)
        {
            if (disposed) return default;
            var id = Guarded(() => ReadCardinalProperty(root, atomActive, atomWindowType), out var err);
            if (err != 0 || id == 0) return default;
            var pid = Guarded(() => ReadCardinalProperty(id, atomPid, atomCardinal), out _);
            return new X11WindowInfo((nint)id, (uint)pid);
        }
    }

    public uint GetWindowPid(nint target)
    {
        lock (gate)
        {
            if (disposed || target == 0) return 0;
            var id = (nuint)target;
            return (uint)Guarded(() => ReadCardinalProperty(id, atomPid, atomCardinal), out _);
        }
    }

    nuint ReadCardinalProperty(nuint win, nuint property, nuint type)
    {
        var status = X11Native.XGetWindowProperty(display, win, property, 0, 1, 0, type,
            out var actualType, out var format, out var count, out _, out var data);
        if (status != X11Native.Success || data == IntPtr.Zero)
            return 0;
        try
        {
            return actualType == type && format == 32 && count >= 1 ? (nuint)Marshal.ReadInt64(data) : 0;
        }
        finally
        {
            X11Native.XFree(data);
        }
    }

    public PixelPoint GetPointerPosition()
    {
        lock (gate)
        {
            if (disposed) return default;
            var point = Guarded(() =>
            {
                X11Native.XQueryPointer(display, root, out _, out _, out var rx, out var ry, out _, out _, out _);
                return new PixelPoint(rx, ry);
            }, out var err);
            return err != 0 ? default : point;
        }
    }

    public bool IsWindowAlive(nint target)
    {
        lock (gate)
        {
            if (disposed || target == 0) return false;
            var id = (nuint)target;
            Guarded(() =>
            {
                // Any reply-bearing request on the window works: BadWindow is surfaced through the error scope.
                _ = X11Native.XGetWindowProperty(display, id, atomPid, 0, 1, 0, atomCardinal, out _, out _, out _, out _,
                    out var data);
                if (data != IntPtr.Zero) X11Native.XFree(data);
                return 0;
            }, out var err);
            return err == 0;
        }
    }

    public bool ActivateWindow(nint target)
    {
        lock (gate)
        {
            if (disposed || target == 0) return false;
            var id = (nuint)target;
            Guarded(() =>
            {
                var ev = new X11Native.XEvent
                {
                    type = X11Native.ClientMessage,
                    display = display,
                    window = id,
                    cm_message_type = atomActive,
                    cm_format = 32,
                    cm_l0 = 2, // EWMH source indication: 2 = pager/user-initiated request
                    cm_l1 = 0, // CurrentTime
                    cm_l2 = 0,
                };
                X11Native.XSendEvent(display, root, 0,
                    (nint)(X11Native.SubstructureNotifyMask | X11Native.SubstructureRedirectMask), ref ev);
                return 0;
            }, out var err);
            X11Native.XFlush(display);
            return err == 0;
        }
    }

    public bool SendPasteShortcut()
    {
        lock (gate)
        {
            if (disposed || !hasXtest) return false;
            var ctrl = X11Native.XKeysymToKeycode(display, X11Native.XK_Control_L);
            var v = X11Native.XKeysymToKeycode(display, X11Native.XK_v);
            if (ctrl == 0 || v == 0) return false;

            Guarded(() =>
            {
                X11Native.XTestFakeKeyEvent(display, ctrl, 1, X11Native.CurrentTime);
                X11Native.XTestFakeKeyEvent(display, v, 1, X11Native.CurrentTime);
                X11Native.XTestFakeKeyEvent(display, v, 0, X11Native.CurrentTime);
                X11Native.XTestFakeKeyEvent(display, ctrl, 0, X11Native.CurrentTime);
                return 0;
            }, out var err);
            X11Native.XFlush(display);
            return err == 0;
        }
    }

    public bool AreHotkeyKeysHeld()
    {
        const uint held = X11Native.ShiftMask | X11Native.ControlMask | X11Native.Mod1Mask | X11Native.Mod4Mask;
        lock (gate)
        {
            if (disposed) return false;
            if (hotkeyDown) return true;
            return Guarded(() =>
            {
                X11Native.XQueryPointer(display, root, out _, out _, out _, out _, out _, out _, out var state);
                return (state & held) != 0;
            }, out var err) && err == 0;
        }
    }

    // ---- error scope ----

    /// <summary>
    /// Runs <paramref name="op"/> with a temporary Xlib error handler, then XSync so asynchronous protocol errors for
    /// our requests (e.g. BadAccess on XGrabKey) are reported before returning. Must be called with <see cref="gate"/> held.
    /// </summary>
    T Guarded<T>(Func<T> op, out int error)
    {
        lock (ErrorScopeLock)
        {
            errorDisplay = display;
            capturedError = 0;
            previousErrorHandler = X11Native.XSetErrorHandler(ErrorHandler);
            try
            {
                var result = op();
                X11Native.XSync(display, 0);
                error = capturedError;
                return result;
            }
            finally
            {
                X11Native.XSetErrorHandler(previousErrorHandler);
                errorDisplay = IntPtr.Zero;
            }
        }
    }

    static int OnXError(IntPtr dpy, ref X11Native.XErrorEvent e)
    {
        try
        {
            if (dpy == errorDisplay)
            {
                capturedError = e.error_code == 0 ? -1 : e.error_code;
                return 0;
            }

            // Errors for other connections (the UI toolkit's) keep their original handling.
            if (previousErrorHandler != IntPtr.Zero)
            {
                var previous = Marshal.GetDelegateForFunctionPointer<X11Native.XErrorHandler>(previousErrorHandler);
                return previous(dpy, ref e);
            }
        }
        catch (Exception)
        {
            // Never let an exception cross the native boundary.
        }
        return 0;
    }

    public void Dispose()
    {
        Thread? thread;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            stopping = true;
            pending?.Tcs.TrySetResult(SelectionResult.Fail);
            pending = null;
            thread = eventThread.IsAlive ? eventThread : null;
        }

        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(1));

        lock (gate)
        {
            if (display != IntPtr.Zero)
            {
                try
                {
                    if (grabbedKeycode != 0)
                    {
                        var keycode = grabbedKeycode;
                        foreach (var combo in grabbedLockCombos)
                            X11Native.XUngrabKey(display, keycode, grabbedModifiers | combo, root);
                    }
                    if (window != 0)
                        X11Native.XDestroyWindow(display, window);
                    X11Native.XCloseDisplay(display);
                }
                catch (Exception)
                {
                }
                display = IntPtr.Zero;
            }
        }
    }
}
