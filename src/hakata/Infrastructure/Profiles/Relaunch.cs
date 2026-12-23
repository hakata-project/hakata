using System;
using System.Diagnostics;
using System.IO;

namespace Hakata.Infrastructure;

/// <summary>Starts a second copy of the app, optionally pinned to another profile (own guard, active-profile pointer untouched).</summary>
public static class Relaunch
{
    /// <summary>Spawns a new process of this executable, optionally pinned to one profile via
    /// <c>--profile</c> (own mutex, no picker, active-profile pointer untouched).
    /// Swallows failure: the caller just keeps running.</summary>
    public static void Self(bool noPicker = false, string? profile = null)
    {
        try
        {
            var start = new ProcessStartInfo(ResolveExecutablePath()) { UseShellExecute = false };
            start.Environment["HAKATA_RELAUNCH"] = "1";
            if (noPicker) start.Environment["HAKATA_NO_PICKER"] = "1";
            if (profile is not null)
                start.ArgumentList.Add("--profile=" + profile);
            // HAKATA_HOME is inherited on purpose: Program ignores --profile when the env var
            // is set, so the child stays in the parent's base dir and the arg cannot misresolve there
            Process.Start(start);
        }
        catch (Exception ex)
        {
            // a failed relaunch must not crash the app
            Log.Warn("starting another copy of the app failed", ex);
        }
    }

    // Inside a Linux AppImage, Environment.ProcessPath points into the ephemeral FUSE mount ($APPDIR);
    // spawning $APPIMAGE starts an independent instance that outlives the parent's mount.
    internal static string ResolveExecutablePath(
        string? processPath = null,
        string? appImageEnv = null,
        bool? isLinux = null,
        Func<string, bool>? fileExists = null,
        string? appDirEnv = null)
    {
        var linux = isLinux ?? OperatingSystem.IsLinux();
        var proc = processPath ?? Environment.ProcessPath!;
        var appImage = appImageEnv ?? Environment.GetEnvironmentVariable("APPIMAGE");
        var appDir = appDirEnv ?? Environment.GetEnvironmentVariable("APPDIR");
        var exists = fileExists ?? File.Exists;
        if (linux &&
            appImage is { Length: > 0 } &&
            appDir is { Length: > 0 } &&
            Path.IsPathRooted(appImage) &&
            IsInsideAppDir(proc, appDir) &&
            exists(appImage))
        {
            return appImage;
        }
        return proc;
    }

    static bool IsInsideAppDir(string processPath, string appDir)
    {
        try
        {
            var fullProc = Path.GetFullPath(processPath.Replace('\\', '/'));
            var fullDir = Path.GetFullPath(appDir.Replace('\\', '/'))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullProc.StartsWith(fullDir, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
