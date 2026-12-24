using System;
using System.Runtime.InteropServices;

namespace Hakata.Services;

/// <summary>
/// Minimal Xlib / XFixes / XTest P/Invoke surface used by <see cref="X11Backend"/>. All X types that are
/// <c>unsigned long</c> in C (Window, Atom, Time, KeySym, XID) are <see cref="nuint"/>; the layouts below assume LP64.
/// Loading is lazy: nothing here is touched unless <see cref="IsSupportedRuntime"/> returned true.
/// </summary>
internal static class X11Native
{
    const string LibX11 = "libX11.so.6";
    const string LibXfixes = "libXfixes.so.3";
    const string LibXtst = "libXtst.so.6";

    // X.h event types
    public const int KeyPress = 2;
    public const int KeyRelease = 3;
    public const int SelectionNotify = 31;
    public const int ClientMessage = 33;
    public const int MappingNotify = 34;
    public const int MappingPointer = 2; // XMappingEvent.request

    // X.h masks / constants
    public const int ShiftMask = 1 << 0;
    public const int LockMask = 1 << 1;
    public const int ControlMask = 1 << 2;
    public const int Mod1Mask = 1 << 3;
    public const int Mod2Mask = 1 << 4;
    public const int Mod4Mask = 1 << 6;
    public const long SubstructureNotifyMask = 1L << 19;
    public const long SubstructureRedirectMask = 1L << 20;
    public const int GrabModeAsync = 1;
    public const int Success = 0;
    public const int InputOnly = 2;
    public const nuint CurrentTime = 0;

    // XFixes
    public const nuint XFixesSetSelectionOwnerNotifyMask = 1 << 0;
    public const int XFixesSelectionNotify = 0;

    // Core request opcodes (Xproto.h)
    public const int X_GrabKey = 33;

    // keysymdef.h
    public const nuint XK_Num_Lock = 0xff7f;
    public const nuint XK_Scroll_Lock = 0xff14;
    public const nuint XK_Control_L = 0xffe3;
    public const nuint XK_v = 0x0076;
    public const nuint XK_c = 0x0063;
    public const nuint XK_Insert = 0xff63;

    [StructLayout(LayoutKind.Sequential)]
    public struct XErrorEvent
    {
        public int type;
        public IntPtr display;
        public nuint resourceid;
        public nuint serial;
        public byte error_code;
        public byte request_code;
        public byte minor_code;
    }

    /// <summary>XEvent is a 24-long (192 byte) union; only the fields this app reads/writes are exposed.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 192)]
    public struct XEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public nuint serial;
        [FieldOffset(16)] public int send_event;
        [FieldOffset(24)] public IntPtr display;
        [FieldOffset(32)] public nuint window;

        // XKeyEvent
        [FieldOffset(56)] public nuint key_time;
        [FieldOffset(80)] public uint key_state;
        [FieldOffset(84)] public uint key_keycode;

        // XSelectionEvent (requestor shares the window slot)
        [FieldOffset(40)] public nuint sel_selection;
        [FieldOffset(48)] public nuint sel_target;
        [FieldOffset(56)] public nuint sel_property;
        [FieldOffset(64)] public nuint sel_time;

        // XFixesSelectionNotifyEvent
        [FieldOffset(40)] public int fixes_subtype;
        [FieldOffset(48)] public nuint fixes_owner;
        [FieldOffset(56)] public nuint fixes_selection;
        [FieldOffset(64)] public nuint fixes_timestamp;

        // XMappingEvent
        [FieldOffset(40)] public int map_request;

        // XClientMessageEvent
        [FieldOffset(40)] public nuint cm_message_type;
        [FieldOffset(48)] public int cm_format;
        [FieldOffset(56)] public nint cm_l0;
        [FieldOffset(64)] public nint cm_l1;
        [FieldOffset(72)] public nint cm_l2;
        [FieldOffset(80)] public nint cm_l3;
        [FieldOffset(88)] public nint cm_l4;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int XErrorHandler(IntPtr display, ref XErrorEvent error);

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    public const short POLLIN = 0x0001;

    /// <summary>True when the process can use the layouts above (64-bit Linux).</summary>
    public static bool IsSupportedRuntime =>
        OperatingSystem.IsLinux() && IntPtr.Size == 8 && nuint.Size == 8;

    /// <summary>
    /// Checks which shared libraries can be loaded; never throws. Only libX11 is required: without libXfixes there is no
    /// double-copy detection and without libXtst no synthesized paste, but the hotkey keeps working.
    /// </summary>
    public static bool TryLoadLibraries(out bool hasXfixes, out bool hasXtst)
    {
        hasXfixes = false;
        hasXtst = false;
        if (!IsSupportedRuntime)
            return false;
        try
        {
            if (!CanLoad(LibX11))
                return false;
            hasXfixes = CanLoad(LibXfixes);
            hasXtst = CanLoad(LibXtst);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool CanLoad(string name)
    {
        if (!NativeLibrary.TryLoad(name, out var handle))
            return false;
        NativeLibrary.Free(handle);
        return true;
    }

    // ---- libX11 ----
    [DllImport(LibX11)] public static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] public static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] public static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] public static extern int XConnectionNumber(IntPtr display);
    [DllImport(LibX11)] public static extern int XPending(IntPtr display);
    [DllImport(LibX11)] public static extern int XNextEvent(IntPtr display, out XEvent ev);
    [DllImport(LibX11)] public static extern int XFlush(IntPtr display);
    [DllImport(LibX11)] public static extern int XSync(IntPtr display, int discard);
    [DllImport(LibX11)] public static extern int XFree(IntPtr data);
    [DllImport(LibX11)] public static extern nuint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string name, int onlyIfExists);

    [DllImport(LibX11)]
    public static extern nuint XCreateWindow(IntPtr display, nuint parent, int x, int y, uint width, uint height,
        uint borderWidth, int depth, uint windowClass, IntPtr visual, nuint valueMask, IntPtr attributes);

    [DllImport(LibX11)] public static extern int XDestroyWindow(IntPtr display, nuint window);

    [DllImport(LibX11)]
    public static extern int XGrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow, int ownerEvents,
        int pointerMode, int keyboardMode);

    [DllImport(LibX11)] public static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow);
    [DllImport(LibX11)] public static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(LibX11)] public static extern IntPtr XGetModifierMapping(IntPtr display);
    [DllImport(LibX11)] public static extern int XFreeModifiermap(IntPtr modmap);
    [DllImport(LibX11)] public static extern nuint XkbKeycodeToKeysym(IntPtr display, byte keycode, int group, int level);
    [DllImport(LibX11)] public static extern int XkbSetDetectableAutoRepeat(IntPtr display, int detectable, IntPtr supported);
    [DllImport(LibX11)] public static extern int XRefreshKeyboardMapping(ref XEvent mappingEvent);
    [DllImport(LibX11)] public static extern nuint XGetSelectionOwner(IntPtr display, nuint selection);

    [DllImport(LibX11)]
    public static extern int XConvertSelection(IntPtr display, nuint selection, nuint target, nuint property,
        nuint requestor, nuint time);

    [DllImport(LibX11)]
    public static extern int XGetWindowProperty(IntPtr display, nuint window, nuint property, nint offset, nint length,
        int delete, nuint reqType, out nuint actualType, out int actualFormat, out nuint nitems, out nuint bytesAfter,
        out IntPtr prop);

    [DllImport(LibX11)] public static extern int XDeleteProperty(IntPtr display, nuint window, nuint property);

    [DllImport(LibX11)]
    public static extern int XQueryPointer(IntPtr display, nuint window, out nuint rootReturn, out nuint childReturn,
        out int rootX, out int rootY, out int winX, out int winY, out uint maskReturn);

    [DllImport(LibX11)] public static extern int XQueryKeymap(IntPtr display, [Out] byte[] keys);

    [DllImport(LibX11)]
    public static extern int XSendEvent(IntPtr display, nuint window, int propagate, nint eventMask, ref XEvent ev);

    [DllImport(LibX11)]
    public static extern IntPtr XSetErrorHandler(XErrorHandler? handler);

    [DllImport(LibX11)]
    public static extern IntPtr XSetErrorHandler(IntPtr handler);

    // ---- libXfixes ----
    [DllImport(LibXfixes)]
    public static extern int XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport(LibXfixes)]
    public static extern int XFixesQueryVersion(IntPtr display, ref int major, ref int minor);

    [DllImport(LibXfixes)]
    public static extern void XFixesSelectSelectionInput(IntPtr display, nuint window, nuint selection, nuint eventMask);

    // ---- libXtst ----
    [DllImport(LibXtst)]
    public static extern int XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major,
        out int minor);

    [DllImport(LibXtst)]
    public static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, int isPress, nuint delay);

    // ---- libc ----
    [DllImport("libc", SetLastError = true)]
    public static extern int poll([In, Out] PollFd[] fds, nuint nfds, int timeout);
}
