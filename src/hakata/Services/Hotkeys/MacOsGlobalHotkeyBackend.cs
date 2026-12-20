using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>
/// macOS global hotkey backend:
/// - Primary: TCC-free Carbon <c>RegisterEventHotKey</c> + <c>InstallEventHandler</c>.
/// - Optional: <c>CGEventTapCreate</c> strictly for modifier-only chords when Input Monitoring is granted.
/// </summary>
internal sealed class MacOsGlobalHotkeyBackend : IDisposable
{
    const string CarbonPath = "/System/Library/Frameworks/Carbon.framework/Carbon";
    const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string CoreGraphicsPath = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    const uint EventClassKeyboard = 0x6B657962; // 'keyb'
    const uint EventHotKeyPressed = 5;
    const uint EventParamDirectObject = 0x2D2D2D2D; // '----'
    const uint TypeEventHotKeyId = 0x686B6964; // 'hkid'
    const uint HotkeySignature = 0x484B5441; // 'HKTA'
    const uint HotkeyId = 1;
    const int NoErr = 0;
    const int EventNotHandledErr = -9874;

    const uint CarbonCmdKey = 1 << 8;
    const uint CarbonShiftKey = 1 << 9;
    const uint CarbonOptionKey = 1 << 11;
    const uint CarbonControlKey = 1 << 12;

    const uint CGSessionEventTap = 1;
    const uint CGHeadInsertEventTap = 0;
    const uint CGEventTapOptionListenOnly = 1;
    internal const uint CGEventKeyDown = 10;
    internal const uint CGEventFlagsChanged = 12;
    const ulong CGEventMaskKeyDown = 1UL << 10;
    const ulong CGEventMaskFlagsChanged = 1UL << 12;
    const uint CGEventTapDisabledByTimeout = 0xFFFFFFFEu;
    const uint CGEventTapDisabledByUserInput = 0xFFFFFFFFu;

    const ulong CGEventFlagMaskShift = 0x00020000UL;
    const ulong CGEventFlagMaskControl = 0x00040000UL;
    const ulong CGEventFlagMaskAlternate = 0x00080000UL;
    const ulong CGEventFlagMaskCommand = 0x00100000UL;
    const ulong RelevantModifierMask = CGEventFlagMaskShift | CGEventFlagMaskControl | CGEventFlagMaskAlternate | CGEventFlagMaskCommand;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int CarbonEventHandlerDelegate(IntPtr nextHandler, IntPtr theEvent, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate IntPtr CGEventTapCallbackDelegate(IntPtr proxy, uint type, IntPtr @event, IntPtr userInfo);

    static readonly CarbonEventHandlerDelegate CarbonCallback = OnCarbonEvent;
    static readonly CGEventTapCallbackDelegate EventTapCallback = OnEventTap;

    static readonly Lock RegistryLock = new();
    static readonly Dictionary<nint, MacOsGlobalHotkeyBackend> ActiveRegistrations = new();
    static nint nextRegistrationToken;

    readonly Lock lifecycleLock = new();
    IntPtr hotKeyRef;
    IntPtr eventHandlerRef;
    GCHandle carbonSelfHandle;
    nint carbonToken;

    IntPtr eventTapPort;
    IntPtr runLoopSource;
    IntPtr commonModesRef;
    GCHandle eventTapSelfHandle;
    nint eventTapToken;
    ulong targetModifierFlags;
    bool modifierChordArmed;
    bool modifierChordCancelled;

    int disposedFlag;

    public event Action? HotkeyPressed;

    bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    public bool IsRegistered
    {
        get
        {
            lock (lifecycleLock)
                return hotKeyRef != IntPtr.Zero || eventTapPort != IntPtr.Zero;
        }
    }

    public bool Register(GlobalHotkeyBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!OperatingSystem.IsMacOS())
            return false;

        if (!TryMapVirtualKeyToMacKeyCode(binding.VirtualKey, out var keyCode))
            return false;

        var carbonMods = MapModifiersToCarbonFlags(binding.Modifiers);
        if (carbonMods == 0)
            return false;

        lock (lifecycleLock)
        {
            if (IsDisposed)
                return false;

            UnregisterCore();

            var target = Native.GetApplicationEventTarget();
            if (target == IntPtr.Zero)
                return false;

            carbonSelfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            carbonToken = RegisterToken(this);
            var specs = new[]
            {
                new EventTypeSpec { EventClass = EventClassKeyboard, EventKind = EventHotKeyPressed },
            };

            var handlerStatus = Native.InstallEventHandler(
                target,
                Marshal.GetFunctionPointerForDelegate(CarbonCallback),
                (nuint)specs.Length,
                specs,
                carbonToken,
                out eventHandlerRef);

            if (handlerStatus != NoErr || eventHandlerRef == IntPtr.Zero)
            {
                CleanupCarbonCore();
                return false;
            }

            var hotKeyId = new EventHotKeyID { Signature = HotkeySignature, Id = HotkeyId };
            var registerStatus = Native.RegisterEventHotKey(keyCode, carbonMods, hotKeyId, target, 0, out hotKeyRef);
            if (registerStatus != NoErr || hotKeyRef == IntPtr.Zero)
            {
                CleanupCarbonCore();
                return false;
            }

            return true;
        }
    }

    public bool RegisterModifierOnly(HotkeyModifiers modifiers, IMacOsPermissionService? permissions = null)
    {
        if (!OperatingSystem.IsMacOS() || modifiers == HotkeyModifiers.None)
            return false;

        var granted = permissions is not null
            ? permissions.Check(MacOsPermissionKind.InputMonitoring).State == MacOsPermissionState.Granted
            : MacOsInterop.IsInputMonitoringGrantedSafe();
        if (!granted)
            return false;

        var mask = MapModifiersToCGFlags(modifiers);
        if (mask == 0)
            return false;

        lock (lifecycleLock)
        {
            if (IsDisposed)
                return false;

            UnregisterCore();

            commonModesRef = MacOsInterop.ReadExportedCFTypeRef(MacOsInterop.CoreFoundationHandle, "kCFRunLoopCommonModes");
            if (commonModesRef == IntPtr.Zero)
                return false;

            targetModifierFlags = mask;
            modifierChordArmed = false;
            modifierChordCancelled = false;
            eventTapSelfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            eventTapToken = RegisterToken(this);

            eventTapPort = Native.CGEventTapCreate(
                CGSessionEventTap,
                CGHeadInsertEventTap,
                CGEventTapOptionListenOnly,
                CGEventMaskFlagsChanged | CGEventMaskKeyDown,
                Marshal.GetFunctionPointerForDelegate(EventTapCallback),
                eventTapToken);

            if (eventTapPort == IntPtr.Zero)
            {
                CleanupEventTapCore();
                return false;
            }

            runLoopSource = Native.CFMachPortCreateRunLoopSource(IntPtr.Zero, eventTapPort, 0);
            if (runLoopSource == IntPtr.Zero)
            {
                CleanupEventTapCore();
                return false;
            }

            var mainLoop = Native.CFRunLoopGetMain();
            if (mainLoop == IntPtr.Zero)
            {
                CleanupEventTapCore();
                return false;
            }

            Native.CFRunLoopAddSource(mainLoop, runLoopSource, commonModesRef);
            Native.CGEventTapEnable(eventTapPort, true);
            return true;
        }
    }

    public void Unregister()
    {
        lock (lifecycleLock)
            UnregisterCore();
    }

    void UnregisterCore()
    {
        CleanupCarbonCore();
        CleanupEventTapCore();
    }

    void CleanupCarbonCore()
    {
        UnregisterToken(ref carbonToken);

        if (OperatingSystem.IsMacOS())
        {
            if (hotKeyRef != IntPtr.Zero)
            {
                try { _ = Native.UnregisterEventHotKey(hotKeyRef); } catch (Exception) { }
                hotKeyRef = IntPtr.Zero;
            }
            if (eventHandlerRef != IntPtr.Zero)
            {
                try { _ = Native.RemoveEventHandler(eventHandlerRef); } catch (Exception) { }
                eventHandlerRef = IntPtr.Zero;
            }
        }

        if (carbonSelfHandle.IsAllocated)
            carbonSelfHandle.Free();
    }

    void CleanupEventTapCore()
    {
        UnregisterToken(ref eventTapToken);

        if (OperatingSystem.IsMacOS())
        {
            if (eventTapPort != IntPtr.Zero)
            {
                try { Native.CGEventTapEnable(eventTapPort, false); } catch (Exception) { }
            }
            if (runLoopSource != IntPtr.Zero)
            {
                try
                {
                    var mainLoop = Native.CFRunLoopGetMain();
                    if (mainLoop != IntPtr.Zero && commonModesRef != IntPtr.Zero)
                        Native.CFRunLoopRemoveSource(mainLoop, runLoopSource, commonModesRef);
                }
                catch (Exception) { }
            }
            if (eventTapPort != IntPtr.Zero)
            {
                try { Native.CFMachPortInvalidate(eventTapPort); } catch (Exception) { }
            }
            if (runLoopSource != IntPtr.Zero)
            {
                MacOsInterop.CFRelease(runLoopSource);
                runLoopSource = IntPtr.Zero;
            }
            if (eventTapPort != IntPtr.Zero)
            {
                MacOsInterop.CFRelease(eventTapPort);
                eventTapPort = IntPtr.Zero;
            }
        }

        targetModifierFlags = 0;
        modifierChordArmed = false;
        modifierChordCancelled = false;
        if (eventTapSelfHandle.IsAllocated)
            eventTapSelfHandle.Free();
    }

    static nint RegisterToken(MacOsGlobalHotkeyBackend backend)
    {
        lock (RegistryLock)
        {
            var token = ++nextRegistrationToken;
            if (token == 0)
                token = ++nextRegistrationToken;
            ActiveRegistrations[token] = backend;
            return token;
        }
    }

    static void UnregisterToken(ref nint token)
    {
        if (token == 0)
            return;

        lock (RegistryLock)
            ActiveRegistrations.Remove(token);
        token = 0;
    }

    static MacOsGlobalHotkeyBackend? TryLookupBackend(IntPtr tokenPtr)
    {
        if (tokenPtr == IntPtr.Zero)
            return null;

        lock (RegistryLock)
            return ActiveRegistrations.TryGetValue(tokenPtr, out var backend) ? backend : null;
    }

    static int OnCarbonEvent(IntPtr nextHandler, IntPtr theEvent, IntPtr userData)
    {
        try
        {
            if (theEvent == IntPtr.Zero)
                return EventNotHandledErr;

            var backend = TryLookupBackend(userData);
            if (backend is null || backend.IsDisposed)
                return EventNotHandledErr;

            lock (backend.lifecycleLock)
            {
                if (backend.IsDisposed || backend.carbonToken != userData)
                    return EventNotHandledErr;

                var err = Native.GetEventParameter(
                    theEvent,
                    EventParamDirectObject,
                    TypeEventHotKeyId,
                    IntPtr.Zero,
                    (nuint)Marshal.SizeOf<EventHotKeyID>(),
                    IntPtr.Zero,
                    out var id);

                if (err != NoErr || id.Signature != HotkeySignature || id.Id != HotkeyId)
                    return EventNotHandledErr;
            }

            Dispatcher.UIThread.Post(backend.RaiseHotkeyPressed);
            return NoErr;
        }
        catch (Exception)
        {
            return EventNotHandledErr;
        }
    }

    static IntPtr OnEventTap(IntPtr proxy, uint type, IntPtr @event, IntPtr userInfo)
    {
        try
        {
            var backend = TryLookupBackend(userInfo);
            if (backend is null || backend.IsDisposed)
                return @event;

            var shouldRaise = false;
            lock (backend.lifecycleLock)
            {
                if (backend.IsDisposed || backend.eventTapToken != userInfo)
                    return @event;

                if (type == CGEventTapDisabledByTimeout || type == CGEventTapDisabledByUserInput)
                {
                    if (backend.eventTapPort != IntPtr.Zero)
                        Native.CGEventTapEnable(backend.eventTapPort, true);
                    return @event;
                }

                if (@event != IntPtr.Zero && (type == CGEventKeyDown || type == CGEventFlagsChanged))
                {
                    var flags = Native.CGEventGetFlags(@event);
                    shouldRaise = backend.ProcessModifierEvent(type, flags);
                }
            }

            if (shouldRaise)
                Dispatcher.UIThread.Post(backend.RaiseHotkeyPressed);
        }
        catch (Exception)
        {
            // Never let managed exceptions escape a native CGEventTap callback.
        }

        return @event;
    }

    internal void SetTargetModifierFlagsForTest(HotkeyModifiers modifiers)
    {
        targetModifierFlags = MapModifiersToCGFlags(modifiers);
        modifierChordArmed = false;
        modifierChordCancelled = false;
    }

    internal bool ProcessModifierEvent(uint eventType, ulong rawFlags)
    {
        if (targetModifierFlags == 0)
            return false;

        var flags = rawFlags & RelevantModifierMask;
        if (eventType == CGEventKeyDown)
        {
            modifierChordArmed = false;
            if (flags != 0)
                modifierChordCancelled = true;
            return false;
        }

        if (eventType != CGEventFlagsChanged)
            return false;

        if (flags == targetModifierFlags)
        {
            if (!modifierChordCancelled)
                modifierChordArmed = true;
            return false;
        }

        if (flags == 0)
        {
            var shouldRaise = modifierChordArmed && !modifierChordCancelled;
            modifierChordArmed = false;
            modifierChordCancelled = false;
            return shouldRaise;
        }

        if ((flags & ~targetModifierFlags) != 0)
        {
            modifierChordArmed = false;
            modifierChordCancelled = true;
        }

        return false;
    }

    void RaiseHotkeyPressed()
    {
        if (!IsDisposed)
            HotkeyPressed?.Invoke();
    }

    internal static uint MapModifiersToCarbonFlags(HotkeyModifiers modifiers)
    {
        uint flags = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Control)) flags |= CarbonControlKey;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) flags |= CarbonOptionKey;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) flags |= CarbonShiftKey;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) flags |= CarbonCmdKey;
        return flags;
    }

    internal static ulong MapModifiersToCGFlags(HotkeyModifiers modifiers)
    {
        ulong flags = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Control)) flags |= CGEventFlagMaskControl;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) flags |= CGEventFlagMaskAlternate;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) flags |= CGEventFlagMaskShift;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) flags |= CGEventFlagMaskCommand;
        return flags;
    }

    internal static bool TryMapVirtualKeyToMacKeyCode(uint virtualKey, out uint macKeyCode)
    {
        switch (virtualKey)
        {
            case 'A': macKeyCode = 0x00; return true;
            case 'S': macKeyCode = 0x01; return true;
            case 'D': macKeyCode = 0x02; return true;
            case 'F': macKeyCode = 0x03; return true;
            case 'H': macKeyCode = 0x04; return true;
            case 'G': macKeyCode = 0x05; return true;
            case 'Z': macKeyCode = 0x06; return true;
            case 'X': macKeyCode = 0x07; return true;
            case 'C': macKeyCode = 0x08; return true;
            case 'V': macKeyCode = 0x09; return true;
            case 'B': macKeyCode = 0x0B; return true;
            case 'Q': macKeyCode = 0x0C; return true;
            case 'W': macKeyCode = 0x0D; return true;
            case 'E': macKeyCode = 0x0E; return true;
            case 'R': macKeyCode = 0x0F; return true;
            case 'Y': macKeyCode = 0x10; return true;
            case 'T': macKeyCode = 0x11; return true;
            case 'O': macKeyCode = 0x1F; return true;
            case 'U': macKeyCode = 0x20; return true;
            case 'I': macKeyCode = 0x22; return true;
            case 'P': macKeyCode = 0x23; return true;
            case 'L': macKeyCode = 0x25; return true;
            case 'J': macKeyCode = 0x26; return true;
            case 'K': macKeyCode = 0x28; return true;
            case 'N': macKeyCode = 0x2D; return true;
            case 'M': macKeyCode = 0x2E; return true;

            case '1': macKeyCode = 0x12; return true;
            case '2': macKeyCode = 0x13; return true;
            case '3': macKeyCode = 0x14; return true;
            case '4': macKeyCode = 0x15; return true;
            case '6': macKeyCode = 0x16; return true;
            case '5': macKeyCode = 0x17; return true;
            case '9': macKeyCode = 0x19; return true;
            case '7': macKeyCode = 0x1A; return true;
            case '8': macKeyCode = 0x1C; return true;
            case '0': macKeyCode = 0x1D; return true;

            case 0x20: macKeyCode = 0x31; return true; // Space
            case 0x0D: macKeyCode = 0x24; return true; // Enter / Return
            case 0x09: macKeyCode = 0x30; return true; // Tab
            case 0x2D: macKeyCode = 0x72; return true; // Insert / Help
            case 0x2E: macKeyCode = 0x75; return true; // Forward Delete
            case 0x24: macKeyCode = 0x73; return true; // Home
            case 0x23: macKeyCode = 0x77; return true; // End
            case 0x21: macKeyCode = 0x74; return true; // PageUp
            case 0x22: macKeyCode = 0x79; return true; // PageDown
            case 0x25: macKeyCode = 0x7B; return true; // Left
            case 0x27: macKeyCode = 0x7C; return true; // Right
            case 0x28: macKeyCode = 0x7D; return true; // Down
            case 0x26: macKeyCode = 0x7E; return true; // Up

            case 0xBA: macKeyCode = 0x29; return true; // ;
            case 0xBB: macKeyCode = 0x18; return true; // =
            case 0xBC: macKeyCode = 0x2B; return true; // ,
            case 0xBD: macKeyCode = 0x1B; return true; // -
            case 0xBE: macKeyCode = 0x2F; return true; // .
            case 0xBF: macKeyCode = 0x2C; return true; // /
            case 0xC0: macKeyCode = 0x32; return true; // `

            case 0x70: macKeyCode = 0x7A; return true; // F1
            case 0x71: macKeyCode = 0x78; return true; // F2
            case 0x72: macKeyCode = 0x63; return true; // F3
            case 0x73: macKeyCode = 0x76; return true; // F4
            case 0x74: macKeyCode = 0x60; return true; // F5
            case 0x75: macKeyCode = 0x61; return true; // F6
            case 0x76: macKeyCode = 0x62; return true; // F7
            case 0x77: macKeyCode = 0x64; return true; // F8
            case 0x78: macKeyCode = 0x65; return true; // F9
            case 0x79: macKeyCode = 0x6D; return true; // F10
            case 0x7A: macKeyCode = 0x67; return true; // F11
            case 0x7B: macKeyCode = 0x6F; return true; // F12
            case 0x7C: macKeyCode = 0x69; return true; // F13
            case 0x7D: macKeyCode = 0x6B; return true; // F14
            case 0x7E: macKeyCode = 0x71; return true; // F15
            case 0x7F: macKeyCode = 0x6A; return true; // F16
            case 0x80: macKeyCode = 0x40; return true; // F17
            case 0x81: macKeyCode = 0x4F; return true; // F18
            case 0x82: macKeyCode = 0x50; return true; // F19
            case 0x83: macKeyCode = 0x5A; return true; // F20

            default:
                macKeyCode = 0;
                return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
            return;

        lock (lifecycleLock)
            UnregisterCore();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EventTypeSpec
    {
        public uint EventClass;
        public uint EventKind;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EventHotKeyID
    {
        public uint Signature;
        public uint Id;
    }

    static class Native
    {
        [DllImport(CarbonPath)]
        public static extern IntPtr GetApplicationEventTarget();

        [DllImport(CarbonPath)]
        public static extern int InstallEventHandler(
            IntPtr inTarget,
            IntPtr inHandler,
            nuint inNumTypes,
            [In] EventTypeSpec[] inList,
            IntPtr inUserData,
            out IntPtr outRef);

        [DllImport(CarbonPath)]
        public static extern int RemoveEventHandler(IntPtr inHandlerRef);

        [DllImport(CarbonPath)]
        public static extern int RegisterEventHotKey(
            uint inHotKeyCode,
            uint inHotKeyModifiers,
            EventHotKeyID inHotKeyID,
            IntPtr inTarget,
            uint inOptions,
            out IntPtr outRef);

        [DllImport(CarbonPath)]
        public static extern int UnregisterEventHotKey(IntPtr inHotKey);

        [DllImport(CarbonPath)]
        public static extern int GetEventParameter(
            IntPtr inEvent,
            uint inName,
            uint inDesiredType,
            IntPtr outActualType,
            nuint inBufferSize,
            IntPtr outActualSize,
            out EventHotKeyID outData);

        [DllImport(CoreGraphicsPath)]
        public static extern IntPtr CGEventTapCreate(
            uint tap,
            uint place,
            uint options,
            ulong eventsOfInterest,
            IntPtr callback,
            IntPtr userInfo);

        [DllImport(CoreGraphicsPath)]
        public static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);

        [DllImport(CoreGraphicsPath)]
        public static extern ulong CGEventGetFlags(IntPtr @event);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);

        [DllImport(CoreFoundationPath)]
        public static extern void CFMachPortInvalidate(IntPtr port);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFRunLoopGetMain();

        [DllImport(CoreFoundationPath)]
        public static extern void CFRunLoopAddSource(IntPtr rl, IntPtr source, IntPtr mode);

        [DllImport(CoreFoundationPath)]
        public static extern void CFRunLoopRemoveSource(IntPtr rl, IntPtr source, IntPtr mode);
    }
}
