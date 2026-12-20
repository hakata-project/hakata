using System;
using System.IO;
using System.Runtime.InteropServices;
using Hakata.Infrastructure;
using Velopack.NuGet;

namespace Hakata.Services;

internal enum AppImageWriteability
{
    NotAppImage,
    Writable,
    ReadOnlyTarget,
    UnwritablePackagesDir,
}

/// <summary>
/// Evaluates whether the running process is a mounted Linux AppImage whose target binary,
/// parent directory, and Velopack packages directory can be safely updated by the current user.
/// Never opens the running AppImage for writing (avoids ETXTBSY) and allows symlinked parent
/// directories (such as Fedora Silverblue /home -> /var/home or ~/Applications).
/// </summary>
internal static class LinuxAppImageUpdatePolicy
{
    const int AccessWriteOk = 2;
    const int AtFdcwd = -100;
    const uint StatxUidMask = 0x00000008u;

    [DllImport("libc")]
    static extern uint geteuid();

    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    static extern int libc_access([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int mode);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    static extern int libc_statx(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mask,
        byte[] statxbuf);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    static extern int libc_stat([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, byte[] statbuf);

    internal static bool IsRootUser(bool? isLinuxOverride = null, Func<uint>? getEuidOverride = null)
    {
        var isLinux = isLinuxOverride ?? OperatingSystem.IsLinux();
        if (!isLinux)
            return false;

        if (getEuidOverride is not null)
            return getEuidOverride() == 0u;

        return OperatingSystem.IsLinux() && geteuid() == 0u;
    }

    internal static bool HasAppImageLaunchContext(
        string? processPath = null,
        string? appImagePath = null,
        string? appDirPath = null,
        bool? isLinuxOverride = null)
    {
        var isLinux = isLinuxOverride ?? OperatingSystem.IsLinux();
        if (!isLinux)
            return false;

        appImagePath ??= Environment.GetEnvironmentVariable("APPIMAGE");
        appDirPath ??= Environment.GetEnvironmentVariable("APPDIR");
        processPath ??= Environment.ProcessPath;

        return HasAppImageLaunchLayout(processPath, appImagePath, appDirPath);
    }

    internal static bool IsRunningInsideMountedAppImage(
        string? processPath = null,
        string? appImagePath = null,
        string? appDirPath = null,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;

        if (!HasAppImageLaunchLayout(processPath, appImagePath, appDirPath))
            return false;

        return fileExists(appImagePath!);
    }

    static bool HasAppImageLaunchLayout(
        string? processPath,
        string? appImagePath,
        string? appDirPath)
    {
        if (string.IsNullOrWhiteSpace(appImagePath) || !IsRootedPath(appImagePath))
            return false;

        if (string.IsNullOrWhiteSpace(processPath) || PathsEqual(processPath, appImagePath))
            return false;

        var processNorm = NormalizeSeparators(processPath);
        if (!string.IsNullOrWhiteSpace(appDirPath))
        {
            if (!IsRootedPath(appDirPath))
                return false;

            var appDirNorm = NormalizeSeparators(appDirPath).TrimEnd('/');
            if (appDirNorm.Length == 0)
                return false;

            return processNorm.StartsWith(appDirNorm + "/", StringComparison.Ordinal);
        }

        // Mounted AppImages run from <mount>/usr/bin/<exe>, never from system /usr/bin/<exe>.
        return processNorm.IndexOf("/usr/bin/", StringComparison.Ordinal) > 0;
    }

    internal static AppImageWriteability AssessWriteability(
        string? appImagePath = null,
        string? appDirPath = null,
        string? processPath = null,
        string? packagesDir = null,
        bool? isLinuxOverride = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isSymlink = null,
        Func<string, string?>? resolveLinkTarget = null,
        Func<string, bool>? isDirWritable = null,
        Func<string, bool>? isFileWritable = null)
    {
        var isLinux = isLinuxOverride ?? OperatingSystem.IsLinux();
        if (!isLinux)
            return AppImageWriteability.NotAppImage;

        appImagePath ??= Environment.GetEnvironmentVariable("APPIMAGE");
        appDirPath ??= Environment.GetEnvironmentVariable("APPDIR");
        processPath ??= Environment.ProcessPath;
        fileExists ??= File.Exists;
        isSymlink ??= StoreFile.IsSymlink;
        resolveLinkTarget ??= static path => new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        isDirWritable ??= IsDirectoryWritable;
        isFileWritable ??= IsFileWritable;

        if (!IsRunningInsideMountedAppImage(processPath, appImagePath, appDirPath, fileExists))
            return AppImageWriteability.NotAppImage;

        string resolvedTarget;
        if (isSymlink(appImagePath!))
        {
            var target = resolveLinkTarget(appImagePath!);
            if (string.IsNullOrWhiteSpace(target) || !IsRootedPath(target) || !fileExists(target))
                return AppImageWriteability.ReadOnlyTarget;
            resolvedTarget = target;
        }
        else
        {
            resolvedTarget = appImagePath!;
        }

        var appImageParent = GetParentDirectory(appImagePath!);
        if (string.IsNullOrWhiteSpace(appImageParent) || !isDirWritable(appImageParent))
            return AppImageWriteability.ReadOnlyTarget;

        if (!PathsEqual(resolvedTarget, appImagePath!))
        {
            var targetParent = GetParentDirectory(resolvedTarget);
            if (string.IsNullOrWhiteSpace(targetParent) || !isDirWritable(targetParent))
                return AppImageWriteability.ReadOnlyTarget;
        }

        if (!isFileWritable(resolvedTarget))
            return AppImageWriteability.ReadOnlyTarget;

        if (string.IsNullOrWhiteSpace(packagesDir) || !isDirWritable(packagesDir))
            return AppImageWriteability.UnwritablePackagesDir;

        return AppImageWriteability.Writable;
    }

    internal static string ResolveDefaultPackagesDir(string? processPath = null, string fallbackAppId = "Hakata")
    {
        processPath ??= Environment.ProcessPath;
        var appId = fallbackAppId;

        try
        {
            var dir = string.IsNullOrWhiteSpace(processPath) ? null : Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var sqVersion = Path.Combine(dir, "sq.version");
                if (File.Exists(sqVersion) &&
                    PackageManifest.TryParseFromFile(sqVersion, out var manifest) &&
                    IsSafeAppId(manifest.Id))
                {
                    appId = manifest.Id;
                }
            }
        }
        catch (Exception)
        {
            // Fall back to default AppId if sq.version is unreadable or malformed.
        }

        return $"/var/tmp/velopack/{appId}/packages";
    }

    internal static bool IsDirectoryWritable(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsRootedPath(path))
            return false;

        try
        {
            var current = path;
            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(current))
                    return ProbeDirectoryWrite(current);

                if (File.Exists(current) || IsAnySymlink(current))
                    return false;

                var parent = GetParentDirectory(current);
                if (string.IsNullOrWhiteSpace(parent) || PathsEqual(parent, current))
                    return false;

                current = parent;
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    internal static bool IsFileWritable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
                return false;

            if (OperatingSystem.IsLinux())
            {
                if (libc_access(path, AccessWriteOk) != 0)
                    return false;

                var parentDir = GetParentDirectory(path);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    var parentMode = File.GetUnixFileMode(parentDir);
                    if ((parentMode & UnixFileMode.StickyBit) != 0)
                    {
                        var euid = geteuid();
                        if (euid != 0)
                        {
                            var ownsFile = TryGetUid(path, out var fileUid) && fileUid == euid;
                            var ownsDir = TryGetUid(parentDir, out var dirUid) && dirUid == euid;
                            if (!ownsFile && !ownsDir)
                                return false;
                        }
                    }
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool ProbeDirectoryWrite(string existingDir)
    {
        var probe = Path.Combine(existingDir, $".hakata-write-probe-{Guid.NewGuid():N}");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var fs = new FileStream(probe, options))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(probe) && !StoreFile.IsSymlink(probe))
                    File.Delete(probe);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
            return false;
        }
    }

    static bool TryGetUid(string path, out uint uid)
    {
        uid = 0;
        if (!OperatingSystem.IsLinux())
            return false;

        try
        {
            var statxBuf = new byte[256];
            if (libc_statx(AtFdcwd, path, 0, StatxUidMask, statxBuf) == 0)
            {
                var mask = BitConverter.ToUInt32(statxBuf, 0);
                if ((mask & StatxUidMask) != 0)
                {
                    uid = BitConverter.ToUInt32(statxBuf, 20);
                    return true;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Fall through to stat(2).
        }
        catch (Exception)
        {
            return false;
        }

        try
        {
            var statBuf = new byte[256];
            if (libc_stat(path, statBuf) == 0)
            {
                switch (RuntimeInformation.ProcessArchitecture)
                {
                    case Architecture.X64:
                        uid = BitConverter.ToUInt32(statBuf, 28);
                        return true;
                    case Architecture.Arm64:
                        uid = BitConverter.ToUInt32(statBuf, 24);
                        return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    static bool IsAnySymlink(string path)
    {
        if (StoreFile.IsSymlink(path))
            return true;

        try
        {
            return new FileInfo(path).LinkTarget is not null ||
                   new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool IsSafeAppId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id != "." &&
        id != ".." &&
        id.IndexOfAny(['/', '\\', '\0']) < 0;

    static bool IsRootedPath(string path) =>
        path.StartsWith('/') || Path.IsPathRooted(path);

    static string NormalizeSeparators(string path) =>
        path.Replace('\\', '/');

    static bool PathsEqual(string a, string b) =>
        string.Equals(NormalizeSeparators(a), NormalizeSeparators(b), StringComparison.Ordinal);

    static string? GetParentDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (path.StartsWith('/') && !path.Contains('\\'))
        {
            var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
            if (trimmed == "/")
                return null;
            var idx = trimmed.LastIndexOf('/');
            if (idx < 0)
                return null;
            return idx == 0 ? "/" : trimmed[..idx];
        }

        return Path.GetDirectoryName(path);
    }
}
