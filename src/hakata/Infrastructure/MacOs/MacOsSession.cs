using System;
using System.Diagnostics;
using System.IO;

namespace Hakata.Infrastructure;

/// <summary>
/// Runtime macOS app-bundle inspection and allowlisted System Settings privacy deep-link launcher.
/// </summary>
public sealed class MacOsSession
{
    public const string AccessibilityPrivacyUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility";
    public const string InputMonitoringPrivacyUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent";
    public const string MicrophonePrivacyUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone";

    readonly Func<bool>? isPackagedOverride;
    readonly Func<bool>? hasMicUsageOverride;
    readonly Func<string>? appNameOverride;
    readonly Func<MacOsPermissionKind, bool>? openPrivacyOverride;

    public MacOsSession() { }

    internal MacOsSession(
        Func<bool>? isPackagedOverride = null,
        Func<bool>? hasMicUsageOverride = null,
        Func<string>? appNameOverride = null,
        Func<MacOsPermissionKind, bool>? openPrivacyOverride = null)
    {
        this.isPackagedOverride = isPackagedOverride;
        this.hasMicUsageOverride = hasMicUsageOverride;
        this.appNameOverride = appNameOverride;
        this.openPrivacyOverride = openPrivacyOverride;
    }

    public bool IsPackagedAppBundle
    {
        get
        {
            if (isPackagedOverride is not null)
                return isPackagedOverride();

            if (!OperatingSystem.IsMacOS())
                return false;

            var (bundleId, bundlePath, _, _) = MacOsInterop.ReadMainBundleInfo();
            if (string.IsNullOrWhiteSpace(bundleId))
                return false;

            if (!string.IsNullOrWhiteSpace(bundlePath) &&
                bundlePath.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(bundlePath) &&
                File.Exists(Path.Combine(bundlePath, "Contents", "Info.plist"));
        }
    }

    public bool HasMicrophoneUsageDescription
    {
        get
        {
            if (hasMicUsageOverride is not null)
                return hasMicUsageOverride();

            if (!OperatingSystem.IsMacOS())
                return false;

            var (_, _, _, micUsage) = MacOsInterop.ReadMainBundleInfo();
            return !string.IsNullOrWhiteSpace(micUsage);
        }
    }

    public string CurrentProcessAppName
    {
        get
        {
            if (appNameOverride is not null)
                return appNameOverride();

            if (OperatingSystem.IsMacOS())
            {
                var byPid = MacOsInterop.GetProcessAppName(unchecked((uint)Environment.ProcessId));
                if (!string.IsNullOrWhiteSpace(byPid))
                    return byPid;

                var (_, _, displayName, _) = MacOsInterop.ReadMainBundleInfo();
                if (!string.IsNullOrWhiteSpace(displayName))
                    return displayName;
            }

            var processPath = Environment.ProcessPath;
            var fileName = !string.IsNullOrWhiteSpace(processPath)
                ? Path.GetFileNameWithoutExtension(processPath)
                : null;
            return string.IsNullOrWhiteSpace(fileName) ? "Hakata" : fileName;
        }
    }

    public static string? GetPrivacySettingsUrl(MacOsPermissionKind kind) => kind switch
    {
        MacOsPermissionKind.Accessibility => AccessibilityPrivacyUrl,
        MacOsPermissionKind.InputMonitoring => InputMonitoringPrivacyUrl,
        MacOsPermissionKind.Microphone => MicrophonePrivacyUrl,
        _ => null,
    };

    public bool OpenPrivacySettings(MacOsPermissionKind kind)
    {
        if (openPrivacyOverride is not null)
            return openPrivacyOverride(kind);

        if (!OperatingSystem.IsMacOS())
            return false;

        var url = GetPrivacySettingsUrl(kind);
        if (url is null)
            return false;

        if (MacOsInterop.OpenUrlWithWorkspace(url))
            return true;

        try
        {
            var psi = new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(url);
            using var proc = Process.Start(psi);
            return proc is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
