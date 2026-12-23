using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace Hakata.Infrastructure;

public sealed record LinuxDesktopIntegrationStatus(
    bool DesktopFileExists,
    bool IsManagedByHakata,
    bool IconExists,
    string? CurrentExec,
    string? ExpectedExec,
    bool NeedsExecRefresh,
    string DesktopFilePath,
    string IconFilePath)
{
    public bool IsInstalled => DesktopFileExists;

    /// <summary>GNOME: the Shell extension that ships with Hakata is not installed.</summary>
    public bool NeedsShellExtension { get; init; }

    /// <summary>GNOME: the Shell extension is installed, but GNOME starts to use it only at the next login.</summary>
    public bool NeedsNewLogin { get; init; }
}

public sealed record LinuxDesktopIntegrationResult(
    bool Success,
    string? ErrorMessage,
    LinuxDesktopIntegrationStatus Status);

public interface ILinuxDesktopIntegration
{
    LinuxDesktopIntegrationStatus GetStatus();
    LinuxDesktopIntegrationResult Install();
    LinuxDesktopIntegrationResult Remove();
    bool RefreshManagedExecIfOutdated();
}

/// <summary>
/// Manages explicit user-level XDG desktop entry (<c>hakata.desktop</c>) and icon installation,
/// removal, and silent <c>Exec=</c> refresh for Hakata-managed entries. On GNOME also takes care of the Shell extension.
/// </summary>
public sealed class LinuxDesktopIntegration : ILinuxDesktopIntegration
{
    const string EmbeddedIconResourceName = "hakata.Assets.app.png";
    const string ManagedKey = "X-Hakata-Managed";
    const string DesktopEntryGroup = "[Desktop Entry]";
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    readonly Func<string, string?> getEnv;
    readonly Func<string> getHomeDir;
    readonly Func<string?> getProcessPath;
    readonly Func<bool> isLinux;
    readonly Func<string, bool> fileExists;
    readonly Func<byte[]?> getIconBytes;
    readonly Action<string, string> refreshCaches;
    readonly GnomeShellExtension? shellExtension;

    public LinuxDesktopIntegration(
        Func<string, string?>? getEnv = null,
        Func<string>? getHomeDir = null,
        Func<string?>? getProcessPath = null,
        Func<bool>? isLinux = null,
        Func<string, bool>? fileExists = null,
        Func<byte[]?>? getIconBytes = null,
        Action<string, string>? refreshCaches = null,
        GnomeShellExtension? shellExtension = null)
    {
        this.getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        this.getHomeDir = getHomeDir ?? DefaultGetHomeDir;
        this.getProcessPath = getProcessPath ?? (() => Environment.ProcessPath);
        this.isLinux = isLinux ?? OperatingSystem.IsLinux;
        this.fileExists = fileExists ?? File.Exists;
        this.getIconBytes = getIconBytes ?? LoadEmbeddedIconBytes;
        this.refreshCaches = refreshCaches ?? DefaultRefreshCaches;
        this.shellExtension = shellExtension;
    }

    public static string GetDataHome(
        Func<string, string?>? getEnv = null,
        Func<string>? getHomeDir = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        var xdgDataHome = env("XDG_DATA_HOME")?.Trim();
        if (!string.IsNullOrEmpty(xdgDataHome) && Path.IsPathRooted(xdgDataHome))
            return xdgDataHome;

        var homeDir = (getHomeDir ?? DefaultGetHomeDir)()?.Trim();
        if (string.IsNullOrEmpty(homeDir))
            homeDir = env("HOME")?.Trim();
        if (string.IsNullOrEmpty(homeDir))
            homeDir = ".";

        return Path.Combine(homeDir, ".local", "share");
    }

    public static string? ResolveTargetExecutablePath(
        string? processPath = null,
        string? appImageEnv = null,
        string? appDirEnv = null,
        bool? isLinux = null,
        Func<string, bool>? fileExists = null)
    {
        var linux = isLinux ?? OperatingSystem.IsLinux();
        var exists = fileExists ?? File.Exists;

        if (linux &&
            !string.IsNullOrWhiteSpace(appImageEnv) &&
            Path.IsPathRooted(appImageEnv) &&
            exists(appImageEnv))
        {
            if (string.IsNullOrWhiteSpace(appDirEnv))
                return appImageEnv;

            if (!string.IsNullOrWhiteSpace(processPath) &&
                string.Equals(
                    Relaunch.ResolveExecutablePath(processPath, appImageEnv, linux, exists, appDirEnv),
                    appImageEnv,
                    StringComparison.Ordinal))
            {
                return appImageEnv;
            }
        }

        return string.IsNullOrWhiteSpace(processPath) ? null : processPath;
    }

    public static string FormatDesktopExec(string execPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(execPath);

        var needsQuoting = false;
        foreach (var ch in execPath)
        {
            if (char.IsWhiteSpace(ch) || IsDesktopExecReservedChar(ch))
            {
                needsQuoting = true;
                break;
            }
        }

        var sb = new StringBuilder(execPath.Length + 8);
        if (needsQuoting)
            sb.Append('"');

        foreach (var ch in execPath)
        {
            if (ch == '%')
            {
                sb.Append("%%");
                continue;
            }

            if (needsQuoting && ch is '\\' or '"' or '`' or '$')
                sb.Append('\\');

            sb.Append(ch);
        }

        if (needsQuoting)
            sb.Append('"');

        return sb.ToString();
    }

    public LinuxDesktopIntegrationStatus GetStatus()
    {
        var (desktopPath, iconPath, _, _) = GetTargetPaths();
        var expectedPath = ResolveExpectedExec();
        var expectedExec = expectedPath is null ? null : FormatDesktopExec(expectedPath);

        var desktopExists = File.Exists(desktopPath);
        var iconExists = File.Exists(iconPath);
        var isManaged = false;
        string? currentExec = null;

        if (desktopExists)
        {
            try
            {
                var content = File.ReadAllText(desktopPath, Utf8NoBom);
                (isManaged, currentExec) = ParseDesktopEntryMetadata(content);
            }
            catch (Exception)
            {
                isManaged = false;
                currentExec = null;
            }
        }

        var needsRefresh = desktopExists &&
                           isManaged &&
                           expectedExec is not null &&
                           (!string.Equals(currentExec, expectedExec, StringComparison.Ordinal) || !iconExists);

        return new LinuxDesktopIntegrationStatus(
            DesktopFileExists: desktopExists,
            IsManagedByHakata: isManaged,
            IconExists: iconExists,
            CurrentExec: currentExec,
            ExpectedExec: expectedExec,
            NeedsExecRefresh: needsRefresh,
            DesktopFilePath: desktopPath,
            IconFilePath: iconPath)
        {
            NeedsShellExtension = shellExtension is { CanInstall: true },
            NeedsNewLogin = shellExtension is { NeedsNewLogin: true },
        };
    }

    public LinuxDesktopIntegrationResult Install()
    {
        var status = GetStatus();
        var isManagedByOthers = status.DesktopFileExists && !status.IsManagedByHakata;
        if (!status.NeedsShellExtension || !isManagedByOthers)
        {
            var result = InstallDesktopEntry(status);
            if (!result.Success || !status.NeedsShellExtension)
                return result;
        }

        try
        {
            shellExtension!.Install();
            return new LinuxDesktopIntegrationResult(Success: true, ErrorMessage: null, Status: GetStatus());
        }
        catch (Exception ex)
        {
            Log.Warn("installing the GNOME Shell extension failed", ex);
            return new LinuxDesktopIntegrationResult(Success: false, ErrorMessage: ex.Message, Status: GetStatus());
        }
    }

    LinuxDesktopIntegrationResult InstallDesktopEntry(LinuxDesktopIntegrationStatus currentStatus)
    {
        if (currentStatus.DesktopFileExists && !currentStatus.IsManagedByHakata)
        {
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: $"An unmanaged desktop file already exists at {currentStatus.DesktopFilePath}.",
                Status: currentStatus);
        }

        var expectedPath = ResolveExpectedExec();
        if (string.IsNullOrWhiteSpace(expectedPath))
        {
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: "Could not determine the Hakata executable path.",
                Status: currentStatus);
        }

        var iconBytes = getIconBytes();
        if (iconBytes is null || iconBytes.Length == 0)
        {
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: "Application icon resource could not be loaded.",
                Status: currentStatus);
        }

        var (desktopPath, iconPath, appsDir, iconThemeDir) = GetTargetPaths();
        var formattedExec = FormatDesktopExec(expectedPath);
        var desktopContent = BuildDesktopEntryContent(formattedExec);

        try
        {
            Directory.CreateDirectory(appsDir);
            var iconDir = Path.GetDirectoryName(iconPath);
            if (!string.IsNullOrEmpty(iconDir))
                Directory.CreateDirectory(iconDir);

            File.WriteAllBytes(iconPath, iconBytes);
            File.WriteAllText(desktopPath, desktopContent, Utf8NoBom);
            TryRefreshCaches(appsDir, iconThemeDir);
            return new LinuxDesktopIntegrationResult(Success: true, ErrorMessage: null, Status: GetStatus());
        }
        catch (Exception ex)
        {
            Log.Warn("installing the desktop entry failed", ex);
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: ex.Message,
                Status: GetStatus());
        }
    }

    public LinuxDesktopIntegrationResult Remove()
    {
        var status = GetStatus();
        if (status.DesktopFileExists && !status.IsManagedByHakata)
        {
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: $"Refusing to remove unmanaged desktop file at {status.DesktopFilePath}.",
                Status: status);
        }

        var (_, _, appsDir, iconThemeDir) = GetTargetPaths();
        var removedAny = false;

        try
        {
            if (status.DesktopFileExists && status.IsManagedByHakata)
            {
                File.Delete(status.DesktopFilePath);
                removedAny = true;
            }

            if (File.Exists(status.IconFilePath))
            {
                File.Delete(status.IconFilePath);
                removedAny = true;
            }

            if (removedAny)
                TryRefreshCaches(appsDir, iconThemeDir);
            shellExtension?.Remove();

            return new LinuxDesktopIntegrationResult(Success: true, ErrorMessage: null, Status: GetStatus());
        }
        catch (Exception ex)
        {
            Log.Warn("removing the desktop integration failed", ex);
            return new LinuxDesktopIntegrationResult(
                Success: false,
                ErrorMessage: ex.Message,
                Status: GetStatus());
        }
    }

    public bool RefreshManagedExecIfOutdated()
    {
        RefreshShellExtension();

        var status = GetStatus();
        if (!status.DesktopFileExists || !status.IsManagedByHakata || !status.NeedsExecRefresh)
            return false;

        if (string.IsNullOrWhiteSpace(status.ExpectedExec))
            return false;

        var (desktopPath, iconPath, appsDir, iconThemeDir) = GetTargetPaths();

        try
        {
            var updatedAny = false;

            if (!string.Equals(status.CurrentExec, status.ExpectedExec, StringComparison.Ordinal))
            {
                var content = File.ReadAllText(desktopPath, Utf8NoBom);
                var updatedContent = ReplaceOrInsertExecInDesktopEntry(content, status.ExpectedExec);
                File.WriteAllText(desktopPath, updatedContent, Utf8NoBom);
                updatedAny = true;
            }

            if (!status.IconExists)
            {
                var iconBytes = getIconBytes();
                if (iconBytes is { Length: > 0 })
                {
                    var iconDir = Path.GetDirectoryName(iconPath);
                    if (!string.IsNullOrEmpty(iconDir))
                        Directory.CreateDirectory(iconDir);
                    File.WriteAllBytes(iconPath, iconBytes);
                    updatedAny = true;
                }
            }

            if (updatedAny)
                TryRefreshCaches(appsDir, iconThemeDir);

            return updatedAny;
        }
        catch (Exception ex)
        {
            Log.Warn("updating the desktop entry failed", ex);
            return false;
        }
    }

    void RefreshShellExtension()
    {
        try
        {
            shellExtension?.RefreshIfOutdated();
        }
        catch (Exception ex)
        {
            // The older version of the extension keeps working.
            Log.Warn("updating the GNOME Shell extension failed", ex);
        }
    }

    internal static (bool IsManaged, string? Exec) ParseDesktopEntryMetadata(string content)
    {
        var inDesktopEntry = false;
        var seenDesktopEntry = false;
        var isManaged = false;
        string? currentExec = null;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (string.Equals(trimmed, DesktopEntryGroup, StringComparison.Ordinal))
                {
                    inDesktopEntry = true;
                    seenDesktopEntry = true;
                }
                else
                {
                    if (seenDesktopEntry)
                        break;
                    inDesktopEntry = false;
                }
                continue;
            }

            if (!inDesktopEntry)
                continue;

            var eqIndex = trimmed.IndexOf('=');
            if (eqIndex <= 0)
                continue;

            var key = trimmed[..eqIndex].Trim();
            var value = trimmed[(eqIndex + 1)..].Trim();

            if (string.Equals(key, ManagedKey, StringComparison.Ordinal))
                isManaged = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            else if (string.Equals(key, "Exec", StringComparison.Ordinal))
                currentExec = value;
        }

        return (isManaged, currentExec);
    }

    internal static string BuildDesktopEntryContent(string formattedExec)
    {
        return string.Join(
            '\n',
            DesktopEntryGroup,
            "Type=Application",
            "Name=Hakata",
            "Comment=AI translation and Quick Translate",
            $"Exec={formattedExec}",
            $"Icon={LinuxDesktopMetadata.AppId}",
            "Terminal=false",
            "Categories=Utility;",
            "StartupNotify=true",
            $"StartupWMClass={LinuxDesktopMetadata.AppId}",
            $"{ManagedKey}=true",
            "");
    }

    static string ReplaceOrInsertExecInDesktopEntry(string content, string formattedExec)
    {
        var lines = new List<string>();
        using (var reader = new StringReader(content))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
                lines.Add(line);
        }

        var inDesktopEntry = false;
        var seenDesktopEntry = false;
        var desktopEntryHeaderIdx = -1;
        var replaced = false;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (string.Equals(trimmed, DesktopEntryGroup, StringComparison.Ordinal))
                {
                    inDesktopEntry = true;
                    seenDesktopEntry = true;
                    desktopEntryHeaderIdx = i;
                }
                else
                {
                    if (seenDesktopEntry)
                        break;
                    inDesktopEntry = false;
                }
                continue;
            }

            if (!inDesktopEntry)
                continue;

            var eqIndex = trimmed.IndexOf('=');
            if (eqIndex <= 0)
                continue;

            var key = trimmed[..eqIndex].Trim();
            if (string.Equals(key, "Exec", StringComparison.Ordinal))
            {
                lines[i] = $"Exec={formattedExec}";
                replaced = true;
                break;
            }
        }

        if (!replaced && desktopEntryHeaderIdx >= 0)
            lines.Insert(desktopEntryHeaderIdx + 1, $"Exec={formattedExec}");

        return string.Join('\n', lines) + '\n';
    }

    string? ResolveExpectedExec()
    {
        return ResolveTargetExecutablePath(
            processPath: getProcessPath(),
            appImageEnv: getEnv("APPIMAGE"),
            appDirEnv: getEnv("APPDIR"),
            isLinux: isLinux(),
            fileExists: fileExists);
    }

    (string DesktopPath, string IconPath, string AppsDir, string IconThemeDir) GetTargetPaths()
    {
        var dataHome = GetDataHome(getEnv, getHomeDir);
        var appsDir = Path.Combine(dataHome, "applications");
        var iconThemeDir = Path.Combine(dataHome, "icons", "hicolor");
        var desktopPath = Path.Combine(appsDir, $"{LinuxDesktopMetadata.AppId}.desktop");
        var iconPath = Path.Combine(iconThemeDir, "256x256", "apps", $"{LinuxDesktopMetadata.AppId}.png");
        return (desktopPath, iconPath, appsDir, iconThemeDir);
    }

    void TryRefreshCaches(string appsDir, string iconThemeDir)
    {
        try
        {
            refreshCaches(appsDir, iconThemeDir);
        }
        catch (Exception)
        {
            // Best-effort desktop/icon cache refresh.
        }
    }

    static string DefaultGetHomeDir() =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static byte[]? LoadEmbeddedIconBytes()
    {
        try
        {
            using var stream = typeof(LinuxDesktopIntegration).Assembly
                .GetManifestResourceStream(EmbeddedIconResourceName);
            if (stream is null)
                return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    static void DefaultRefreshCaches(string appsDir, string iconThemeDir)
    {
        if (!OperatingSystem.IsLinux())
            return;

        TryRunBestEffortTool("update-desktop-database", appsDir);
        TryRunBestEffortTool("gtk-update-icon-cache", "-f", "-t", iconThemeDir);
    }

    static void TryRunBestEffortTool(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            proc?.WaitForExit(1500);
        }
        catch (Exception)
        {
            // Optional desktop cache tools may not be installed in minimal environments.
        }
    }

    static bool IsDesktopExecReservedChar(char ch) =>
        ch is '"' or '\'' or '\\' or '>' or '<' or '~' or '|' or '&' or ';' or '$' or '*' or '?' or '#' or '(' or ')' or '`';
}
