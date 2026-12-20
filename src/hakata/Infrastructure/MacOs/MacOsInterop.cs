using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hakata.Infrastructure;

/// <summary>
/// Safe, lazy-loaded macOS native bindings against Apple system frameworks
/// (libobjc, CoreFoundation, ApplicationServices, CoreGraphics, AVFoundation, Security, AppKit, libSystem).
/// All entry points return safe defaults on non-macOS hosts without invoking native libraries.
/// </summary>
internal static class MacOsInterop
{
    const string LibObjC = "/usr/lib/libobjc.A.dylib";
    const string LibSystem = "/usr/lib/libSystem.B.dylib";
    const string LibBlocks = "/usr/lib/system/libsystem_blocks.dylib";
    const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string ApplicationServicesPath = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    const string CoreGraphicsPath = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    const string AVFoundationPath = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";
    const string SecurityPath = "/System/Library/Frameworks/Security.framework/Security";
    const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";

    const uint CfStringEncodingUtf8 = 0x08000100;
    const nuint NsApplicationActivateIgnoringOtherApps = 1 << 1;
    const int BlockIsGlobalFlag = 1 << 28;

    static readonly Lock InitLock = new();
    static bool frameworksInitialized;
    static IntPtr coreFoundationHandle;
    static IntPtr applicationServicesHandle;
    static IntPtr securityHandle;
    static IntPtr libSystemHandle;
    static IntPtr libBlocksHandle;

    static readonly Lock MicAccessLock = new();
    static TaskCompletionSource<bool>? pendingMicAccessTcs;
    static IntPtr micGlobalBlockPtr;
    static readonly MicAccessCompletionDelegate MicAccessCallback = OnMicAccessCompleted;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void MicAccessCompletionDelegate(IntPtr block, byte granted);

    public readonly ref struct AutoreleasePoolScope
    {
        readonly IntPtr pool;

        internal AutoreleasePoolScope(IntPtr pool)
        {
            this.pool = pool;
        }

        public void Dispose()
        {
            if (pool != IntPtr.Zero && OperatingSystem.IsMacOS())
                Native.objc_autoreleasePoolPop(pool);
        }
    }

    public static AutoreleasePoolScope AutoreleasePool() =>
        OperatingSystem.IsMacOS()
            ? new AutoreleasePoolScope(Native.objc_autoreleasePoolPush())
            : default;

    // ---- Symbol & Framework Resolution ----

    static void EnsureFrameworksLoaded()
    {
        if (!OperatingSystem.IsMacOS() || Volatile.Read(ref frameworksInitialized))
            return;

        lock (InitLock)
        {
            if (frameworksInitialized)
                return;

            NativeLibrary.TryLoad(CoreFoundationPath, out coreFoundationHandle);
            NativeLibrary.TryLoad(ApplicationServicesPath, out applicationServicesHandle);
            NativeLibrary.TryLoad(SecurityPath, out securityHandle);
            NativeLibrary.TryLoad(LibSystem, out libSystemHandle);
            NativeLibrary.TryLoad(LibBlocks, out libBlocksHandle);
            NativeLibrary.TryLoad(AppKitPath, out _);
            NativeLibrary.TryLoad(AVFoundationPath, out _);
            Volatile.Write(ref frameworksInitialized, true);
        }
    }

    internal static IntPtr CoreFoundationHandle
    {
        get { EnsureFrameworksLoaded(); return coreFoundationHandle; }
    }

    internal static IntPtr ApplicationServicesHandle
    {
        get { EnsureFrameworksLoaded(); return applicationServicesHandle; }
    }

    internal static IntPtr SecurityHandle
    {
        get { EnsureFrameworksLoaded(); return securityHandle; }
    }

    internal static IntPtr ReadExportedCFTypeRef(IntPtr libraryHandle, string symbolName)
    {
        if (!OperatingSystem.IsMacOS() || libraryHandle == IntPtr.Zero)
            return IntPtr.Zero;

        return NativeLibrary.TryGetExport(libraryHandle, symbolName, out var address) && address != IntPtr.Zero
            ? Marshal.ReadIntPtr(address)
            : IntPtr.Zero;
    }

    internal static IntPtr GetExportAddress(IntPtr libraryHandle, string symbolName)
    {
        if (!OperatingSystem.IsMacOS() || libraryHandle == IntPtr.Zero)
            return IntPtr.Zero;

        return NativeLibrary.TryGetExport(libraryHandle, symbolName, out var address)
            ? address
            : IntPtr.Zero;
    }

    internal static IntPtr KCFAllocatorDefault => ReadExportedCFTypeRef(CoreFoundationHandle, "kCFAllocatorDefault");
    internal static IntPtr KCFBooleanTrue => ReadExportedCFTypeRef(CoreFoundationHandle, "kCFBooleanTrue");
    internal static IntPtr KCFBooleanFalse => ReadExportedCFTypeRef(CoreFoundationHandle, "kCFBooleanFalse");
    internal static IntPtr KCFTypeDictionaryKeyCallBacks => GetExportAddress(CoreFoundationHandle, "kCFTypeDictionaryKeyCallBacks");
    internal static IntPtr KCFTypeDictionaryValueCallBacks => GetExportAddress(CoreFoundationHandle, "kCFTypeDictionaryValueCallBacks");

    // ---- Objective-C Runtime Helpers ----

    internal static IntPtr GetClass(string name) =>
        OperatingSystem.IsMacOS() ? Native.objc_getClass(name) : IntPtr.Zero;

    internal static IntPtr RegisterSelector(string name) =>
        OperatingSystem.IsMacOS() ? Native.sel_registerName(name) : IntPtr.Zero;

    internal static IntPtr MsgSendIntPtr(IntPtr receiver, IntPtr selector) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_IntPtr(receiver, selector)
            : IntPtr.Zero;

    internal static IntPtr MsgSendIntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_IntPtr_1(receiver, selector, arg1)
            : IntPtr.Zero;

    internal static IntPtr MsgSendIntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_IntPtr_2(receiver, selector, arg1, arg2)
            : IntPtr.Zero;

    internal static IntPtr MsgSendIntPtr(IntPtr receiver, IntPtr selector, int arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_IntPtr_int(receiver, selector, arg1)
            : IntPtr.Zero;

    internal static IntPtr MsgSendIntPtr(IntPtr receiver, IntPtr selector, nuint arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_IntPtr_nuint(receiver, selector, arg1)
            : IntPtr.Zero;

    internal static bool MsgSendBool(IntPtr receiver, IntPtr selector) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero &&
        Native.objc_msgSend_byte(receiver, selector) != 0;

    internal static bool MsgSendBool(IntPtr receiver, IntPtr selector, IntPtr arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero &&
        Native.objc_msgSend_byte_1(receiver, selector, arg1) != 0;

    internal static bool MsgSendBool(IntPtr receiver, IntPtr selector, nuint arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero &&
        Native.objc_msgSend_byte_nuint(receiver, selector, arg1) != 0;

    internal static void MsgSendVoid(IntPtr receiver, IntPtr selector)
    {
        if (OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero)
            Native.objc_msgSend_void(receiver, selector);
    }

    internal static void MsgSendVoid(IntPtr receiver, IntPtr selector, bool arg1)
    {
        if (OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero)
            Native.objc_msgSend_void_byte(receiver, selector, arg1 ? (byte)1 : (byte)0);
    }

    internal static void MsgSendVoid(IntPtr receiver, IntPtr selector, IntPtr arg1)
    {
        if (OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero)
            Native.objc_msgSend_void_IntPtr(receiver, selector, arg1);
    }

    internal static void MsgSendVoid(IntPtr receiver, IntPtr selector, nuint arg1)
    {
        if (OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero)
            Native.objc_msgSend_void_nuint(receiver, selector, arg1);
    }

    internal static nint MsgSendNInt(IntPtr receiver, IntPtr selector) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_nint(receiver, selector)
            : 0;

    internal static nint MsgSendNInt(IntPtr receiver, IntPtr selector, IntPtr arg1) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_nint_1(receiver, selector, arg1)
            : 0;

    internal static int MsgSendInt(IntPtr receiver, IntPtr selector) =>
        OperatingSystem.IsMacOS() && receiver != IntPtr.Zero && selector != IntPtr.Zero
            ? Native.objc_msgSend_int(receiver, selector)
            : 0;

    // ---- CoreFoundation / NSString Helpers ----

    internal static IntPtr CreateCFString(string value)
    {
        if (!OperatingSystem.IsMacOS() || value is null)
            return IntPtr.Zero;

        var bytes = Encoding.UTF8.GetBytes(value);
        return Native.CFStringCreateWithBytes(
            KCFAllocatorDefault,
            bytes,
            bytes.Length,
            CfStringEncodingUtf8,
            0);
    }

    internal static string? CFStringToManaged(IntPtr cfString)
    {
        if (!OperatingSystem.IsMacOS() || cfString == IntPtr.Zero)
            return null;

        var length = Native.CFStringGetLength(cfString);
        if (length == 0)
            return string.Empty;

        var maxBytes = Native.CFStringGetMaximumSizeForEncoding(length, CfStringEncodingUtf8) + 1;
        if (maxBytes <= 0 || maxBytes > 16 * 1024 * 1024)
            return null;

        var buffer = new byte[(int)maxBytes];
        if (Native.CFStringGetCString(cfString, buffer, maxBytes, CfStringEncodingUtf8) == 0)
            return null;

        var nul = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, nul >= 0 ? nul : buffer.Length);
    }

    internal static IntPtr CreateCFData(byte[] data)
    {
        if (!OperatingSystem.IsMacOS() || data is null)
            return IntPtr.Zero;

        return Native.CFDataCreate(KCFAllocatorDefault, data, data.Length);
    }

    internal static byte[]? CFDataToArray(IntPtr cfData)
    {
        if (!OperatingSystem.IsMacOS() || cfData == IntPtr.Zero)
            return null;

        if (Native.CFGetTypeID(cfData) != Native.CFDataGetTypeID())
            return null;

        var len = Native.CFDataGetLength(cfData);
        if (len < 0 || len > int.MaxValue)
            return null;
        if (len == 0)
            return [];

        var ptr = Native.CFDataGetBytePtr(cfData);
        if (ptr == IntPtr.Zero)
            return null;

        var bytes = new byte[(int)len];
        Marshal.Copy(ptr, bytes, 0, (int)len);
        return bytes;
    }

    internal static IntPtr CreateCFDictionary(IntPtr[] keys, IntPtr[] values)
    {
        if (!OperatingSystem.IsMacOS() || keys.Length != values.Length)
            return IntPtr.Zero;

        return Native.CFDictionaryCreate(
            KCFAllocatorDefault,
            keys,
            values,
            keys.Length,
            KCFTypeDictionaryKeyCallBacks,
            KCFTypeDictionaryValueCallBacks);
    }

    internal static void CFRelease(IntPtr cf)
    {
        if (OperatingSystem.IsMacOS() && cf != IntPtr.Zero)
            Native.CFRelease(cf);
    }

    internal static void CFRetain(IntPtr cf)
    {
        if (OperatingSystem.IsMacOS() && cf != IntPtr.Zero)
            Native.CFRetain(cf);
    }

    // ---- Accessibility, Input Monitoring, Cursor & Process Helpers ----

    public static bool IsAccessibilityTrustedSafe()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            return Native.AXIsProcessTrusted() != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool PromptAccessibilityTrustSafe()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            var optionKey = ReadExportedCFTypeRef(ApplicationServicesHandle, "kAXTrustedCheckOptionPrompt");
            var boolTrue = KCFBooleanTrue;
            if (optionKey == IntPtr.Zero || boolTrue == IntPtr.Zero)
                return Native.AXIsProcessTrusted() != 0;

            var dict = CreateCFDictionary([optionKey], [boolTrue]);
            if (dict == IntPtr.Zero)
                return Native.AXIsProcessTrusted() != 0;

            try
            {
                return Native.AXIsProcessTrustedWithOptions(dict) != 0;
            }
            finally
            {
                CFRelease(dict);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsInputMonitoringGrantedSafe()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            return Native.CGPreflightListenEventAccess() != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool RequestInputMonitoringAccessSafe()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            return Native.CGRequestListenEventAccess() != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static (double X, double Y)? GetCursorPositionDip()
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        try
        {
            var ev = Native.CGEventCreate(IntPtr.Zero);
            if (ev == IntPtr.Zero)
                return null;

            try
            {
                var pt = Native.CGEventGetLocation(ev);
                return (pt.X, pt.Y);
            }
            finally
            {
                CFRelease(ev);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static int GetFrontmostProcessId()
    {
        if (!OperatingSystem.IsMacOS())
            return 0;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var workspaceClass = GetClass("NSWorkspace");
            var workspace = MsgSendIntPtr(workspaceClass, RegisterSelector("sharedWorkspace"));
            var frontApp = MsgSendIntPtr(workspace, RegisterSelector("frontmostApplication"));
            if (frontApp == IntPtr.Zero)
                return 0;

            return MsgSendInt(frontApp, RegisterSelector("processIdentifier"));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static string? GetProcessAppName(uint pid)
    {
        if (!OperatingSystem.IsMacOS() || pid == 0)
            return null;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var runningAppClass = GetClass("NSRunningApplication");
            var app = MsgSendIntPtr(
                runningAppClass,
                RegisterSelector("runningApplicationWithProcessIdentifier:"),
                unchecked((int)pid));
            if (app == IntPtr.Zero)
                return null;

            var namePtr = MsgSendIntPtr(app, RegisterSelector("localizedName"));
            var name = CFStringToManaged(namePtr);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsCurrentApplicationActive()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var runningAppClass = GetClass("NSRunningApplication");
            var currentApp = MsgSendIntPtr(runningAppClass, RegisterSelector("currentApplication"));
            return MsgSendBool(currentApp, RegisterSelector("isActive"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool ActivateCurrentApp()
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var runningAppClass = GetClass("NSRunningApplication");
            var currentApp = MsgSendIntPtr(runningAppClass, RegisterSelector("currentApplication"));
            return MsgSendBool(currentApp, RegisterSelector("activateWithOptions:"), NsApplicationActivateIgnoringOtherApps);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool ActivateProcess(uint pid)
    {
        if (!OperatingSystem.IsMacOS() || pid == 0)
            return false;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var runningAppClass = GetClass("NSRunningApplication");
            var app = MsgSendIntPtr(
                runningAppClass,
                RegisterSelector("runningApplicationWithProcessIdentifier:"),
                unchecked((int)pid));
            if (app == IntPtr.Zero)
                return false;

            return MsgSendBool(app, RegisterSelector("activateWithOptions:"), NsApplicationActivateIgnoringOtherApps);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool OpenUrlWithWorkspace(string url)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(url))
            return false;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var cfUrlStr = CreateCFString(url);
            if (cfUrlStr == IntPtr.Zero)
                return false;

            try
            {
                var nsUrlClass = GetClass("NSURL");
                var nsUrl = MsgSendIntPtr(nsUrlClass, RegisterSelector("URLWithString:"), cfUrlStr);
                if (nsUrl == IntPtr.Zero)
                    return false;

                var workspaceClass = GetClass("NSWorkspace");
                var workspace = MsgSendIntPtr(workspaceClass, RegisterSelector("sharedWorkspace"));
                return MsgSendBool(workspace, RegisterSelector("openURL:"), nsUrl);
            }
            finally
            {
                CFRelease(cfUrlStr);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- NSBundle & AVFoundation ----

    internal static (string? BundleIdentifier, string? BundlePath, string? DisplayName, string? MicUsageDescription) ReadMainBundleInfo()
    {
        if (!OperatingSystem.IsMacOS())
            return default;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var bundleClass = GetClass("NSBundle");
            var mainBundle = MsgSendIntPtr(bundleClass, RegisterSelector("mainBundle"));
            if (mainBundle == IntPtr.Zero)
                return default;

            var idPtr = MsgSendIntPtr(mainBundle, RegisterSelector("bundleIdentifier"));
            var pathPtr = MsgSendIntPtr(mainBundle, RegisterSelector("bundlePath"));
            var bundleId = CFStringToManaged(idPtr);
            var bundlePath = CFStringToManaged(pathPtr);

            string? displayName = ReadInfoDictionaryString(mainBundle, "CFBundleDisplayName")
                ?? ReadInfoDictionaryString(mainBundle, "CFBundleName");
            string? micUsage = ReadInfoDictionaryString(mainBundle, "NSMicrophoneUsageDescription");

            return (bundleId, bundlePath, displayName, micUsage);
        }
        catch (Exception)
        {
            return default;
        }
    }

    static string? ReadInfoDictionaryString(IntPtr mainBundle, string key)
    {
        var keyRef = CreateCFString(key);
        if (keyRef == IntPtr.Zero)
            return null;

        try
        {
            var valPtr = MsgSendIntPtr(mainBundle, RegisterSelector("objectForInfoDictionaryKey:"), keyRef);
            if (valPtr == IntPtr.Zero || Native.CFGetTypeID(valPtr) != Native.CFStringGetTypeID())
                return null;
            return CFStringToManaged(valPtr);
        }
        finally
        {
            CFRelease(keyRef);
        }
    }

    public static int GetMicrophoneAuthorizationStatus()
    {
        if (!OperatingSystem.IsMacOS())
            return -1;

        try
        {
            EnsureFrameworksLoaded();
            using var pool = AutoreleasePool();
            var captureDeviceClass = GetClass("AVCaptureDevice");
            if (captureDeviceClass == IntPtr.Zero)
                return -1;

            var mediaType = CreateCFString("soun");
            if (mediaType == IntPtr.Zero)
                return -1;

            try
            {
                return (int)MsgSendNInt(captureDeviceClass, RegisterSelector("authorizationStatusForMediaType:"), mediaType);
            }
            finally
            {
                CFRelease(mediaType);
            }
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public static Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS())
            return Task.FromResult(false);

        if (ct.IsCancellationRequested)
            return Task.FromCanceled<bool>(ct);

        TaskCompletionSource<bool> tcs;
        bool shouldInvokeNative;
        lock (MicAccessLock)
        {
            if (pendingMicAccessTcs is { Task.IsCompleted: false } existing)
            {
                tcs = existing;
                shouldInvokeNative = false;
            }
            else
            {
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingMicAccessTcs = tcs;
                shouldInvokeNative = true;
            }
        }

        if (shouldInvokeNative)
        {
            try
            {
                EnsureFrameworksLoaded();
                var blockPtr = EnsureMicGlobalBlock();
                if (blockPtr == IntPtr.Zero)
                {
                    tcs.TrySetResult(false);
                }
                else
                {
                    using var pool = AutoreleasePool();
                    var captureDeviceClass = GetClass("AVCaptureDevice");
                    var mediaType = CreateCFString("soun");
                    if (captureDeviceClass == IntPtr.Zero || mediaType == IntPtr.Zero)
                    {
                        if (mediaType != IntPtr.Zero) CFRelease(mediaType);
                        tcs.TrySetResult(false);
                    }
                    else
                    {
                        try
                        {
                            Native.objc_msgSend_void_2(
                                captureDeviceClass,
                                RegisterSelector("requestAccessForMediaType:completionHandler:"),
                                mediaType,
                                blockPtr);
                        }
                        finally
                        {
                            CFRelease(mediaType);
                        }
                    }
                }
            }
            catch (Exception)
            {
                tcs.TrySetResult(false);
            }
        }

        return ct.CanBeCanceled ? tcs.Task.WaitAsync(ct) : tcs.Task;
    }

    static IntPtr EnsureMicGlobalBlock()
    {
        if (micGlobalBlockPtr != IntPtr.Zero)
            return micGlobalBlockPtr;

        var globalBlockClass = GetExportAddress(libSystemHandle, "_NSConcreteGlobalBlock");
        if (globalBlockClass == IntPtr.Zero)
            globalBlockClass = GetExportAddress(libBlocksHandle, "_NSConcreteGlobalBlock");
        if (globalBlockClass == IntPtr.Zero)
            return IntPtr.Zero;

        var descriptorSize = Marshal.SizeOf<BlockDescriptor>();
        var blockSize = Marshal.SizeOf<BlockLiteral>();

        var descriptorPtr = Marshal.AllocHGlobal(descriptorSize);
        Marshal.StructureToPtr(new BlockDescriptor
        {
            Reserved = 0,
            Size = (nuint)blockSize,
        }, descriptorPtr, fDeleteOld: false);

        var blockPtr = Marshal.AllocHGlobal(blockSize);
        Marshal.StructureToPtr(new BlockLiteral
        {
            Isa = globalBlockClass,
            Flags = BlockIsGlobalFlag,
            Reserved = 0,
            Invoke = Marshal.GetFunctionPointerForDelegate(MicAccessCallback),
            Descriptor = descriptorPtr,
        }, blockPtr, fDeleteOld: false);

        micGlobalBlockPtr = blockPtr;
        return micGlobalBlockPtr;
    }

    static void OnMicAccessCompleted(IntPtr block, byte granted)
    {
        TaskCompletionSource<bool>? tcs;
        lock (MicAccessLock)
        {
            tcs = pendingMicAccessTcs;
            pendingMicAccessTcs = null;
        }

        tcs?.TrySetResult(granted != 0);
    }

    // ---- Security.framework Wrappers ----

    internal static int SecItemCopyMatching(IntPtr query, out IntPtr result)
    {
        if (!OperatingSystem.IsMacOS())
        {
            result = IntPtr.Zero;
            return -25291;
        }

        EnsureFrameworksLoaded();
        return Native.SecItemCopyMatching(query, out result);
    }

    internal static int SecItemAdd(IntPtr attributes, out IntPtr result)
    {
        if (!OperatingSystem.IsMacOS())
        {
            result = IntPtr.Zero;
            return -25291;
        }

        EnsureFrameworksLoaded();
        return Native.SecItemAdd(attributes, out result);
    }

    // ---- POSIX / libSystem Helpers ----

    public static uint GetEffectiveUserId()
    {
        if (!OperatingSystem.IsMacOS())
            return 0;

        try
        {
            return Native.geteuid();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static bool TryGetPeerEffectiveUserId(IntPtr socketHandle, out uint euid)
    {
        euid = 0;
        if (!OperatingSystem.IsMacOS() || socketHandle == IntPtr.Zero)
            return false;

        try
        {
            return Native.getpeereid(socketHandle.ToInt32(), out euid, out _) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CGPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BlockLiteral
    {
        public IntPtr Isa;
        public int Flags;
        public int Reserved;
        public IntPtr Invoke;
        public IntPtr Descriptor;
    }

    static class Native
    {
        [DllImport(LibObjC)]
        public static extern IntPtr objc_getClass(string name);

        [DllImport(LibObjC)]
        public static extern IntPtr sel_registerName(string name);

        [DllImport(LibObjC)]
        public static extern IntPtr objc_autoreleasePoolPush();

        [DllImport(LibObjC)]
        public static extern void objc_autoreleasePoolPop(IntPtr pool);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern IntPtr objc_msgSend_IntPtr_1(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern IntPtr objc_msgSend_IntPtr_2(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern IntPtr objc_msgSend_IntPtr_int(IntPtr receiver, IntPtr selector, int arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern IntPtr objc_msgSend_IntPtr_nuint(IntPtr receiver, IntPtr selector, nuint arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern byte objc_msgSend_byte(IntPtr receiver, IntPtr selector);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern byte objc_msgSend_byte_1(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern byte objc_msgSend_byte_nuint(IntPtr receiver, IntPtr selector, nuint arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern void objc_msgSend_void_byte(IntPtr receiver, IntPtr selector, byte arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern void objc_msgSend_void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern void objc_msgSend_void_nuint(IntPtr receiver, IntPtr selector, nuint arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern void objc_msgSend_void_2(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint objc_msgSend_nint(IntPtr receiver, IntPtr selector);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern nint objc_msgSend_nint_1(IntPtr receiver, IntPtr selector, IntPtr arg1);

        [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
        public static extern int objc_msgSend_int(IntPtr receiver, IntPtr selector);

        [DllImport(CoreFoundationPath)]
        public static extern void CFRelease(IntPtr cf);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFRetain(IntPtr cf);

        [DllImport(CoreFoundationPath)]
        public static extern nuint CFGetTypeID(IntPtr cf);

        [DllImport(CoreFoundationPath)]
        public static extern nuint CFStringGetTypeID();

        [DllImport(CoreFoundationPath)]
        public static extern nuint CFDataGetTypeID();

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFStringCreateWithBytes(
            IntPtr alloc,
            byte[] bytes,
            nint numBytes,
            uint encoding,
            byte isExternalRepresentation);

        [DllImport(CoreFoundationPath)]
        public static extern nint CFStringGetLength(IntPtr theString);

        [DllImport(CoreFoundationPath)]
        public static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);

        [DllImport(CoreFoundationPath)]
        public static extern byte CFStringGetCString(IntPtr theString, byte[] buffer, nint bufferSize, uint encoding);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

        [DllImport(CoreFoundationPath)]
        public static extern nint CFDataGetLength(IntPtr theData);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFDataGetBytePtr(IntPtr theData);

        [DllImport(CoreFoundationPath)]
        public static extern IntPtr CFDictionaryCreate(
            IntPtr allocator,
            IntPtr[] keys,
            IntPtr[] values,
            nint numValues,
            IntPtr keyCallBacks,
            IntPtr valueCallBacks);

        [DllImport(ApplicationServicesPath)]
        public static extern byte AXIsProcessTrusted();

        [DllImport(ApplicationServicesPath)]
        public static extern byte AXIsProcessTrustedWithOptions(IntPtr options);

        [DllImport(CoreGraphicsPath)]
        public static extern byte CGPreflightListenEventAccess();

        [DllImport(CoreGraphicsPath)]
        public static extern byte CGRequestListenEventAccess();

        [DllImport(CoreGraphicsPath)]
        public static extern IntPtr CGEventCreate(IntPtr source);

        [DllImport(CoreGraphicsPath)]
        public static extern CGPoint CGEventGetLocation(IntPtr @event);

        [DllImport(SecurityPath)]
        public static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

        [DllImport(SecurityPath)]
        public static extern int SecItemAdd(IntPtr attributes, out IntPtr result);

        [DllImport(LibSystem)]
        public static extern uint geteuid();

        [DllImport(LibSystem)]
        public static extern int getpeereid(int fildes, out uint euid, out uint egid);
    }
}
