using System;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Platform;

namespace Hakata.Infrastructure;

public enum LinuxDisplayServer
{
    None,     // Not Linux
    Wayland,  // Native Wayland session active
    X11,      // X11 session active (no Wayland, or explicitly forced X11)
    Headless, // Linux without WAYLAND_DISPLAY or DISPLAY
}

public enum WaylandClipboardCapability
{
    NotApplicable,
    AvailableExtDataControl, // ext_data_control_manager_v1
    AvailableWlrDataControl, // zwlr_data_control_manager_v1
    UnsupportedByCompositor, // e.g. GNOME Mutter without data-control
    Disconnected,
}

public sealed record LinuxDesktopCapabilities(
    LinuxDisplayServer DisplayServer,
    bool IsNativeWayland,
    bool HasWaylandSocket,
    bool HasX11Display,
    bool GlobalShortcutsSupported,
    WaylandClipboardCapability BackgroundClipboard,
    bool CanCaptureSelection,
    bool CanMonitorDoubleCopy,
    bool CanSynthesizeInput,
    bool TrayWatcherAvailable)
{
    /// <summary>Optional GNOME Shell extension (integrations/gnome-shell-extension) currently answers on the session bus.</summary>
    public bool ShellExtensionAvailable { get; init; }
    public bool RemoteDesktopPortalAvailable { get; init; }

    public static LinuxDesktopCapabilities Current => LinuxSession.CurrentCapabilities;
}

/// <summary>Pure, testable Linux display-server detection and runtime desktop capability tracking.</summary>
public static class LinuxSession
{
    static readonly Lock SyncLock = new();
    static LinuxDesktopCapabilities current = CreateCapabilities();

    public static LinuxDesktopCapabilities CurrentCapabilities => Volatile.Read(ref current);

    public static bool IsNativeWayland => CurrentCapabilities.IsNativeWayland;

    public static bool IsX11 => CurrentCapabilities.DisplayServer == LinuxDisplayServer.X11;

    public static event Action<LinuxDesktopCapabilities>? CapabilitiesChanged;

    public static LinuxDisplayServer Detect(
        Func<bool>? isLinuxOverride = null,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? socketExists = null)
    {
        var isLinux = isLinuxOverride?.Invoke() ?? OperatingSystem.IsLinux();
        if (!isLinux)
            return LinuxDisplayServer.None;

        getEnv ??= Environment.GetEnvironmentVariable;

        var explicitDisplay = getEnv("HAKATA_DISPLAY_SERVER")?.Trim();
        if (string.Equals(explicitDisplay, "wayland", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.Wayland;
        if (string.Equals(explicitDisplay, "x11", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.X11;
        if (string.Equals(explicitDisplay, "headless", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.Headless;

        var avaloniaPlatform = getEnv("AVALONIA_PLATFORM")?.Trim();
        if (string.Equals(avaloniaPlatform, "wayland", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.Wayland;
        if (string.Equals(avaloniaPlatform, "x11", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.X11;

        var sessionType = getEnv("XDG_SESSION_TYPE")?.Trim();
        var waylandDisplay = getEnv("WAYLAND_DISPLAY")?.Trim();
        var x11Display = getEnv("DISPLAY")?.Trim();
        var runtimeDir = getEnv("XDG_RUNTIME_DIR")?.Trim();

        // Explicit X11 session opt-in with an active DISPLAY takes precedence over inherited Wayland vars.
        if (string.Equals(sessionType, "x11", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(x11Display))
        {
            return LinuxDisplayServer.X11;
        }

        // Wayland path: NEVER inspect or require DISPLAY (R2).
        if (!string.IsNullOrWhiteSpace(waylandDisplay))
        {
            if (socketExists is null)
                return LinuxDisplayServer.Wayland;

            var socketPath = BuildWaylandSocketPath(waylandDisplay, runtimeDir);
            if (socketExists(socketPath ?? waylandDisplay))
                return LinuxDisplayServer.Wayland;
        }
        else if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase) &&
                 !string.IsNullOrWhiteSpace(runtimeDir))
        {
            var defaultSocket = JoinPath(runtimeDir, "wayland-0");
            if ((socketExists ?? Path.Exists)(defaultSocket))
                return LinuxDisplayServer.Wayland;
        }

        if (!string.IsNullOrWhiteSpace(x11Display))
            return LinuxDisplayServer.X11;

        return LinuxDisplayServer.Headless;
    }

    public static bool ShouldUseWayland(
        Func<bool>? isLinuxOverride = null,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? socketExists = null) =>
        Detect(isLinuxOverride, getEnv, socketExists) == LinuxDisplayServer.Wayland;

    public static LinuxDisplayServer ResolveRuntimeDisplayServer(
        string? windowingPlatformAssemblyName,
        LinuxDisplayServer detected)
    {
        if (detected == LinuxDisplayServer.None)
            return LinuxDisplayServer.None;

        if (string.Equals(windowingPlatformAssemblyName, "Avalonia.Wayland", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.Wayland;

        if (string.Equals(windowingPlatformAssemblyName, "Avalonia.X11", StringComparison.OrdinalIgnoreCase))
            return LinuxDisplayServer.X11;

        return detected;
    }

    public static string? ResolveWaylandSocketPath(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? socketExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var waylandDisplay = getEnv("WAYLAND_DISPLAY")?.Trim();
        var runtimeDir = getEnv("XDG_RUNTIME_DIR")?.Trim();

        if (!string.IsNullOrWhiteSpace(waylandDisplay))
            return BuildWaylandSocketPath(waylandDisplay, runtimeDir);

        var sessionType = getEnv("XDG_SESSION_TYPE")?.Trim();
        if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(runtimeDir))
        {
            var candidate = JoinPath(runtimeDir, "wayland-0");
            if ((socketExists ?? Path.Exists)(candidate))
                return candidate;
        }

        return null;
    }

    public static LinuxDesktopCapabilities CreateCapabilities(
        Func<bool>? isLinuxOverride = null,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? socketExists = null)
    {
        var isLinux = isLinuxOverride?.Invoke() ?? OperatingSystem.IsLinux();
        if (!isLinux)
        {
            var isWindows = isLinuxOverride is null && OperatingSystem.IsWindows();
            var isMacOs = isLinuxOverride is null && OperatingSystem.IsMacOS();
            return new LinuxDesktopCapabilities(
                DisplayServer: LinuxDisplayServer.None,
                IsNativeWayland: false,
                HasWaylandSocket: false,
                HasX11Display: false,
                GlobalShortcutsSupported: isWindows || isMacOs,
                BackgroundClipboard: WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection: isWindows || isMacOs,
                CanMonitorDoubleCopy: isWindows || isMacOs,
                CanSynthesizeInput: isWindows || (isMacOs && MacOsInterop.IsAccessibilityTrustedSafe()),
                TrayWatcherAvailable: true);
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var detected = Detect(() => true, getEnv, socketExists);

        var waylandDisplay = getEnv("WAYLAND_DISPLAY")?.Trim();
        var runtimeDir = getEnv("XDG_RUNTIME_DIR")?.Trim();
        var x11Display = getEnv("DISPLAY")?.Trim();

        var hasX11Display = !string.IsNullOrWhiteSpace(x11Display);
        var hasWaylandSocket = ProbeWaylandSocket(waylandDisplay, runtimeDir, getEnv("XDG_SESSION_TYPE")?.Trim(), socketExists);

        return BuildCapabilities(detected, hasWaylandSocket, hasX11Display);
    }

    public static LinuxDesktopCapabilities UpdateCapabilities(
        Func<LinuxDesktopCapabilities, LinuxDesktopCapabilities> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        LinuxDesktopCapabilities updated;
        bool changed;
        lock (SyncLock)
        {
            var previous = current;
            updated = updater(previous);
            changed = !Equals(previous, updated);
            if (changed)
                Volatile.Write(ref current, updated);
        }

        if (changed)
        {
            Log.Debug($"desktop session: {updated}");
            CapabilitiesChanged?.Invoke(updated);
        }

        return updated;
    }

    public static LinuxDesktopCapabilities RefreshFromEnvironment(
        Func<bool>? isLinuxOverride = null,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? socketExists = null)
    {
        var fresh = CreateCapabilities(isLinuxOverride, getEnv, socketExists);
        return UpdateCapabilities(_ => fresh);
    }

    public static LinuxDesktopCapabilities RefreshRuntimeBackend(string? windowingPlatformAssemblyName = null)
    {
        var assemblyName = windowingPlatformAssemblyName ?? TryGetWindowingPlatformAssemblyName();
        return UpdateCapabilities(previous => ApplyRuntimeDisplayServer(previous, assemblyName));
    }

    public static LinuxDesktopCapabilities SetGlobalShortcutsSupported(bool supported) =>
        UpdateCapabilities(previous =>
        {
            if (previous.DisplayServer is LinuxDisplayServer.None or LinuxDisplayServer.Headless)
                return previous;
            return previous with { GlobalShortcutsSupported = supported };
        });

    public static LinuxDesktopCapabilities SetBackgroundClipboardCapability(WaylandClipboardCapability capability) =>
        UpdateCapabilities(previous =>
        {
            if (!previous.IsNativeWayland)
                return previous;

            var canUseDataControl = capability is WaylandClipboardCapability.AvailableExtDataControl
                or WaylandClipboardCapability.AvailableWlrDataControl;

            return previous with
            {
                BackgroundClipboard = capability,
                CanCaptureSelection = canUseDataControl || previous.ShellExtensionAvailable,
                CanMonitorDoubleCopy = canUseDataControl || previous.ShellExtensionAvailable,
            };
        });

    /// <summary>
    /// Native Wayland only: the GNOME Shell extension (selection text, SelectionChanged, synthesized paste)
    /// appeared or vanished. Data-control based capabilities are preserved.
    /// </summary>
    public static LinuxDesktopCapabilities SetShellExtensionAvailable(bool available) =>
        UpdateCapabilities(previous =>
        {
            if (!previous.IsNativeWayland)
                return previous;

            var canUseDataControl = previous.BackgroundClipboard is WaylandClipboardCapability.AvailableExtDataControl
                or WaylandClipboardCapability.AvailableWlrDataControl;

            return previous with
            {
                ShellExtensionAvailable = available,
                CanCaptureSelection = canUseDataControl || available,
                CanMonitorDoubleCopy = canUseDataControl || available,
                CanSynthesizeInput = available || previous.RemoteDesktopPortalAvailable,
            };
        });

    /// <summary>
    /// Native Wayland only: <c>org.freedesktop.portal.RemoteDesktop</c> is present, so Ctrl+V can be synthesized
    /// after a one-time permission prompt (KDE Plasma, wlroots, GNOME without the Shell extension).
    /// </summary>
    public static LinuxDesktopCapabilities SetRemoteDesktopPortalAvailable(bool available) =>
        UpdateCapabilities(previous =>
        {
            if (!previous.IsNativeWayland)
                return previous;

            return previous with
            {
                RemoteDesktopPortalAvailable = available,
                CanSynthesizeInput = available || previous.ShellExtensionAvailable,
            };
        });

    /// <summary>
    /// X11 only: the X libraries/extensions were found and the global hotkey grab, selection reads and XTest input
    /// are usable. Probed lazily by <see cref="Hakata.Services.GlobalHotkeyService"/>; stays all-false when unavailable.
    /// </summary>
    public static LinuxDesktopCapabilities SetX11InputCapabilities(
        bool globalShortcuts, bool selectionCapture, bool doubleCopy, bool synthesizeInput) =>
        UpdateCapabilities(previous =>
        {
            if (previous.DisplayServer != LinuxDisplayServer.X11 || previous.IsNativeWayland)
                return previous;

            return previous with
            {
                GlobalShortcutsSupported = globalShortcuts,
                CanCaptureSelection = selectionCapture,
                CanMonitorDoubleCopy = doubleCopy,
                CanSynthesizeInput = synthesizeInput,
            };
        });

    public static LinuxDesktopCapabilities SetTrayWatcherAvailable(bool available) =>
        UpdateCapabilities(previous => previous with { TrayWatcherAvailable = available });

    public static LinuxDesktopCapabilities SetMacOsAccessibilityTrusted(bool trusted) =>
        UpdateCapabilities(previous =>
        {
            if (previous.DisplayServer != LinuxDisplayServer.None)
                return previous;
            return previous with { CanSynthesizeInput = trusted };
        });

    static LinuxDesktopCapabilities ApplyRuntimeDisplayServer(
        LinuxDesktopCapabilities previous,
        string? windowingPlatformAssemblyName)
    {
        var resolved = ResolveRuntimeDisplayServer(windowingPlatformAssemblyName, previous.DisplayServer);
        if (resolved == previous.DisplayServer)
            return previous;

        return resolved switch
        {
            LinuxDisplayServer.Wayland => previous with
            {
                DisplayServer = LinuxDisplayServer.Wayland,
                IsNativeWayland = true,
                BackgroundClipboard = previous.BackgroundClipboard == WaylandClipboardCapability.NotApplicable
                    ? WaylandClipboardCapability.Disconnected
                    : previous.BackgroundClipboard,
                CanCaptureSelection = previous.ShellExtensionAvailable || previous.BackgroundClipboard is WaylandClipboardCapability.AvailableExtDataControl
                    or WaylandClipboardCapability.AvailableWlrDataControl,
                CanMonitorDoubleCopy = previous.ShellExtensionAvailable || previous.BackgroundClipboard is WaylandClipboardCapability.AvailableExtDataControl
                    or WaylandClipboardCapability.AvailableWlrDataControl,
                CanSynthesizeInput = previous.ShellExtensionAvailable || previous.RemoteDesktopPortalAvailable,
            },
            LinuxDisplayServer.X11 => previous with
            {
                DisplayServer = LinuxDisplayServer.X11,
                IsNativeWayland = false,
                GlobalShortcutsSupported = false,
                BackgroundClipboard = WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection = false,
                CanMonitorDoubleCopy = false,
                CanSynthesizeInput = false,
                ShellExtensionAvailable = false,
                RemoteDesktopPortalAvailable = false,
            },
            LinuxDisplayServer.Headless => previous with
            {
                DisplayServer = LinuxDisplayServer.Headless,
                IsNativeWayland = false,
                GlobalShortcutsSupported = false,
                BackgroundClipboard = WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection = false,
                CanMonitorDoubleCopy = false,
                CanSynthesizeInput = false,
                ShellExtensionAvailable = false,
                RemoteDesktopPortalAvailable = false,
                TrayWatcherAvailable = false,
            },
            _ => previous,
        };
    }

    static LinuxDesktopCapabilities BuildCapabilities(
        LinuxDisplayServer server,
        bool hasWaylandSocket,
        bool hasX11Display) =>
        server switch
        {
            LinuxDisplayServer.Wayland => new LinuxDesktopCapabilities(
                DisplayServer: LinuxDisplayServer.Wayland,
                IsNativeWayland: true,
                HasWaylandSocket: hasWaylandSocket,
                HasX11Display: hasX11Display,
                GlobalShortcutsSupported: false,
                BackgroundClipboard: WaylandClipboardCapability.Disconnected,
                CanCaptureSelection: false,
                CanMonitorDoubleCopy: false,
                CanSynthesizeInput: false,
                TrayWatcherAvailable: true),
            LinuxDisplayServer.X11 => new LinuxDesktopCapabilities(
                DisplayServer: LinuxDisplayServer.X11,
                IsNativeWayland: false,
                HasWaylandSocket: hasWaylandSocket,
                HasX11Display: hasX11Display,
                GlobalShortcutsSupported: false,
                BackgroundClipboard: WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection: false,
                CanMonitorDoubleCopy: false,
                CanSynthesizeInput: false,
                TrayWatcherAvailable: true),
            LinuxDisplayServer.Headless => new LinuxDesktopCapabilities(
                DisplayServer: LinuxDisplayServer.Headless,
                IsNativeWayland: false,
                HasWaylandSocket: hasWaylandSocket,
                HasX11Display: hasX11Display,
                GlobalShortcutsSupported: false,
                BackgroundClipboard: WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection: false,
                CanMonitorDoubleCopy: false,
                CanSynthesizeInput: false,
                TrayWatcherAvailable: false),
            _ => new LinuxDesktopCapabilities(
                DisplayServer: LinuxDisplayServer.None,
                IsNativeWayland: false,
                HasWaylandSocket: false,
                HasX11Display: false,
                GlobalShortcutsSupported: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
                BackgroundClipboard: WaylandClipboardCapability.NotApplicable,
                CanCaptureSelection: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
                CanMonitorDoubleCopy: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
                CanSynthesizeInput: OperatingSystem.IsWindows() || (OperatingSystem.IsMacOS() && MacOsInterop.IsAccessibilityTrustedSafe()),
                TrayWatcherAvailable: true),
        };

    static bool ProbeWaylandSocket(
        string? waylandDisplay,
        string? runtimeDir,
        string? sessionType,
        Func<string, bool>? socketExists)
    {
        if (!string.IsNullOrWhiteSpace(waylandDisplay))
        {
            if (socketExists is null)
                return true;

            var socketPath = BuildWaylandSocketPath(waylandDisplay, runtimeDir);
            return socketExists(socketPath ?? waylandDisplay);
        }

        if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(runtimeDir))
        {
            var defaultSocket = JoinPath(runtimeDir, "wayland-0");
            return (socketExists ?? Path.Exists)(defaultSocket);
        }

        return false;
    }

    static string? BuildWaylandSocketPath(string waylandDisplay, string? runtimeDir)
    {
        if (waylandDisplay.StartsWith('/') || Path.IsPathRooted(waylandDisplay))
            return waylandDisplay;

        if (!string.IsNullOrWhiteSpace(runtimeDir))
            return JoinPath(runtimeDir, waylandDisplay);

        return null;
    }

    static string JoinPath(string directory, string fileName)
    {
        if (directory.Contains('/') && !directory.Contains('\\'))
            return directory == "/" ? "/" + fileName : directory.TrimEnd('/') + "/" + fileName;

        return Path.Combine(directory, fileName);
    }

    static string? TryGetWindowingPlatformAssemblyName()
    {
        try
        {
            var currentProp = typeof(AvaloniaLocator).GetProperty(
                "Current",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var resolver = currentProp?.GetValue(null);
            if (resolver is null)
                return null;

            var getService = resolver.GetType().GetMethod(
                "GetService",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: [typeof(Type)],
                modifiers: null);
            var platform = getService?.Invoke(resolver, [typeof(IWindowingPlatform)]);
            return platform?.GetType().Assembly.GetName().Name;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
