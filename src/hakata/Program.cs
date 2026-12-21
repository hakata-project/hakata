using Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Velopack;

namespace Hakata;

class Program
{
    /// <summary>One writer per history database: a second instance would rewrite the table from its own copy.
    /// Windows decides by named mutex (per-profile suffix); elsewhere by an exclusively locked file in the
    /// active profile's data folder.</summary>
    internal const string MutexName = @"Local\Hakata.SingleInstance";

    /// <summary>What a second launch sets to raise the running window instead of starting beside it
    /// (base name; instances append the per-profile suffix).</summary>
    internal const string ShowEventName = @"Local\Hakata.ShowWindow";

    /// <summary>Kernel-object names carry the per-profile suffix, so two profiles can run side by side.</summary>
    internal static string MutexNameFor(string dir) => MutexName + Profiles.InstanceSuffix(dir);

    internal static string ShowEventNameFor(string dir) => ShowEventName + Profiles.InstanceSuffix(dir);

    internal static bool ShouldAutoApplyPendingUpdate(
        IReadOnlyList<string> args,
        string? envHome,
        string? baseDir = null,
        Func<string, bool>? isGuardHeld = null,
        Func<string?, string, string>? resolveActiveDir = null,
        Func<IReadOnlyList<string>, string?>? parseProfileArg = null,
        Func<string, string, string?>? profileDirOf = null,
        Func<string, IReadOnlyList<Profiles.ProfileEntry>>? listProfiles = null,
        Func<bool>? isLinuxRootOrReadOnlyAppImage = null)
    {
        var argList = args ?? Array.Empty<string>();
        if (argList.Count >= 1 &&
            (argList[0].StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase) ||
             argList[0].StartsWith("--squirrel-", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (HasQuickTranslateArg(argList))
            return false;

        isGuardHeld ??= InstanceGuard.IsHeld;
        resolveActiveDir ??= Profiles.ResolveActiveDir;
        parseProfileArg ??= Profiles.ParseProfileArg;
        profileDirOf ??= Profiles.DirOf;
        listProfiles ??= Profiles.List;

        if (!string.IsNullOrEmpty(envHome))
        {
            if (isGuardHeld(envHome))
                return false;
        }
        else
        {
            var resolvedBaseDir = !string.IsNullOrWhiteSpace(baseDir) ? baseDir : Profiles.BaseDir;
            var argName = parseProfileArg(argList);
            var argDir = argName is not null ? profileDirOf(resolvedBaseDir, argName) : null;
            var targetDir = argDir ?? resolveActiveDir(null, resolvedBaseDir);
            if (isGuardHeld(targetDir))
                return false;

            foreach (var entry in listProfiles(resolvedBaseDir))
            {
                if (isGuardHeld(entry.Dir))
                    return false;
            }
        }

        isLinuxRootOrReadOnlyAppImage ??= IsLinuxRootOrReadOnlyAppImage;
        if (isLinuxRootOrReadOnlyAppImage())
            return false;

        return true;
    }

    static bool IsLinuxRootOrReadOnlyAppImage()
    {
        if (!OperatingSystem.IsLinux())
            return false;

        if (LinuxAppImageUpdatePolicy.IsRootUser())
            return true;

        var writeability = LinuxAppImageUpdatePolicy.AssessWriteability(
            packagesDir: LinuxAppImageUpdatePolicy.ResolveDefaultPackagesDir());
        return writeability is AppImageWriteability.ReadOnlyTarget or AppImageWriteability.UnwritablePackagesDir;
    }

    internal static bool HasQuickTranslateArg(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--quick-translate", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Signals the running instance of <paramref name="dir"/> to raise its window or
    /// trigger Quick Translate. Returns true if an existing instance accepted the signal.</summary>
    internal static bool RaiseInstance(string dir, bool quickTranslate = false)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventNameFor(dir));
                if (!quickTranslate)
                    ev.Set();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            var command = quickTranslate ? LinuxInstanceIpc.QuickTranslateCommand : LinuxInstanceIpc.RaiseCommand;
            var activationToken = Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN");
            return LinuxInstanceIpc.TrySendCommand(dir, command, activationToken);
        }

        if (OperatingSystem.IsMacOS())
        {
            var command = quickTranslate ? MacOsInstanceIpc.QuickTranslateCommand : MacOsInstanceIpc.RaiseCommand;
            return MacOsInstanceIpc.TrySendCommand(dir, command);
        }

        return false;
    }

    /// <summary>Owns the single-instance guard of the active profile's dir; swappable at runtime
    /// for a hot profile switch. The OS releases whatever it holds on exit or crash.</summary>
    internal static readonly InstanceGuard Guard = new();

    /// <summary>The active profile's crash.log; re-pointed on a committed hot-swap. Empty before
    /// Main runs; LogCrash then computes the path from AppSettings.Dir.</summary>
    internal static string CrashLogPath = "";

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack handles its install/uninstall/update hooks here and may exit the process;
        // it must run before anything else touches disk or the single-instance guard.
        var isHook = args.Length >= 1 &&
            (args[0].StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase) ||
             args[0].StartsWith("--squirrel-", StringComparison.OrdinalIgnoreCase));
        var autoApply = ShouldAutoApplyPendingUpdate(args, Environment.GetEnvironmentVariable(AppSettings.HomeEnvVar));
        try
        {
            VelopackApp.Build().SetAutoApplyOnStartup(autoApply).Run();
        }
        catch (Exception ex) when (!isHook && ex is UnauthorizedAccessException or IOException)
        {
            // VelopackApp.Run() calls LinuxVelopackLocator.PackagesDir (/var/tmp/velopack) even when autoApply is false;
            // an unwritable /var/tmp/velopack must fall back to InfoReadOnly rather than crashing startup.
            Console.Error.WriteLine($"Velopack initialization skipped: {ex.Message}");
        }

        // The base dir (HAKATA_HOME when set, else %AppData%/hakata) is the structural
        // root - pointer file plus profiles/ only; every profile, "default" included, lives in
        // <base>/profiles/<name>. With HAKATA_HOME set the app keeps dir mode: the env path
        // itself is the data dir, verbatim.
        var envHome = Environment.GetEnvironmentVariable(AppSettings.HomeEnvVar);
        var dirMode = !string.IsNullOrEmpty(envHome);
        if (dirMode)
        {
            // children inherit these launch flags, but dir mode has no profiles layer under the env
            // path - an inherited MANAGER_ONLY=1 would make a plain first launch show a manager and exit
            Environment.SetEnvironmentVariable("HAKATA_PROFILE_AUTO", null);
            Environment.SetEnvironmentVariable("HAKATA_MANAGER_ONLY", null);
        }
        var baseDir = Profiles.BaseDir;
        // dir mode keeps the env root's mode by design, so check it here: a group/world-writable
        // data dir lets another local user replace settings.json/history.key (rename needs only
        // write permission on the dir, not on the 0600 files), and a root this user cannot write
        // at all may be owned by another local user even at 0700/0755 - its mode bits look clean.
        // Refuse to start rather than run on a directory another user can tamper with; the note
        // lands in the same vulnerable dir, so the stderr line is the reliable signal.
        if (dirMode && HomeUntrusted(baseDir))
        {
            var msg = $"HAKATA_HOME {baseDir} is group/world-writable or not writable by this user: another local user can replace settings.json/history.key";
            Console.Error.WriteLine(msg);
            return 3;
        }
        if (!dirMode)
        {
            StoreFile.RestrictDir(baseDir); // the base holds the pointer: owner-only off Windows (S1.8)
        }
        // resolve the active profile before anything reads the data dir; publish it via DirOverride,
        // NOT the env var - Profiles.BaseDir must keep reading the original env value.
        // precedence: env home (dir mode) > --profile <name> (this instance only) > the active-profile pointer
        var argName = Profiles.ParseProfileArg(args);
        string? argDir = null;
        if (!dirMode && argName is not null)
        {
            argDir = Profiles.DirOf(baseDir, argName);
            if (argDir is null)
                Console.Error.WriteLine($"unknown profile '{argName}', using the active one");
        }
        var activeDir = dirMode ? envHome! : argDir ?? Profiles.ResolveActiveDir(null, baseDir);
        if (!dirMode)
        {
            AppSettings.DirOverride = activeDir;
            if (argName is not null)
                // a --profile launch must not show the picker, even with the flag inherited from a parent
                // (an unknown name falls through to the active profile, but still counts as --profile)
                Environment.SetEnvironmentVariable("HAKATA_PROFILE_AUTO", null);
            else
                // marks this run as the one allowed to show the profile picker (child relaunches skip it)
                Environment.SetEnvironmentVariable("HAKATA_PROFILE_AUTO", "1");
        }

        CrashLogPath = Path.Combine(activeDir, CrashLogFileName);
        var wantQuickTranslate = HasQuickTranslateArg(args);
        // Only retry when launched via an internal profile relaunch that may race the parent's exit;
        // a normal user shortcut click raises the running window immediately with zero delay.
        var isRelaunch = Environment.GetEnvironmentVariable("HAKATA_RELAUNCH") == "1";
        Environment.SetEnvironmentVariable("HAKATA_RELAUNCH", null);
        var maxRetries = isRelaunch ? 30 : 0;
        for (var i = 0; ; i++)
        {
            if (Guard.TryAcquire(activeDir)) break;
            if (i >= maxRetries)
            {
                RaiseInstance(activeDir, wantQuickTranslate);
                if (wantQuickTranslate) return 0;
                if (!OperatingSystem.IsWindows())
                    Console.Error.WriteLine("Hakata is already running.");
                // dir mode or single-profile setup: just raise the running instance and exit cleanly.
                if (dirMode || Profiles.List(baseDir).Count < 2) return 0;
                // multiple profiles exist and the active one is already running: show the profile manager
                Environment.SetEnvironmentVariable("HAKATA_MANAGER_ONLY", "1");
                return Run(args);
            }
            Thread.Sleep(100);
        }
        return Run(args);
    }

    static int Run(string[] args)
    {
        // the app has no dialog to show a crash in: one line per failure in the app data folder
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { LogCrash(e.Exception); e.SetObserved(); };
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    internal const string CrashLogFileName = "crash.log";

    internal static string ResolveCrashLogPath() =>
        CrashLogPath is { Length: > 0 } captured ? captured : Path.Combine(AppSettings.Dir, CrashLogFileName);

    internal static void LogCrash(Exception? ex)
    {
        try
        {
            var path = ResolveCrashLogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // one file per era: a steady crash loop must not fill the disk
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
            {
                File.Move(path, path + ".old", overwrite: true);
                StoreFile.RestrictFile(path + ".old"); // the rotated log carries the same traces
            }
            // traces can embed a ?api_key= URL or userinfo: scrub before writing and set 0600 on the handle
            var msg = ScrubCrashText(ex?.Message);
            var stack = ScrubCrashText(ex?.StackTrace);
            StoreFile.AppendRestricted(path,
                $"{DateTime.UtcNow:O} {ex?.GetType().Name}: {msg}{Environment.NewLine}{stack}{Environment.NewLine}{Environment.NewLine}");
            StoreFile.RestrictFile(path); // stack traces name paths; other users read nothing here
        }
        catch (Exception)
        {
            // a crash that cannot be logged is still a crash
        }
    }

    internal static string ScrubCrashText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var scrubbed = Regex.Replace(text, @"(https?://)[^/\s:@]+:[^/\s@]+@", "$1***@", RegexOptions.IgnoreCase);
        scrubbed = Regex.Replace(scrubbed, @"(https?://[^\s?#""']+)\?[^\s#""']+", "$1?[REDACTED]", RegexOptions.IgnoreCase);
        return scrubbed;
    }

    /// <summary>True when the directory's Unix mode allows group members or other users to write it.
    /// Always false on Windows, which has no Unix file mode, and for a directory that does not exist.
    /// Used for the HAKATA_HOME root in dir mode: write permission on the directory alone is enough
    /// to rename over the owner-only files inside it.</summary>
    internal static bool HomeWritableByOthers(string dir)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(dir)) return false;
        var mode = File.GetUnixFileMode(dir);
        return (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
    }

    /// <summary>True when a dir-mode data root must not be trusted: group/world-writable by mode
    /// bits, or not writable by the running user at all - a root owned by another local user at
    /// 0700/0755 has clean mode bits yet fails the write probe, and nothing inside it may be
    /// trusted as this user's settings/history. Always false on Windows and for a missing dir.</summary>
    internal static bool HomeUntrusted(string dir) =>
        HomeWritableByOthers(dir) || StoreFile.DirNotWritableByCurrentUser(dir);

    /// <summary>One note line into a log (crash.log): a log that cannot be written must never throw.</summary>
    internal static void LogNote(string path, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            StoreFile.AppendRestricted(path, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // a note that cannot be logged is not worth failing the caller for
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect();

        if (LinuxSession.ShouldUseWayland())
        {
#pragma warning disable AVALONIA_WAYLAND_FORCE_CSD // experimental Avalonia option; the only switch that stops KWin adding SSD
            builder = builder
                .UseWayland()
                .With(new WaylandPlatformOptions
                {
                    AppId = LinuxDesktopMetadata.AppId,
                    UseDmabufSwapchain = null,
                    // KWin (and other xdg-decoration compositors) otherwise add their own title bar on top of
                    // the frameless Quick Translate popup; Hakata draws its own window chrome (WindowDecorations.axaml).
                    ForceDrawnDecorations = true,
                });
#pragma warning restore AVALONIA_WAYLAND_FORCE_CSD
        }
        else if (LinuxSession.Detect() == LinuxDisplayServer.X11)
        {
            builder = builder.With(new X11PlatformOptions
            {
                WmClass = LinuxDesktopMetadata.AppId,
            });
        }
        else if (OperatingSystem.IsMacOS())
        {
            builder = builder.With(new MacOSPlatformOptions
            {
                ShowInDock = true,
                DisableDefaultApplicationMenuItems = false,
            });
        }

        return builder
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
    }
}
