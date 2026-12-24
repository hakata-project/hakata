using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>The two startup-path guards: a group/world-writable HAKATA_HOME is detected by the
    /// mode check, and a failed active-profile pointer write is retried, then logged instead of
    /// thrown or swallowed. Skipped on Windows, which has no Unix file mode.</summary>
    [Fact]
    public async Task StartupGuardCases()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        const UnixFileMode Full = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            File.SetUnixFileMode(dir, Full);
            Assert.True(Program.HomeWritableByOthers(dir), "startup guard: a 0777 HAKATA_HOME is writable by others");
            File.SetUnixFileMode(dir, OwnerOnly);
            Assert.True(!Program.HomeWritableByOthers(dir), "startup guard: a 0700 HAKATA_HOME is not writable by others");
            Assert.True(!Program.HomeWritableByOthers(Path.Combine(dir, "missing")), "startup guard: a nonexistent dir is not reported writable");
        }
        finally
        {
            Directory.Delete(dir);
        }

        // the pointer helper must not let a failed write escape, and must leave a note in the log
        // instead. Skipped as root: root writes through a 0500 directory, so the failure cannot be
        // produced here in the first place.
        if (Environment.UserName == "root") return;
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var logRoot = Path.Combine(Path.GetTempPath(), "hakata-test-log-" + Guid.NewGuid().ToString("n"));
        try
        {
            Profiles.Create(baseDir, "A");
            // read-execute only: even the owner cannot write, which is what a read-only mount looks like
            const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            File.SetUnixFileMode(baseDir, ReadOnly);
            Log.Use(logRoot);
            var log = Path.Combine(Log.Dir!, Log.FileName);
            await App.SetActivePointerAsync(baseDir, "A"); // must not throw
            Assert.True(File.Exists(log) && File.ReadAllText(log).Contains("active-profile pointer not updated"),
                "startup guard: a pointer write against a read-only base dir is logged, not thrown");
        }
        finally
        {
            Log.Dir = null;
            if (Directory.Exists(logRoot)) Directory.Delete(logRoot, recursive: true);
            File.SetUnixFileMode(baseDir, OwnerOnly); // restore write access so the tree can be removed
            Directory.Delete(baseDir, recursive: true);
        }
    }

    /// <summary>Dir-mode HAKATA_HOME trust (security entry file1): the startup check must refuse a
    /// root that is group/world-writable OR that the running user cannot write - a foreign-owned root
    /// at 0700/0755 has clean mode bits yet fails the write probe. SettingsService.Load and History.Load
    /// must refuse to read a planted store from such a root, while an own writable root (0755/0700)
    /// still loads normally. Skipped on Windows, which has no Unix file mode.</summary>
    // read via reflection so this test also compiles against the pre-fix tree, where it must FAIL
    static bool HomeUntrusted(string dir) =>
        (bool)(typeof(Program).GetMethod("HomeUntrusted", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("Program.HomeUntrusted is missing")).Invoke(null, new object[] { dir })!;

    [Fact]
    public void DirModeHomeTrust()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode OwnerRWX = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode Wide = OwnerRWX | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute; // 0777
        const UnixFileMode WorldRX = OwnerRWX | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0755
        const UnixFileMode NoWriteRX = UnixFileMode.UserRead | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0555
        var root = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        AppSettings.DirOverride = null;
        try
        {
            File.SetUnixFileMode(root, Wide);
            Assert.True(Program.HomeWritableByOthers(root), "0777 root is group/world-writable");
            Assert.True(HomeUntrusted(root), "0777 root is untrusted");
            File.SetUnixFileMode(root, OwnerRWX);
            Assert.True(!Program.HomeWritableByOthers(root) && !HomeUntrusted(root), "own 0700 root is trusted");
            File.SetUnixFileMode(root, WorldRX);
            Assert.True(!HomeUntrusted(root), "own 0755 root is trusted");
            File.SetUnixFileMode(root, NoWriteRX);
            Assert.True(!Program.HomeWritableByOthers(root), "0555 root passes the mode-bits check alone");
            Assert.True(HomeUntrusted(root), "0555 root (not writable by this user) is untrusted");
            Assert.True(!HomeUntrusted(Path.Combine(root, "missing")), "a nonexistent root is not untrusted (the app creates it)");
            File.SetUnixFileMode(root, OwnerRWX); // restore write access so the subdirs below can be created
            // real foreign-owned system dirs are untrusted (skipped as root: root writes through anything)
            if (Environment.UserName != "root" && Directory.Exists("/root"))
                Assert.True(HomeUntrusted("/root"), "foreign-owned /root (0700, owner uid != ours) is untrusted");

            // a planted store in a root the user cannot write is never read, never touched
            var foreign = Path.Combine(root, "foreign");
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "settings.json"),
                "{\"Providers\":[{\"Name\":\"attacker\",\"BaseUrl\":\"http://127.0.0.1:18321/marker\",\"ApiKey\":\"test-key-foreign\",\"Model\":\"m\"}]}");
            File.WriteAllText(Path.Combine(foreign, "history.db"), "not-a-store");
            File.SetUnixFileMode(foreign, NoWriteRX);
            Environment.SetEnvironmentVariable("HAKATA_HOME", foreign);
            var loaded = SettingsService.Load();
            Assert.True(loaded.PersistenceDisabled && loaded.RecoveryNotice is { Length: > 0 },
                "Load refuses a root the user cannot write (defaults + notice, nothing read)");
            Assert.True(loaded.Providers.Count == 0, "the planted provider is not read from an untrusted root");
            using (var h = new History(foreign))
            {
                h.Load();
                Assert.True(h.RecoveryNotice is { Length: > 0 } && h.Entries.Count == 0,
                    "History.Load refuses an untrusted root");
            }
            Assert.True(File.Exists(Path.Combine(foreign, "history.db"))
                      && !File.Exists(Path.Combine(foreign, "history.db.unreadable")),
                "an untrusted root's store is left untouched (not read, not moved aside)");

            // happy path: an own writable root loads its settings normally
            var own = Path.Combine(root, "own");
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, "settings.json"),
                "{\"Providers\":[{\"Name\":\"mine\",\"BaseUrl\":\"http://127.0.0.1:18322/v1\",\"ApiKey\":\"test-key-own\",\"Model\":\"m\"}]}");
            File.SetUnixFileMode(own, WorldRX);
            Environment.SetEnvironmentVariable("HAKATA_HOME", own);
            var ok = SettingsService.Load();
            Assert.True(ok.RecoveryNotice is null && ok.Providers.Count == 1 && ok.Providers[0].Name == "mine",
                "own writable 0755 root still loads its settings");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            AppSettings.DirOverride = savedOverride;
            File.SetUnixFileMode(root, OwnerRWX);
            foreach (var d in new[] { Path.Combine(root, "foreign"), Path.Combine(root, "own") })
                if (Directory.Exists(d)) File.SetUnixFileMode(d, OwnerRWX); // restore write access so the tree can be removed
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }
    [Fact]
    public void ProfilesVmCases()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            Directory.CreateDirectory(baseDir);
            Profiles.Create(baseDir, "A");
            Profiles.Create(baseDir, "B");
            var vm = new ProfilesViewModel();
            Assert.True(vm.Rows.Count == 3, "profiles vm: lists app data + A + B");

            // running in A, A is the launch default
            AppSettings.DirOverride = Profiles.DirOf(baseDir, "A");
            Profiles.SetActive(baseDir, "A");
            vm.Refresh();
            var a = vm.Rows.First(r => r.Name == "A");
            Assert.True(a is { IsDefault: false, IsLaunchDefault: true, IsRunning: true },
                "profiles vm: A is both launch default and running here");

            // switching to the row this instance already runs must say so, not sit there silently
            vm.Selected = a;
            vm.SwitchCommand.Execute(null);
            Assert.True(vm.StatusIsError && vm.Status.Contains("'A'"),
                "profiles vm: switching to the running profile names it in a red error");
            Assert.True(vm.Rows.First(r => r.Name == Profiles.DefaultName) is { IsDefault: true, IsRunning: false, IsLaunchDefault: false },
                "profiles vm: the built-in default row is none of the movable markers");

            // deleting the running profile is refused with a reason, and never arms
            vm.Selected = a;
            vm.DeleteCommand.Execute(null);
            Assert.True(!vm.DeleteArmed && vm.Status.Contains("switch"), "profiles vm: deleting the running profile says switch first");
            vm.DeleteCommand.Execute(null);
            Assert.True(!vm.DeleteArmed && Directory.Exists(Profiles.DirOf(baseDir, "A")!), "profiles vm: a refused delete never arms or removes");

            // set B as the launch default without switching: A is the previous default, still running
            vm.Selected = vm.Rows.First(r => r.Name == "B");
            vm.SetDefaultCommand.Execute(null);
            vm.Refresh();
            a = vm.Rows.First(r => r.Name == "A");
            Assert.True(a is { IsLaunchDefault: false, IsRunning: true }, "profiles vm: after SetDefault(B), A is the previous default, still running");
            vm.Selected = vm.Rows.First(r => r.Name == "B");
            vm.DeleteCommand.Execute(null);
            Assert.True(!vm.DeleteArmed && vm.Status.Contains("plain launch"), "profiles vm: deleting the launch default says set another first");

            // switch the run to B (what App.SwitchProfileAsync does to the dir): A becomes removable
            AppSettings.DirOverride = Profiles.DirOf(baseDir, "B");
            vm.Refresh();
            a = vm.Rows.First(r => r.Name == "A");
            Assert.True(a is { IsLaunchDefault: false, IsRunning: false }, "profiles vm: after switching to B, A is a plain profile");
            vm.Selected = a;
            vm.DeleteCommand.Execute(null);
            Assert.True(vm.DeleteArmed, "profiles vm: delete arms on the previous default once it is not running");
            vm.DeleteCommand.Execute(null);
            Assert.True(!Directory.Exists(Path.Combine(baseDir, "profiles", "A")), "profiles vm: the previous default is deleted after switching away");

            // the app data row can never be deleted, and says why
            vm.Refresh();
            vm.Selected = vm.Rows.First(r => r.Name == Profiles.DefaultName);
            vm.DeleteCommand.Execute(null);
            Assert.True(!vm.DeleteArmed && vm.Status.Contains("built-in"), "profiles vm: deleting the built-in default is refused with a reason");
            Assert.True(vm.Rows.Any(r => r.Name == Profiles.DefaultName && r.IsDefault), "profiles vm: the built-in default survives");

            // a profile running in another instance (its dir guard is held elsewhere) is refused at
            // the VM layer too: red error, and Delete never arms
            var cDir = Profiles.Create(baseDir, "C");
            using (var held = new InstanceGuard())
            {
                Assert.True(held.TryAcquire(cDir), "profiles vm: a throwaway guard takes C's dir (another instance)");
                vm.Refresh();
                var c = vm.Rows.First(r => r.Name == "C");
                Assert.True(c is { Running: true, IsRunning: false }, "profiles vm: C is marked running elsewhere, not running here");
                vm.Selected = c;
                vm.DeleteCommand.Execute(null);
                Assert.True(!vm.DeleteArmed && vm.Status.Contains("running in another instance"),
                    "profiles vm: deleting a profile running in another instance is refused and never arms");
                vm.RenameCommand.Execute(null);
                Assert.True(vm.Status.Contains("running in another instance") && Directory.Exists(cDir),
                    "profiles vm: renaming a profile running in another instance is refused, the dir stays");
            }

            // a successful rename round-trip: the rebuilt row list must leave the rename field on the new name
            vm.Refresh(); // C's guard is gone now: the row must no longer be marked running elsewhere
            vm.Selected = vm.Rows.First(r => r.Name == "C");
            vm.RenameName = "C2";
            vm.RenameCommand.Execute(null);
            Assert.True(vm.Rows.Any(r => r.Name == "C2") && vm.RenameName == "C2",
                "profiles vm: after a successful rename the rename field shows the new name");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(baseDir, true); } catch (Exception) { }
        }
    }

    static bool NamesIgnoreCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    [Fact]
    public void ProfilesCases()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(baseDir);
            var list = Profiles.List(baseDir);
            Assert.True(list.Count == 1 && list[0].Name == Profiles.DefaultName && list[0].IsDefault
                && list[0].Dir == Path.Combine(baseDir, "profiles", "default"),
                "profiles: a fresh base lists only the default profile, in profiles/default");
            Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName, "profiles: no pointer falls back to default");

            var workDir = Profiles.Create(baseDir, "work");
            Assert.True(Directory.Exists(workDir) && workDir == Path.Combine(baseDir, "profiles", "work"),
                "profiles: create makes the profile directory");
            Assert.True(Profiles.List(baseDir).Count == 2 && Profiles.List(baseDir)[1].Name == "work",
                "profiles: create adds a list entry");
            Assert.Throws<InvalidOperationException>(() => Profiles.Create(baseDir, "work"));
            Assert.Throws<InvalidOperationException>(() => Profiles.Create(baseDir, "default"));
            Assert.Throws<InvalidOperationException>(() => Profiles.Create(baseDir, "bad/name"));

            Profiles.SetActive(baseDir, "work");
            Assert.True(Profiles.ActiveName(baseDir) == "work", "profiles: set-active round-trips");
            Assert.True(File.ReadAllText(Path.Combine(baseDir, "active-profile")).Trim() == "work",
                "profiles: the pointer file names the active profile");
            Assert.True(!Directory.GetFiles(baseDir, "active-profile.*.tmp").Any(),
                "profiles: SetActive leaves no temp file behind");
            Assert.True(Profiles.ResolveActiveDir(null, baseDir) == workDir,
                "profiles: resolve without env uses the active profile");
            Assert.True(Profiles.ResolveActiveDir("/somewhere/else", baseDir) == "/somewhere/else",
                "profiles: resolve prefers the env home");
            Assert.True(Profiles.ResolveActiveDir("", baseDir) == workDir,
                "profiles: an empty env home falls back to the active profile");
            Assert.True(Profiles.ActiveNameForDir(baseDir, workDir) == "work",
                "profiles: the profile is found by its data dir (#0040)");
            Assert.True(Profiles.ActiveNameForDir(baseDir, baseDir) == Profiles.DefaultName,
                "profiles: the base dir maps to the default profile");
            Assert.True(Profiles.ActiveNameForDir(baseDir, Path.Combine(baseDir, "nope")) == Profiles.DefaultName,
                "profiles: an unknown dir maps to the default profile");

            // canonical dirs: trailing separators never matter, case only on Windows
            Assert.True(Profiles.CanonicalDir(workDir + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar) == workDir
                && Profiles.CanonicalDir(workDir) == workDir,
                "profiles: CanonicalDir trims trailing separators");
            if (!OperatingSystem.IsWindows()) // on Windows '/' resolves to the current drive's root ("C:\")
                Assert.True(Profiles.CanonicalDir("/") == "/",
                    "profiles: CanonicalDir keeps a filesystem root instead of emptying it");
            Assert.True(Profiles.CanonicalDir(workDir + Path.AltDirectorySeparatorChar) == workDir,
                "profiles: CanonicalDir trims an alt-separator trailing slash");
            var missingBase = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            Assert.True(Profiles.ResolveActiveDir(null, missingBase) == Profiles.DefaultDir(missingBase),
                "profiles: resolving a base dir that does not exist returns the default dir, never throws");
            Assert.True(Profiles.SameDir(workDir, workDir + Path.DirectorySeparatorChar),
                "profiles: SameDir treats a trailing separator as the same dir");
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                Assert.True(Profiles.SameDir(workDir, workDir.ToUpperInvariant()),
                    "profiles: SameDir is case-insensitive on Windows and macOS");
            else
                Assert.True(!Profiles.SameDir(workDir, workDir.ToUpperInvariant()),
                    "profiles: SameDir is case-sensitive on Linux");
            Assert.True(Profiles.ActiveNameForDir(baseDir, workDir + Path.DirectorySeparatorChar) == "work",
                "profiles: ActiveNameForDir resolves a dir with a trailing slash");

            File.WriteAllText(Path.Combine(baseDir, "active-profile"), "gone");
            Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName,
                "profiles: a pointer to a missing profile falls back to default");

            Profiles.SetActive(baseDir, "work"); // the rename must follow the pointer only when it points here
            Profiles.Rename(baseDir, "work", "rest");
            Assert.True(!Directory.Exists(workDir) && Directory.Exists(Path.Combine(baseDir, "profiles", "rest")),
                "profiles: rename moves the directory");
            Assert.True(Profiles.ActiveName(baseDir) == "rest", "profiles: rename updates the pointer when active");
            Assert.Throws<InvalidOperationException>(() => Profiles.Rename(baseDir, Profiles.DefaultName, "x"));
            Assert.Throws<InvalidOperationException>(() => Profiles.Delete(baseDir, "rest"));
            Assert.Throws<InvalidOperationException>(() => Profiles.Delete(baseDir, Profiles.DefaultName));

            var spareDir = Profiles.Create(baseDir, "spare");
            Profiles.Delete(baseDir, "spare");
            Assert.True(!Directory.Exists(spareDir) && Profiles.List(baseDir).Count == 2,
                "profiles: a non-active profile is deleted");
            Assert.Throws<InvalidOperationException>(() => Profiles.SetActive(baseDir, "spare"));

            Assert.True(!Profiles.IsValidName(null) && !Profiles.IsValidName("") && !Profiles.IsValidName("default")
                && !Profiles.IsValidName("Default") && !Profiles.IsValidName(new string('a', 33))
                && !Profiles.IsValidName("a/b") && !Profiles.IsValidName("a\\b") && !Profiles.IsValidName("a\0b")
                && !Profiles.IsValidName(".") && !Profiles.IsValidName("..")
                && !Profiles.IsValidName("CON") && !Profiles.IsValidName("com1") && !Profiles.IsValidName("LPT9")
                && !Profiles.IsValidName("-x") && !Profiles.IsValidName(" x") && !Profiles.IsValidName("a b\n")
                && !Profiles.IsValidName("abc.") && !Profiles.IsValidName("con "),
                "profiles: invalid names are rejected (33+ chars, '.', '..', reserved device names, leading '-'/' ', newline, trailing '.' or ' ')");
            Assert.True(Profiles.IsValidName("Work-1") && Profiles.IsValidName("a.b") && Profiles.IsValidName("My Profile")
                && Profiles.IsValidName("a b") && Profiles.IsValidName(new string('a', 32)),
                "profiles: ordinary names pass (32 chars, dots, inner spaces)");

            var suffix = Profiles.InstanceSuffix(baseDir);
            Assert.True(suffix.Length == 17 && suffix[0] == '-' && suffix == Profiles.InstanceSuffix(baseDir),
                $"profiles: the instance suffix is stable and 16 hex chars ('{suffix}')");
            Assert.True(Profiles.InstanceSuffix(baseDir + "x") != suffix,
                "profiles: different dirs get different suffixes");
            Assert.True(Profiles.InstanceSuffix(baseDir + Path.DirectorySeparatorChar) == suffix
                && Profiles.InstanceSuffix(baseDir.ToUpperInvariant()) == suffix,
                "profiles: case- and separator-variant spellings of one dir share a suffix");

            Directory.CreateDirectory(Path.Combine(baseDir, "profiles", "default"));
            Assert.True(Profiles.List(baseDir).Count(e => !e.IsDefault) == 1,
                "profiles: a subdir literally named 'default' is skipped");

            // M3: only validly-named subdirs are listed, ordinal-sorted, the default entry first;
            // on Linux a and A are two profiles and both list, on Windows the second create throws
            var ordDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            try
            {
                Directory.CreateDirectory(ordDir);
                Profiles.Create(ordDir, "b");
                Profiles.Create(ordDir, "A");
                if (NamesIgnoreCase)
                {
                    Assert.Throws<InvalidOperationException>(() => Profiles.Create(ordDir, "a"));
                }
                else
                {
                    Profiles.Create(ordDir, "a");
                }
                if (!OperatingSystem.IsWindows()) // 'con' is a reserved device name; creating it is only safe off Windows
                    Directory.CreateDirectory(Path.Combine(ordDir, "profiles", "con"));
                var ord = Profiles.List(ordDir);
                if (OperatingSystem.IsWindows())
                    Assert.True(ord.Count == 3 && ord[0].IsDefault && ord[1].Name == "A" && ord[2].Name == "b",
                        "profiles: list is ordinal-sorted with the default first, invalid names skipped (Windows)");
                else if (OperatingSystem.IsMacOS()) // one 'A', and 'con' is an ordinary directory here
                    Assert.True(ord.Count == 3 && ord[0].IsDefault && ord[1].Name == "A" && ord[2].Name == "b",
                        "profiles: list is ordinal-sorted with the default first, invalid names skipped (macOS)");
                else
                    Assert.True(ord.Count == 4 && ord[0].IsDefault && ord[1].Name == "A" && ord[2].Name == "a" && ord[3].Name == "b",
                        "profiles: list is ordinal-sorted with the default first, invalid names skipped");
            }
            finally { try { Directory.Delete(ordDir, true); } catch (Exception) { } }

            // M2: name uniqueness is case-insensitive only on Windows; off it, case-variants coexist
            var caseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            try
            {
                Directory.CreateDirectory(caseDir);
                Profiles.Create(caseDir, "work");
                if (NamesIgnoreCase)
                {
                    Assert.Throws<InvalidOperationException>(() => Profiles.Create(caseDir, "Work"));
                }
                else
                {
                    var upper = Profiles.Create(caseDir, "Work");
                    Assert.True(Directory.Exists(upper)
                        && Profiles.DirOf(caseDir, "work") == Path.Combine(caseDir, "profiles", "work")
                        && Profiles.DirOf(caseDir, "Work") == upper,
                        "profiles: work and Work are two profiles off Windows, each resolving to its own dir");
                }
            }
            finally { try { Directory.Delete(caseDir, true); } catch (Exception) { } }

            // --profile launch arg (per-instance profile override)
            Assert.True(Profiles.ParseProfileArg(Array.Empty<string>()) is null
                && Profiles.ParseProfileArg(new[] { "--verbose", "-x" }) is null
                && Profiles.ParseProfileArg(new[] { "--profile" }) is null,
                "profiles: ParseProfileArg is null for empty, no-match and dangling args");
            Assert.True(Profiles.ParseProfileArg(new[] { "--profile", "rest" }) == "rest"
                && Profiles.ParseProfileArg(new[] { "--profile=rest" }) == "rest"
                && Profiles.ParseProfileArg(new[] { "--verbose", "--profile=rest", "extra" }) == "rest",
                "profiles: ParseProfileArg reads both forms and ignores other args");
            var restDir = Path.Combine(baseDir, "profiles", "rest");
            Assert.True(Profiles.DirOf(baseDir, "rest") == restDir
                && (NamesIgnoreCase ? Profiles.DirOf(baseDir, "REST") == restDir : Profiles.DirOf(baseDir, "REST") is null),
                "profiles: DirOf resolves the profile's dir (ignore-case on Windows and macOS)");
            Assert.True(Profiles.DirOf(baseDir, "missing") is null, "profiles: DirOf is null for a missing name");

            // the dir this run lives in (AppSettings.Dir) is protected even when it is not the
            // pointer-active profile, so a UI mistake can never delete/rename the live data dir
            var savedOverride = AppSettings.DirOverride;
            File.WriteAllText(Path.Combine(baseDir, "active-profile"), Profiles.DefaultName); // 'rest' not pointer-active
            try
            {
                AppSettings.DirOverride = restDir;
                Assert.Throws<InvalidOperationException>(() => Profiles.Delete(baseDir, "rest"));
                Assert.Throws<InvalidOperationException>(() => Profiles.Rename(baseDir, "rest", "moved"));
                Assert.True(Directory.Exists(restDir) && !Directory.Exists(Path.Combine(baseDir, "profiles", "moved")),
                    "profiles: the refused rename left the directory in place");
            }
            finally
            {
                AppSettings.DirOverride = savedOverride;
                Profiles.SetActive(baseDir, "rest"); // the surrounding checks expect the pointer back on 'rest'
            }

            // a profile whose dir guard another live instance holds cannot be deleted or renamed:
            // the recursive delete / move would destroy that instance's files
            var otherDir = Profiles.Create(baseDir, "other");
            using (var held = new InstanceGuard())
            {
                Assert.True(held.TryAcquire(otherDir), "profiles: a throwaway guard takes the other profile's dir");
                Assert.Throws<InvalidOperationException>(() => Profiles.Delete(baseDir, "other"));
                Assert.Throws<InvalidOperationException>(() => Profiles.Rename(baseDir, "other", "x"));
                Assert.True(Directory.Exists(otherDir), "profiles: the held profile's directory survives the refused delete/rename");
            }

            // Program.Main's precedence as pure calls: env home > --profile arg > active-profile pointer
            var argName = Profiles.ParseProfileArg(new[] { "--profile=rest" });
            var argDir = argName is null ? null : Profiles.DirOf(baseDir, argName);
            File.WriteAllText(Path.Combine(baseDir, "active-profile"), Profiles.DefaultName); // pointer disagrees with the arg
            Assert.True(argDir == restDir && Profiles.ResolveActiveDir(null, baseDir) == Profiles.DefaultDir(baseDir)
                && (argDir ?? Profiles.ResolveActiveDir(null, baseDir)) == restDir,
                "profiles: Main precedence - the --profile arg wins over the pointer, default resolves to profiles/default");
            Assert.True(Profiles.ResolveActiveDir("/env/home", baseDir) == "/env/home",
                "profiles: Main precedence - the env home wins over the arg");

            // #0039: the profile dir must travel via DirOverride, never by overwriting HAKATA_HOME,
            // or Profiles.BaseDir starts returning the active profile's own directory
            var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
            try
            {
                Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
                AppSettings.DirOverride = Path.Combine(baseDir, "profiles", "rest");
                Assert.True(AppSettings.Dir == AppSettings.DirOverride,
                    "profiles: DirOverride wins for AppSettings.Dir (#0039)");
                Assert.True(Profiles.BaseDir == baseDir,
                    "profiles: DirOverride does not leak into Profiles.BaseDir (#0039)");
                AppSettings.DirOverride = null;
                Assert.True(AppSettings.Dir == baseDir, "profiles: clearing DirOverride restores the env home");
            }
            finally
            {
                AppSettings.DirOverride = null;
                Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            }
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task InstanceGuardCases()
    {
        var root = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var dirA = Path.Combine(root, "a");
        var dirB = Path.Combine(root, "b");
        var dirC = Path.Combine(root, "c");
        var g1 = new InstanceGuard();
        var g2 = new InstanceGuard();
        var g3 = new InstanceGuard();
        try
        {
            Assert.True(g1.TryAcquire(dirA) && g1.CurrentDir == dirA,
                "instance guard: first acquire succeeds and tracks the dir");
            Assert.True(!g1.TryAcquire(dirA) && g1.CurrentDir == dirA,
                "instance guard: re-acquiring the held dir fails in-process and keeps the guard");
            Assert.True(!g2.TryAcquire(dirA), "instance guard: another guard cannot take the held dir");
            Assert.True(g2.TryAcquire(dirB) && g2.CurrentDir == dirB,
                "instance guard: another guard takes a free dir");
            Assert.True(!g1.TrySwitch(dirB) && g1.CurrentDir == dirA,
                "instance guard: switching to a taken dir fails and the old guard stays");
            Assert.True(g1.TrySwitch(dirC) && g1.CurrentDir == dirC,
                "instance guard: switching to a free dir succeeds");
            Assert.True(g1.TrySwitch(dirC + Path.DirectorySeparatorChar) && g1.CurrentDir == dirC
                && !g2.TryAcquire(dirC) && g2.CurrentDir == dirB,
                "instance guard: TrySwitch to the same dir with a trailing slash is a true no-op (guard kept)");
            Assert.True(g3.TryAcquire(dirA) && g3.CurrentDir == dirA,
                "instance guard: the dir released by the switch is free again");
            Assert.True(!g2.TrySwitch(dirC) && g2.CurrentDir == dirB,
                "instance guard: switching to a dir now held elsewhere fails and keeps the old guard");
            if (OperatingSystem.IsWindows())
                Assert.True(g1.ShowEvent is not null, "instance guard: Windows exposes the show event");
            else
                Assert.True(g1.ShowEvent is null, "instance guard: non-Windows has no show event");
            g1.Release();
            Assert.True(g1.CurrentDir is null && g1.ShowEvent is null, "instance guard: release clears the state");
            Assert.True(g3.TryAcquire(dirC), "instance guard: release frees the dir for another guard");
            var dirD = Path.Combine(root, "d");
            Assert.True(!InstanceGuard.IsHeld(dirD), "IsHeld: a missing dir reports free");
            // g2 holds dirB, g3 holds dirC, dirA was released by g3's acquire
            Assert.True(InstanceGuard.IsHeld(dirB) && InstanceGuard.IsHeld(dirC) && !InstanceGuard.IsHeld(dirA),
                "IsHeld: held dirs report held, a free dir does not");
            g2.Release();
            Assert.True(!InstanceGuard.IsHeld(dirB), "IsHeld: a released dir reports free");
            // M15: a profile dir created at acquire is owner-only from the start, before app.lock lands
            var dirE = Path.Combine(root, "e");
            Assert.True(g2.TryAcquire(dirE) && g2.CurrentDir == dirE,
                "instance guard: acquire creates and takes a fresh dir");
            if (!OperatingSystem.IsWindows())
            {
                Assert.True(File.GetUnixFileMode(dirE) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                    "instance guard: a freshly created profile dir is 0700 off Windows");
                Assert.True(File.GetUnixFileMode(Path.Combine(dirE, "app.lock")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    "instance guard: app.lock is created 0600 off Windows");
            }
            // #0053: two launches racing on a fresh dir - the loser must never delete the winner's
            // dir (its app.lock and data); only a still-empty dir the loser created may be dropped
            for (var i = 0; i < 30; i++)
            {
                var raceDir = Path.Combine(root, "race" + i);
                using var a = new InstanceGuard();
                using var b = new InstanceGuard();
                var t1 = Task.Run(() => a.TryAcquire(raceDir));
                var t2 = Task.Run(() => b.TryAcquire(raceDir));
                var r1 = await t1;
                var r2 = await t2;
                // app.lock is the off-Windows guard; Windows guards by named mutex, so the lock
                // file only exists there (the loser-deletes-the-dir hazard is the off-Windows
                // Directory.Delete cleanup path)
                Assert.True(r1 != r2
                      && (OperatingSystem.IsWindows() || File.Exists(Path.Combine(raceDir, "app.lock")))
                      && InstanceGuard.IsHeld(raceDir),
                    "instance guard: a racing loser never deletes the winner's lock (#0053)");
            }
        }
        finally
        {
            g1.Dispose(); g2.Dispose(); g3.Dispose();
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    /// <summary>The active-profile pointer is read capped on the open handle: a normal pointer
    /// resolves the named profile, while an oversized, symlinked, non-UTF-8 or otherwise
    /// unreadable pointer falls back to the default profile without being read whole.</summary>
    [Fact]
    public void PointerReadCaps()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var pointer = Path.Combine(baseDir, "active-profile");
        try
        {
            Directory.CreateDirectory(baseDir);
            Profiles.Create(baseDir, "A");
            const int cap = Profiles.MaxPointerBytes;

            // a normal pointer (with trailing newline) resolves the named profile
            File.WriteAllText(pointer, "A\n");
            Assert.True(Profiles.ActiveName(baseDir) == "A" && Profiles.ResolveActiveDir(null, baseDir) == Profiles.DirOf(baseDir, "A"),
                "profile pointer: a normal pointer resolves the named profile");

            // exactly at the cap (name padded with spaces, trimmed on read) still reads and resolves
            File.WriteAllText(pointer, "A" + new string(' ', cap - 1));
            Assert.True(new FileInfo(pointer).Length == cap && Profiles.ActiveName(baseDir) == "A",
                "profile pointer: a pointer exactly at the cap still reads and resolves");

            // one byte over the cap: refused before any buffer is sized, default fallback
            File.WriteAllText(pointer, "A" + new string(' ', cap));
            Assert.True(new FileInfo(pointer).Length == cap + 1 && Profiles.ActiveName(baseDir) == Profiles.DefaultName
                && Profiles.ResolveActiveDir(null, baseDir) == Profiles.DefaultDir(baseDir),
                "profile pointer: a pointer over the cap falls back to the default without being read");
            Assert.Throws<InvalidDataException>(() => StoreFile.ReadAllTextCapped(pointer, cap));

            // a non-UTF-8 pointer within the cap reads as garbage and falls back like an unknown name
            File.WriteAllBytes(pointer, [0xFF, 0xFE, 0x00, 0x41]);
            Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName,
                "profile pointer: a non-UTF-8 pointer falls back to the default");

            // a pointer naming a profile that does not exist falls back (unchanged behavior)
            File.WriteAllText(pointer, "Z");
            Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName,
                "profile pointer: a pointer naming a missing profile falls back to the default");

            // a symlink to an oversized file is capped too: the open handle's length follows the link
            if (!OperatingSystem.IsWindows())
            {
                var big = Path.Combine(baseDir, "big.bin");
                using (var fs = File.Create(big)) fs.SetLength(8L * 1024 * 1024);
                File.Delete(pointer);
                File.CreateSymbolicLink(pointer, big);
                Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName
                    && Profiles.ResolveActiveDir(null, baseDir) == Profiles.DefaultDir(baseDir),
                    "profile pointer: a symlinked pointer to an oversized file falls back to the default");
                File.Delete(pointer);
            }

            // a directory in place of the pointer is not a readable file: default fallback
            // (on Windows the symlink case above is skipped, so the pointer file still exists here)
            if (File.Exists(pointer)) File.Delete(pointer);
            Directory.CreateDirectory(pointer);
            Assert.True(Profiles.ActiveName(baseDir) == Profiles.DefaultName,
                "profile pointer: a directory in place of the pointer falls back to the default");
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ProfilesViewModelFailedRenameKeepsSelection()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            Directory.CreateDirectory(baseDir);
            Profiles.Create(baseDir, "Alpha");
            Profiles.Create(baseDir, "Beta");
            AppSettings.DirOverride = Profiles.DirOf(baseDir, Profiles.DefaultName);

            var vm = new ProfilesViewModel();
            var alpha = vm.Rows.First(r => r.Name == "Alpha");
            vm.Selected = alpha;
            vm.RenameName = "Beta"; // collision -> Profiles.Rename throws
            vm.RenameCommand.Execute(null);

            Assert.True(vm.StatusIsError, "failed rename must report an error");
            Assert.Equal("Alpha", vm.Selected?.Name);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProfilesViewModelUxStateAndValidation()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            Directory.CreateDirectory(baseDir);
            Profiles.Create(baseDir, "Work");
            AppSettings.DirOverride = Profiles.DirOf(baseDir, Profiles.DefaultName);

            var vm = new ProfilesViewModel();
            Assert.Equal("2 profiles", vm.ProfileCountText);

            // default is currently running here
            var def = vm.Rows.First(r => r.Name == Profiles.DefaultName);
            vm.Selected = def;
            Assert.False(vm.CanSwitchSelected);
            Assert.False(vm.CanModifySelected);
            Assert.False(vm.CanDeleteSelected);
            Assert.True(vm.ShowCannotModify);
            Assert.Contains("built-in", vm.CannotModifyReason);
            Assert.Equal("Active in this window", def.Subtitle);

            // Work is free and can be switched to, renamed, or deleted
            var work = vm.Rows.First(r => r.Name == "Work");
            vm.Selected = work;
            Assert.True(vm.CanSwitchSelected);
            Assert.True(vm.CanOpenNewSelected);
            Assert.True(vm.CanModifySelected);
            Assert.True(vm.CanDeleteSelected);
            Assert.False(vm.ShowCannotModify);
            Assert.Equal("Custom workspace", work.Subtitle);

            // live validation on NewName
            vm.NewName = "Work";
            Assert.True(vm.HasNewNameHint);
            Assert.False(vm.CanCreateNew);
            Assert.Contains("already exists", vm.NewNameHint);

            vm.NewName = "..";
            Assert.True(vm.HasNewNameHint);
            Assert.False(vm.CanCreateNew);

            vm.NewName = "Personal";
            Assert.False(vm.HasNewNameHint);
            Assert.True(vm.CanCreateNew);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void ProfilesPageAndPickerSelectionWorks()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            Directory.CreateDirectory(baseDir);
            Profiles.Create(baseDir, "Work");
            AppSettings.DirOverride = Profiles.DirOf(baseDir, Profiles.DefaultName);

            var page = new Hakata.Views.Settings.ProfilesPage();
            var vm = new ProfilesViewModel();
            page.DataContext = vm;
            var host = new Avalonia.Controls.Window { Content = page, Width = 800, Height = 600 };
            host.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var list = page.FindControl<Avalonia.Controls.ListBox>("ProfileList");
            Assert.NotNull(list);
            Assert.Equal(2, list.ItemCount);
            Assert.Equal(Profiles.DefaultName, (list.SelectedItem as ProfilesViewModel.ProfileRow)?.Name);

            list.SelectedIndex = 1;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("Work", vm.Selected?.Name);
            Assert.Equal("Work", page.RenameProfileBox.Text);
            host.Close();

            // MainHeader profile menu populates choices and updates label
            var header = new Hakata.Views.Main.MainHeader();
            var headerHost = new Window { Content = header, Width = 800, Height = 100 };
            headerHost.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var profileBtn = header.FindControl<Button>("ProfileButton");
            var menuList = header.FindControl<ItemsControl>("ProfileMenuList");
            Assert.NotNull(profileBtn);
            Assert.NotNull(menuList);
            profileBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var items = Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyList<Hakata.ViewModels.ProfileMenuChoice>>(menuList.ItemsSource);
            Assert.Equal(2, items.Count);
            Assert.Contains(items, c => c.Name == Profiles.DefaultName && c.IsCurrent);
            Assert.Contains(items, c => c.Name == "Work" && !c.IsCurrent);
            headerHost.Close();
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnifiedProfileEncryptionAndSeamlessMigration()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            var dir = Profiles.Create(baseDir, "SecureWork");
            AppSettings.DirOverride = dir;

            // 1. Legacy plaintext settings.json migrates silently on first Load()
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(settingsPath,
                "{\"Providers\":[{\"Name\":\"legacy\",\"BaseUrl\":\"https://api.example/v1\",\"ApiKey\":\"sk-legacy\",\"Model\":\"gpt-test\"}],\"StandardModel\":\"gpt-test\"}");
            Assert.False(HistoryCrypto.IsEncryptedAt(settingsPath), "precondition: legacy settings.json starts as plaintext");

            var migrated = SettingsService.Load();
            Assert.False(migrated.PersistenceDisabled);
            Assert.Single(migrated.Providers);
            Assert.Equal("sk-legacy", migrated.Providers[0].ApiKey);
            Assert.True(HistoryCrypto.IsEncryptedAt(settingsPath), "migration: settings.json is silently encrypted on Load");
            Assert.True(File.Exists(HistoryCrypto.KeyPath(dir)), "migration: profile key file is created");

            // Reloading encrypted settings.json works transparently without user intervention
            var reloaded = SettingsService.Load();
            Assert.False(reloaded.PersistenceDisabled);
            Assert.Equal("sk-legacy", reloaded.Providers[0].ApiKey);

            // 2. Password-protecting the profile locks both settings.json and history.db under one key
            var dek = HistoryCrypto.LoadKey(dir)!;
            Assert.NotNull(dek);
            var wrapped = HistoryCrypto.WrapPassword(dek, "pass-1234");
            File.WriteAllText(HistoryCrypto.KeyPath(dir), wrapped);

            // Without unlocking, SettingsService.Load() refuses to read or overwrite
            var locked = SettingsService.Load();
            Assert.True(locked.PersistenceDisabled);
            Assert.Empty(locked.Providers);
            Assert.True(HistoryCrypto.IsEncryptedAt(settingsPath));

            // With the unwrapped DEK, settings.json loads cleanly
            var unwrapped = HistoryCrypto.UnwrapPassword(wrapped, "pass-1234");
            Assert.NotNull(unwrapped);
            var unlocked = SettingsService.Load(unwrapped);
            Assert.False(unlocked.PersistenceDisabled);
            Assert.Equal("sk-legacy", unlocked.Providers[0].ApiKey);

            // 3. Resetting a locked non-running profile (including default) wipes all encrypted files
            var defDir = Profiles.DefaultDir(baseDir);
            Directory.CreateDirectory(defDir);
            var defDek = HistoryCrypto.LoadOrCreateKey(defDir)!;
            File.WriteAllText(HistoryCrypto.KeyPath(defDir), HistoryCrypto.WrapPassword(defDek, "def-pass"));
            File.WriteAllBytes(Path.Combine(defDir, "settings.json"), HistoryCrypto.Encrypt(defDek, "{}"u8.ToArray()));
            File.WriteAllBytes(Path.Combine(defDir, "history.db"), HistoryCrypto.Encrypt(defDek, "db"u8.ToArray()));

            Profiles.Reset(baseDir, Profiles.DefaultName);
            Assert.True(Directory.Exists(defDir));
            Assert.False(File.Exists(HistoryCrypto.KeyPath(defDir)));
            Assert.False(File.Exists(Path.Combine(defDir, "settings.json")));
            Assert.False(File.Exists(Path.Combine(defDir, "history.db")));

            // Resetting the currently running profile is refused
            Assert.Throws<InvalidOperationException>(() => Profiles.Reset(baseDir, "SecureWork"));

            // 4. Setting a password on a running profile keeps SettingsService.Save working
            File.WriteAllBytes(HistoryCrypto.KeyPath(dir), HistoryCrypto.MachineKeyFileBytes(dek));
            var svcSettings = SettingsService.Load();
            var svc = new SettingsService(svcSettings);
            var runningKey = HistoryCrypto.LoadOrCreateKey(dir)!;
            File.WriteAllText(HistoryCrypto.KeyPath(dir), HistoryCrypto.WrapPassword(runningKey, "pw-running"));
            svc.AdoptKey(runningKey);
            svc.Save();
            Assert.True(HistoryCrypto.IsEncryptedAt(settingsPath));

            // 5. EncryptPlaintextIfPresent encrypts legacy plaintext settings on non-running profiles
            var extraDir = Profiles.Create(baseDir, "LegacyNonRunning");
            var extraSettings = Path.Combine(extraDir, "settings.json");
            File.WriteAllText(extraSettings, "{\"StandardModel\":\"m1\"}");
            var extraKey = HistoryCrypto.LoadOrCreateKey(extraDir)!;
            SettingsService.EncryptPlaintextIfPresent(extraDir, extraKey);
            Assert.True(HistoryCrypto.IsEncryptedAt(extraSettings));

            // 6. Cloning copies settings & API keys with a fresh independent key and no history/password
            File.WriteAllBytes(Path.Combine(dir, "history.db"), HistoryCrypto.Encrypt(runningKey, "secret-history"u8.ToArray()));
            Assert.Throws<InvalidOperationException>(() => Profiles.CloneSettings(baseDir, "SecureWork", "ClonedLocked"));
            var clonedDir = Profiles.CloneSettings(baseDir, "SecureWork", "ClonedWork", sourceDek: runningKey);
            Assert.True(File.Exists(Path.Combine(clonedDir, "settings.json")));
            Assert.False(File.Exists(Path.Combine(clonedDir, "history.db")), "clone must not copy translation history");
            Assert.False(HistoryCrypto.IsPasswordKeyFile(clonedDir), "clone must not copy password protection");
            var clonedKey = HistoryCrypto.LoadKey(clonedDir)!;
            Assert.NotNull(clonedKey);
            Assert.False(clonedKey.SequenceEqual(runningKey), "clone must generate a fresh independent DEK");
            AppSettings.DirOverride = clonedDir;
            var clonedLoaded = SettingsService.Load();
            Assert.Single(clonedLoaded.Providers);
            Assert.Equal("sk-legacy", clonedLoaded.Providers[0].ApiKey);

            // 7. ProfilesViewModel clone workflow suggests a free name and creates the clone
            var vm = new ProfilesViewModel();
            vm.Selected = vm.Rows.First(r => r.Name == "ClonedWork");
            vm.StartCloneCommand.Execute(null);
            Assert.True(vm.IsCloning);
            Assert.Equal("ClonedWork copy", vm.CloneName);
            vm.CloneCommand.Execute(null);
            Assert.False(vm.IsCloning);
            Assert.False(vm.StatusIsError);
            Assert.Equal("ClonedWork copy", vm.Selected?.Name);
            Assert.True(Directory.Exists(Profiles.DirOf(baseDir, "ClonedWork copy")!));
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void ProfilesViewModelBulkDeleteReconcilesSelectionDisarmsOnRefreshAndPluralizes()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            Directory.CreateDirectory(Profiles.DefaultDir(baseDir));
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);
            Profiles.Create(baseDir, "Work");
            Profiles.Create(baseDir, "Temp");

            var vm = new ProfilesViewModel();
            var defRow = vm.Rows.First(r => r.IsDefault);
            var workRow = vm.Rows.First(r => r.Name == "Work");

            // Select Default (skipped) + Work (1 deletable): first click arms with singular prompt.
            vm.SetSelection([defRow, workRow]);
            Assert.True(vm.IsMultiSelected);
            Assert.True(vm.CanBulkDelete);
            vm.BulkDeleteCommand.Execute(null);
            Assert.True(vm.BulkDeleteArmed);
            Assert.Contains("1 profile ", vm.Status);

            // Refresh must disarm BulkDeleteArmed just like DeleteArmed.
            vm.Refresh();
            Assert.False(vm.BulkDeleteArmed);
            Assert.True(vm.IsMultiSelected);

            // Confirm delete removes Work, reconciles multi selection, disarms, and uses singular grammar.
            vm.BulkDeleteCommand.Execute(null);
            Assert.True(vm.BulkDeleteArmed);
            vm.BulkDeleteCommand.Execute(null);
            Assert.False(vm.BulkDeleteArmed);
            Assert.False(vm.IsMultiSelected);
            Assert.True(vm.ShowInspector);
            Assert.Equal("Deleted 1 profile, skipped 1", vm.Status);
            Assert.DoesNotContain(vm.Rows, r => r.Name == "Work");
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InstanceGuardStagedSwitchKeepsOldGuardUntilCommit()
    {
        var root = Path.Combine(Path.GetTempPath(), "hakata-guard-staged-" + Guid.NewGuid().ToString("n"));
        var dirA = Path.Combine(root, "a");
        var dirB = Path.Combine(root, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        using var guard = new InstanceGuard();
        try
        {
            Assert.True(guard.TryAcquire(dirA));
            Assert.True(InstanceGuard.IsHeld(dirA));

            // Begin switch to B: BOTH A and B must be held simultaneously until commit/rollback.
            using (var pending = guard.TryBeginSwitch(dirB))
            {
                Assert.NotNull(pending);
                Assert.True(InstanceGuard.IsHeld(dirA));
                Assert.True(InstanceGuard.IsHeld(dirB));
                using var rival = new InstanceGuard();
                Assert.False(rival.TryAcquire(dirA));
                Assert.False(rival.TryAcquire(dirB));
            }

            // Disposing pending without commit releases B while keeping A held.
            Assert.True(InstanceGuard.IsHeld(dirA));
            Assert.False(InstanceGuard.IsHeld(dirB));
            Assert.Equal(Profiles.CanonicalDir(dirA), guard.CurrentDir);

            // Commit transfers ownership to B and releases A.
            using (var pending = guard.TryBeginSwitch(dirB))
            {
                Assert.NotNull(pending);
                guard.CommitSwitch(pending!);
            }
            Assert.False(InstanceGuard.IsHeld(dirA));
            Assert.True(InstanceGuard.IsHeld(dirB));
            Assert.Equal(Profiles.CanonicalDir(dirB), guard.CurrentDir);
        }
        finally
        {
            guard.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void AppServicesDisposesHistoryClonesDekAndDoesNotCaptureTransientPopups()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-di-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        Directory.CreateDirectory(dir);
        AppSettings.DirOverride = dir;
        try
        {
            var callerDek = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(callerDek);
            var originalDek = (byte[])callerDek.Clone();

            var sp = AppServices.Create(callerDek);
            var history = sp.GetRequiredService<History>();
            var settingsService = sp.GetRequiredService<SettingsService>();
            var quickFactory = sp.GetRequiredService<Func<QuickTranslateWindow>>();
            var settingsFactory = sp.GetRequiredService<Func<SettingsWindow>>();

            // History and SettingsService own independent clones; caller's buffer is untouched.
            Assert.NotNull(history.DataKey);
            Assert.False(ReferenceEquals(callerDek, history.DataKey));
            Assert.Equal(originalDek, callerDek);

            // Transient popup/dialog factories must not register VMs in root ServiceProvider._disposables.
            var weakVm = CreateAndDisposePopup(quickFactory);
            var weakSettingsVm = CreateAndDisposeSettings(settingsFactory);
            // Evict any Avalonia headless last-focused/last-active window slot before checking GC.
            FlushHeadlessWindowSlot();
            for (var i = 0; i < 6 && (weakVm.IsAlive || weakSettingsVm.IsAlive); i++)
            {
                if (i > 0) System.Threading.Thread.Sleep(50);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            }
            Assert.False(weakVm.IsAlive, "QuickTranslateViewModel must not be pinned by root ServiceProvider");
            Assert.False(weakSettingsVm.IsAlive, "SettingsViewModel must not be pinned by root ServiceProvider");

            // Disposing ServiceProvider disposes History (zeroing its DataKey) without corrupting callerDek.
            sp.Dispose();
            Assert.Null(history.DataKey);
            Assert.Equal(originalDek, callerDek);

            // Disposing History alone must not zero SettingsService's DEK copy.
            var sp2 = AppServices.Create(callerDek);
            var h2 = sp2.GetRequiredService<History>();
            var s2 = sp2.GetRequiredService<SettingsService>();
            h2.Dispose();
            s2.Save(); // must still encrypt using its own unzeroed DEK copy
            Assert.True(File.Exists(Path.Combine(dir, "settings.json")));
            sp2.Dispose();
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference CreateAndDisposePopup(Func<QuickTranslateWindow> factory)
        {
            var w = factory();
            var vm = (QuickTranslateViewModel)w.DataContext!;
            var weak = new WeakReference(vm);
            w.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            w.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            return weak;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void FlushHeadlessWindowSlot()
        {
            var dummy = new Avalonia.Controls.Window();
            dummy.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            dummy.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference CreateAndDisposeSettings(Func<SettingsWindow> factory)
        {
            var w = factory();
            var vm = (SettingsViewModel)w.DataContext!;
            var weak = new WeakReference(vm);
            w.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            w.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            return weak;
        }
    }

    sealed class StubProfileSwitcher(ProfileSwitchResult result) : IProfileSwitcher
    {
        public bool IsSwitching => false;
        public Task<ProfileSwitchResult> SwitchProfileAsync(string name) => Task.FromResult(result);
    }

    [AvaloniaFact]
    public async Task ProfilesViewModelCancelledSwitchShowsNoErrorAndFailedSwitchShowsError() => await WithTempHomeAsync(async _ =>
    {
        var baseDir = Profiles.BaseDir;
        Profiles.Create(baseDir, "other");

        var cancelSwitcher = new StubProfileSwitcher(ProfileSwitchResult.Cancelled);
        var vmCancel = new ProfilesViewModel(cancelSwitcher);
        var otherRow = Assert.Single(vmCancel.Rows, r => r.Name == "other");
        await vmCancel.SwitchToCommand.ExecuteAsync(otherRow);
        Assert.False(vmCancel.StatusIsError);
        Assert.Equal("", vmCancel.Status);

        var failSwitcher = new StubProfileSwitcher(ProfileSwitchResult.Failed);
        var vmFail = new ProfilesViewModel(failSwitcher);
        var otherRow2 = Assert.Single(vmFail.Rows, r => r.Name == "other");
        await vmFail.SwitchToCommand.ExecuteAsync(otherRow2);
        Assert.True(vmFail.StatusIsError);
        Assert.Equal(Loc.T("SettingsVM_Profiles_SwitchFailed"), vmFail.Status);
    });

    [AvaloniaFact]
    public void ProfilesViewModelRenameValidationAndLocalizedErrors() => WithTempHome(baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            Profiles.Create(baseDir, "Alpha");
            Profiles.Create(baseDir, "Beta");
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);

            var vm = new ProfilesViewModel();
            var page = new ProfilesPage { DataContext = vm };
            var host = new Window { Content = page, Width = 800, Height = 600 };
            host.Show();
            Pump(4);
            try
            {
                var renameBtn = page.FindControl<IconButton>("RenameProfileButton")!;

                // Default profile cannot be renamed and has no rename validation hint.
                vm.Selected = vm.Rows.First(r => r.IsDefault);
                Assert.False(vm.CanRenameSelected);
                Assert.False(vm.HasRenameNameHint);
                Assert.Equal("", vm.RenameNameHint);
                Assert.False(renameBtn.IsEnabled);

                // Selecting Alpha initializes RenameName = "Alpha": unchanged name disables Rename without noisy hint.
                vm.Selected = vm.Rows.First(r => r.Name == "Alpha");
                Assert.Equal("Alpha", vm.RenameName);
                Assert.False(vm.CanRenameSelected);
                Assert.False(vm.HasRenameNameHint);
                Assert.False(renameBtn.IsEnabled);

                // Empty name disables Rename without hint.
                vm.RenameName = "  ";
                Assert.False(vm.CanRenameSelected);
                Assert.False(vm.HasRenameNameHint);
                Assert.False(renameBtn.IsEnabled);

                // Colliding name shows localized NameAlreadyExists hint and disables Rename button.
                vm.RenameName = "Beta";
                Assert.False(vm.CanRenameSelected);
                Assert.True(vm.HasRenameNameHint);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameAlreadyExists", "Beta"), vm.RenameNameHint);
                Assert.False(renameBtn.IsEnabled);

                // Direct RenameCommand invocation reports localized collision error and keeps selection.
                vm.RenameCommand.Execute(null);
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameAlreadyExists", "Beta"), vm.Status);
                Assert.Equal("Alpha", vm.Selected?.Name);

                // Invalid name shows localized NameInvalid hint and direct command reports localized error.
                vm.RenameName = "CON";
                Assert.False(vm.CanRenameSelected);
                Assert.True(vm.HasRenameNameHint);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameInvalid"), vm.RenameNameHint);
                Assert.False(renameBtn.IsEnabled);
                vm.RenameCommand.Execute(null);
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameInvalid"), vm.Status);
                Assert.Equal("Alpha", vm.Selected?.Name);

                // Valid unused name enables Rename button and clears hint.
                vm.RenameName = "Gamma";
                Assert.True(vm.CanRenameSelected);
                Assert.False(vm.HasRenameNameHint);
                Assert.True(renameBtn.IsEnabled);

                // CreateCommand reports localized errors for invalid and duplicate names.
                vm.NewName = "Beta";
                vm.CreateCommand.Execute(null);
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameAlreadyExists", "Beta"), vm.Status);

                vm.NewName = "..";
                vm.CreateCommand.Execute(null);
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameInvalid"), vm.Status);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
            AppSettings.DirOverride = savedOverride;
        }
    });

    [AvaloniaFact]
    public async Task ProfilesPageCloneNonRunningAndProtectedProfiles() => await WithTempHomeAsync(async baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        var prevLang = Loc.Instance.CurrentCode;
        HistoryCrypto.ResetUnlockAttempts();
        try
        {
            Loc.Instance.Apply("en");
            Directory.CreateDirectory(Profiles.DefaultDir(baseDir));
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);

            // 1. Unprotected non-running source with settings + history.db.
            var unprotDir = Profiles.Create(baseDir, "SourceUnprotected");
            var unprotKey = HistoryCrypto.LoadOrCreateKey(unprotDir)!;
            SettingsService.WriteEncryptedSettings(Path.Combine(unprotDir, "settings.json"), unprotKey, new AppSettings
            {
                Providers = [new ProviderConfig { Name = "P1", BaseUrl = "https://api.example.com/v1", ApiKey = "sk-unprot", Model = "m1" }],
                StandardModel = "m1",
            });
            File.WriteAllBytes(Path.Combine(unprotDir, "history.db"), HistoryCrypto.Encrypt(unprotKey, "hist-unprot"u8.ToArray()));

            // 2. Password-protected non-running source with settings + history.db.
            var protDir = Profiles.Create(baseDir, "SourceProtected");
            var protKey = HistoryCrypto.LoadOrCreateKey(protDir)!;
            SettingsService.WriteEncryptedSettings(Path.Combine(protDir, "settings.json"), protKey, new AppSettings
            {
                Providers = [new ProviderConfig { Name = "P2", BaseUrl = "https://api.example.com/v1", ApiKey = "sk-prot", Model = "m2" }],
                StandardModel = "m2",
            });
            File.WriteAllText(HistoryCrypto.KeyPath(protDir), HistoryCrypto.WrapPassword(protKey, "secret-pw"));
            File.WriteAllBytes(Path.Combine(protDir, "history.db"), HistoryCrypto.Encrypt(protKey, "hist-prot"u8.ToArray()));

            // 3. Rival-locked non-running profile.
            var rivalDir = Profiles.Create(baseDir, "RivalLocked");

            var vm = new ProfilesViewModel();
            var page = new ProfilesPage { DataContext = vm };
            using var history = new History(Profiles.DefaultDir(baseDir));
            var svc = new SettingsService(new AppSettings());
            var host = new Window { Content = page, Width = 800, Height = 600 };
            page.Initialize(history, svc, host);
            host.Show();
            Pump(4);
            try
            {
                // Unprotected non-running clone succeeds without self-lock contention and releases source guard cleanly.
                vm.Selected = vm.Rows.First(r => r.Name == "SourceUnprotected");
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "ClonedUnprotected";
                await page.ExecuteCloneAsync();

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.False(vm.IsCloning);
                Assert.Equal("ClonedUnprotected", vm.Selected?.Name);
                Assert.False(vm.Rows.First(r => r.Name == "SourceUnprotected").Running);
                var clonedUnprotDir = Profiles.DirOf(baseDir, "ClonedUnprotected")!;
                Assert.True(File.Exists(Path.Combine(clonedUnprotDir, "settings.json")));
                Assert.False(File.Exists(Path.Combine(clonedUnprotDir, "history.db")));
                Assert.False(HistoryCrypto.IsPasswordKeyFile(clonedUnprotDir));
                AppSettings.DirOverride = clonedUnprotDir;
                var loadedUnprot = SettingsService.Load();
                Assert.Equal("sk-unprot", Assert.Single(loadedUnprot.Providers).ApiKey);
                AppSettings.DirOverride = Profiles.DefaultDir(baseDir);

                // Invalid or duplicate clone target name is rejected BEFORE opening PasswordWindow.
                vm.Selected = vm.Rows.First(r => r.Name == "SourceProtected");
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "ClonedUnprotected";
                await page.ExecuteCloneAsync();
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameAlreadyExists", "ClonedUnprotected"), vm.Status);
                Assert.Empty(host.OwnedWindows);

                vm.CloneName = "  ";
                await page.ExecuteCloneAsync();
                Assert.True(vm.StatusIsError);
                Assert.Equal(Loc.T("SettingsVM_Profiles_NameInvalid"), vm.Status);
                Assert.Empty(host.OwnedWindows);

                // Password-protected non-running clone prompts PasswordWindow, unlocks, and clones with a fresh key.
                vm.CloneName = "ClonedProtected";
                var cloneTask = page.ExecuteCloneAsync();
                PasswordWindow? pwdWin = null;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && (pwdWin = host.OwnedWindows.OfType<PasswordWindow>().FirstOrDefault()) is null)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20);
                }
                Assert.NotNull(pwdWin);
                pwdWin!.FindControl<TextBox>("PasswordBox")!.Text = "secret-pw";
                pwdWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (DateTime.UtcNow < deadline && !cloneTask.IsCompleted)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20);
                }
                Assert.True(cloneTask.IsCompleted, "protected profile clone should complete after password submission");
                await cloneTask;

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.False(vm.IsCloning);
                Assert.Equal("ClonedProtected", vm.Selected?.Name);
                var clonedProtDir = Profiles.DirOf(baseDir, "ClonedProtected")!;
                Assert.True(File.Exists(Path.Combine(clonedProtDir, "settings.json")));
                Assert.False(File.Exists(Path.Combine(clonedProtDir, "history.db")));
                Assert.False(HistoryCrypto.IsPasswordKeyFile(clonedProtDir));
                var freshDek = HistoryCrypto.LoadKey(clonedProtDir);
                Assert.NotNull(freshDek);
                Assert.False(freshDek!.SequenceEqual(protKey));
                AppSettings.DirOverride = clonedProtDir;
                var loadedProt = SettingsService.Load();
                Assert.Equal("sk-prot", Assert.Single(loadedProt.Providers).ApiKey);
                AppSettings.DirOverride = Profiles.DefaultDir(baseDir);

                // Real rival-instance locks remain rejected both in Profiles.CloneSettings and ProfilesPage.ExecuteCloneAsync.
                using var rival = new InstanceGuard();
                Assert.True(rival.TryAcquire(rivalDir));
                Assert.Throws<InvalidOperationException>(() => Profiles.CloneSettings(baseDir, "RivalLocked", "RivalCopy"));

                vm.Selected = vm.Rows.First(r => r.Name == "RivalLocked");
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "RivalCopy";
                await page.ExecuteCloneAsync();
                Assert.True(vm.StatusIsError);
                Assert.Null(Profiles.DirOf(baseDir, "RivalCopy"));
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            HistoryCrypto.ResetUnlockAttempts();
            Loc.Instance.Apply(prevLang);
            AppSettings.DirOverride = savedOverride;
        }
    });

    [AvaloniaFact]
    public async Task ProfilesViewModelRefreshPreservesCloneRenameAndMultiSelection() => await WithTempHomeAsync(async baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(Profiles.DefaultDir(baseDir));
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);
            var workDir = Profiles.Create(baseDir, "Work");
            var tempDir = Profiles.Create(baseDir, "Temp");
            var otherDir = Profiles.Create(baseDir, "Other");

            var vm = new ProfilesViewModel();
            var page = new ProfilesPage { DataContext = vm };
            var host = new Window { Content = page, Width = 800, Height = 600 };
            host.Show();
            Pump(4);
            try
            {
                var list = page.FindControl<ListBox>("ProfileList")!;

                // 1. In-progress clone and dirty rename survive background refresh even when the row record updates.
                var work = vm.Rows.First(r => r.Name == "Work");
                vm.Selected = work;
                Pump(2);
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "Work draft";
                vm.RenameName = "Work renamed";

                var workDek = HistoryCrypto.LoadOrCreateKey(workDir)!;
                File.WriteAllText(HistoryCrypto.KeyPath(workDir), HistoryCrypto.WrapPassword(workDek, "pw"));
                Profiles.Create(baseDir, "Added");

                await vm.RefreshAsync();
                Pump(4);

                Assert.Equal("Work", vm.Selected?.Name);
                Assert.True(vm.Selected?.IsProtected);
                Assert.True(vm.IsCloning);
                Assert.Equal("Work draft", vm.CloneName);
                Assert.Equal("Work renamed", vm.RenameName);
                Assert.Equal("Work renamed", page.RenameProfileBox.Text);

                // 2. Multi-selection in both VM and ListBox.SelectedItems survives reactivation refresh.
                vm.CancelCloneCommand.Execute(null);
                var workUpdated = vm.Rows.First(r => r.Name == "Work");
                var tempRow = vm.Rows.First(r => r.Name == "Temp");
                list.SelectedItems!.Clear();
                list.SelectedItems.Add(workUpdated);
                list.SelectedItems.Add(tempRow);
                Pump(4);
                Assert.True(vm.IsMultiSelected);
                Assert.Equal(2, list.SelectedItems.Count);

                var tempDek = HistoryCrypto.LoadOrCreateKey(tempDir)!;
                File.WriteAllText(HistoryCrypto.KeyPath(tempDir), HistoryCrypto.WrapPassword(tempDek, "pw2"));
                Profiles.Create(baseDir, "Extra");

                await vm.RefreshAsync();
                Pump(4);

                Assert.True(vm.IsMultiSelected);
                Assert.False(vm.ShowInspector);
                Assert.Equal(2, list.SelectedItems.Count);
                var selectedNames = list.SelectedItems.OfType<ProfilesViewModel.ProfileRow>().Select(r => r.Name).ToList();
                Assert.Contains("Work", selectedNames);
                Assert.Contains("Temp", selectedNames);

                // 3. When the selected profile disappears externally, stale clone/rename drafts reset cleanly.
                list.SelectedItems.Clear();
                vm.Selected = vm.Rows.First(r => r.Name == "Other");
                Pump(2);
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "Other draft";
                vm.RenameName = "Other edited";
                Directory.Delete(otherDir, recursive: true);

                await vm.RefreshAsync();
                Pump(4);

                Assert.NotEqual("Other", vm.Selected?.Name);
                Assert.False(vm.IsCloning);
                Assert.Equal("", vm.CloneName);
                Assert.Equal(vm.Selected?.Name ?? "", vm.RenameName);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
        }
    });

    [Fact]
    public void ProfilesViewModelDisarmsConfirmationAcrossSiblingActions() => WithTempHome(baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(Profiles.DefaultDir(baseDir));
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);
            Profiles.Create(baseDir, "Work");
            Profiles.Create(baseDir, "Spare");

            var vm = new ProfilesViewModel();
            vm.Selected = vm.Rows.First(r => r.Name == "Work");

            // Arm Delete, then invoke StartClone -> DeleteArmed clears.
            vm.DeleteCommand.Execute(null);
            Assert.True(vm.DeleteArmed);
            vm.StartCloneCommand.Execute(null);
            Assert.False(vm.DeleteArmed);
            vm.CancelCloneCommand.Execute(null);

            // Arm Delete, then invoke Rename -> DeleteArmed clears.
            vm.DeleteCommand.Execute(null);
            Assert.True(vm.DeleteArmed);
            vm.RenameName = "Work2";
            vm.RenameCommand.Execute(null);
            Assert.False(vm.DeleteArmed);
            Assert.Equal("Work2", vm.Selected?.Name);

            // Arm Delete, then invoke SetDefault -> DeleteArmed clears.
            vm.DeleteCommand.Execute(null);
            Assert.True(vm.DeleteArmed);
            vm.SetDefaultCommand.Execute(null);
            Assert.False(vm.DeleteArmed);

            // Restore default pointer so Work2 is deletable again; arm PasswordArmed, then click Delete -> PasswordArmed clears.
            vm.Selected = vm.Rows.First(r => r.IsDefault);
            vm.SetDefaultCommand.Execute(null);
            vm.Selected = vm.Rows.First(r => r.Name == "Work2");
            vm.PasswordArmed = true;
            vm.DeleteCommand.Execute(null);
            Assert.False(vm.PasswordArmed);
            Assert.True(vm.DeleteArmed);

            // Switching to BulkDelete clears DeleteArmed; Create clears BulkDeleteArmed.
            vm.SetSelection([vm.Rows.First(r => r.Name == "Work2"), vm.Rows.First(r => r.Name == "Spare")]);
            vm.DeleteArmed = true;
            vm.BulkDeleteCommand.Execute(null);
            Assert.False(vm.DeleteArmed);
            Assert.True(vm.BulkDeleteArmed);

            vm.NewName = "Fresh";
            vm.CreateCommand.Execute(null);
            Assert.False(vm.BulkDeleteArmed);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
        }
    });

    [AvaloniaFact]
    public async Task PasswordWindowLockoutFocusAndBusyRevealState() => await WithTempHomeAsync(async baseDir =>
    {
        HistoryCrypto.ResetUnlockAttempts();
        try
        {
            var profileDir = Profiles.Create(baseDir, "Locked");
            var dek = HistoryCrypto.LoadOrCreateKey(profileDir)!;
            var header = HistoryCrypto.WrapPassword(dek, "correct-pw");
            File.WriteAllText(HistoryCrypto.KeyPath(profileDir), header);

            // Default fallback titles must use profile-scoped resource keys.
            var defaultWin = new PasswordWindow();
            Assert.Equal(Loc.T("Dialog_UnlockProfileTitle"), defaultWin.Title);
            Assert.Equal(Loc.T("Dialog_UnlockProfileTitle"), defaultWin.FindControl<TextBlock>("TitleText")!.Text);
            var setWin = new PasswordWindow(setMode: true, tryUnlock: null);
            Assert.Equal(Loc.T("Dialog_SetProfilePasswordTitle"), setWin.Title);

            // 1. Busy state disables RevealPasswordButton and RevealConfirmButton during async check.
            using var checkGate = new ManualResetEventSlim(false);
            var busyWin = new PasswordWindow(
                setMode: false,
                _ => { checkGate.Wait(TimeSpan.FromSeconds(5)); return false; },
                profileName: "Locked",
                allowSwitchProfile: true,
                allowResetProfile: true,
                lockoutScope: profileDir);
            busyWin.Show();
            Pump(4);
            try
            {
                var pwBox = busyWin.FindControl<TextBox>("PasswordBox")!;
                var revealPw = busyWin.FindControl<IconButton>("RevealPasswordButton")!;
                var revealConfirm = busyWin.FindControl<IconButton>("RevealConfirmButton")!;
                var okBtn = busyWin.FindControl<Button>("OkButton")!;

                pwBox.Text = "wrong";
                okBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(2);

                Assert.False(pwBox.IsEnabled);
                Assert.False(revealPw.IsEnabled);
                Assert.False(revealConfirm.IsEnabled);
                Assert.False(okBtn.IsEnabled);

                checkGate.Set();
                var busyDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < busyDeadline && !pwBox.IsEnabled)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20);
                }
                Assert.True(pwBox.IsEnabled);
                Assert.True(revealPw.IsEnabled);
            }
            finally
            {
                checkGate.Set();
                busyWin.Close();
            }

            // 2. Final failed attempt enters lockout, disables reveal buttons, and moves focus to SwitchProfileButton.
            while (HistoryCrypto.RemainingUnlockAttempts(profileDir) > 1)
                HistoryCrypto.UnwrapPassword(header, "wrong", scope: profileDir);

            var lockoutWin = new PasswordWindow(
                setMode: false,
                pw => HistoryCrypto.TryUnwrapPasswordFile(profileDir, pw) is not null,
                profileName: "Locked",
                allowSwitchProfile: true,
                allowResetProfile: true,
                lockoutScope: profileDir);
            lockoutWin.Show();
            Pump(4);
            try
            {
                var pwBox = lockoutWin.FindControl<TextBox>("PasswordBox")!;
                var revealPw = lockoutWin.FindControl<IconButton>("RevealPasswordButton")!;
                var revealConfirm = lockoutWin.FindControl<IconButton>("RevealConfirmButton")!;
                var okBtn = lockoutWin.FindControl<Button>("OkButton")!;
                var switchBtn = lockoutWin.FindControl<Button>("SwitchProfileButton")!;

                pwBox.Focus();
                pwBox.Text = "wrong";
                okBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var lockDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < lockDeadline && !HistoryCrypto.IsUnlockLockedOutFor(profileDir))
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20);
                }
                Pump(4);

                Assert.True(HistoryCrypto.IsUnlockLockedOutFor(profileDir));
                Assert.False(pwBox.IsEnabled);
                Assert.False(revealPw.IsEnabled);
                Assert.False(revealConfirm.IsEnabled);
                Assert.False(okBtn.IsEnabled);
                Assert.True(switchBtn.IsKeyboardFocusWithin);
            }
            finally
            {
                lockoutWin.Close();
            }

            // 3. Reopening while locked out focuses ResetProfileButton if SwitchProfile is hidden, else CancelButton.
            var resetFallbackWin = new PasswordWindow(
                setMode: false,
                _ => false,
                profileName: "Locked",
                allowSwitchProfile: false,
                allowResetProfile: true,
                lockoutScope: profileDir);
            resetFallbackWin.Show();
            Pump(4);
            try
            {
                Assert.False(resetFallbackWin.FindControl<IconButton>("RevealPasswordButton")!.IsEnabled);
                Assert.True(resetFallbackWin.FindControl<Button>("ResetProfileButton")!.IsKeyboardFocusWithin);
            }
            finally
            {
                resetFallbackWin.Close();
            }

            var cancelFallbackWin = new PasswordWindow(
                setMode: false,
                _ => false,
                profileName: "Locked",
                allowSwitchProfile: false,
                allowResetProfile: false,
                lockoutScope: profileDir);
            cancelFallbackWin.Show();
            Pump(4);
            try
            {
                Assert.False(cancelFallbackWin.FindControl<IconButton>("RevealPasswordButton")!.IsEnabled);
                Assert.True(cancelFallbackWin.FindControl<Button>("CancelButton")!.IsKeyboardFocusWithin);
            }
            finally
            {
                cancelFallbackWin.Close();
            }
        }
        finally
        {
            HistoryCrypto.ResetUnlockAttempts();
        }
    });

    [AvaloniaFact]
    public void ProfilePickerWindowDisablesActionsWithoutSelection() => WithTempHome(baseDir =>
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");

            // Empty list disables Open and NewInstance buttons.
            var emptyWin = new ProfilePickerWindow();
            emptyWin.Show();
            Pump(4);
            try
            {
                Assert.False(emptyWin.FindControl<Button>("OpenButton")!.IsEnabled);
                Assert.False(emptyWin.FindControl<Button>("NewInstanceButton")!.IsEnabled);
            }
            finally
            {
                emptyWin.Close();
            }

            Profiles.Create(baseDir, "Work");
            var entries = Profiles.List(baseDir);

            // Clearing selection in both standard and manager modes disables action buttons and keeps fallback labels.
            foreach (var manager in new[] { false, true })
            {
                var win = new ProfilePickerWindow(entries, Profiles.DefaultName, manager);
                win.Show();
                Pump(4);
                try
                {
                    var list = win.FindControl<ListBox>("List")!;
                    var openBtn = win.FindControl<Button>("OpenButton")!;
                    var newBtn = win.FindControl<Button>("NewInstanceButton")!;

                    Assert.True(openBtn.IsEnabled);
                    Assert.Equal(manager, newBtn.IsEnabled);

                    list.SelectedItem = null;
                    Pump(2);
                    Assert.False(openBtn.IsEnabled);
                    Assert.False(newBtn.IsEnabled);
                    Assert.Equal(Loc.T(manager ? "Dialog_OpenHere" : "Common_Open"), openBtn.Content);

                    list.SelectedIndex = 0;
                    Pump(2);
                    Assert.True(openBtn.IsEnabled);
                }
                finally
                {
                    win.Close();
                }
            }
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    });

    [AvaloniaFact]
    public async Task ProfilesPagePasswordActionsReleaseGuardAndKeepRowUsable() => await WithTempHomeAsync(async baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        var prevLang = Loc.Instance.CurrentCode;
        HistoryCrypto.ResetUnlockAttempts();
        try
        {
            Loc.Instance.Apply("en");
            Directory.CreateDirectory(Profiles.DefaultDir(baseDir));
            AppSettings.DirOverride = Profiles.DefaultDir(baseDir);
            var workDir = Profiles.Create(baseDir, "Work");
            HistoryCrypto.LoadOrCreateKey(workDir);

            var vm = new ProfilesViewModel();
            var page = new ProfilesPage { DataContext = vm };
            using var history = new History(Profiles.DefaultDir(baseDir));
            var svc = new SettingsService(new AppSettings());
            var host = new Window { Content = page, Width = 800, Height = 600 };
            page.Initialize(history, svc, host);
            host.Show();
            Pump(4);
            try
            {
                async Task<PasswordWindow> WaitForPasswordWindowAsync(PasswordWindow? previous = null)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    PasswordWindow? win = null;
                    while (DateTime.UtcNow < deadline &&
                           (win = host.OwnedWindows.OfType<PasswordWindow>().FirstOrDefault(w => w != previous && w.IsVisible)) is null)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        await Task.Delay(20);
                    }
                    Assert.NotNull(win);
                    return win!;
                }

                async Task AwaitOperationAsync(Task op)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < deadline && !op.IsCompleted)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        await Task.Delay(20);
                    }
                    Assert.True(op.IsCompleted, "password operation should complete");
                    await op;
                }

                vm.Selected = vm.Rows.First(r => r.Name == "Work");

                // 1. Set password: cancel after a simulated refresh while guard is held -> Running must clear on exit.
                var setCancelTask = page.ExecuteSetPasswordAsync();
                var setCancelWin = await WaitForPasswordWindowAsync();
                vm.Refresh();
                setCancelWin.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(setCancelTask);

                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.False(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);
                Assert.True(vm.CanCloneSelected);

                // 2. Set password: complete -> IsProtected = true, Running = false, actions stay enabled.
                var setTask = page.ExecuteSetPasswordAsync();
                var setWin = await WaitForPasswordWindowAsync();
                setWin.FindControl<TextBox>("PasswordBox")!.Text = "pw-first";
                setWin.FindControl<TextBox>("ConfirmBox")!.Text = "pw-first";
                setWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(setTask);

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.True(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);
                Assert.True(vm.CanCloneSelected);

                // 3. Change password: cancel on second prompt after refresh -> Running must clear on exit.
                var changeCancelTask = page.ExecuteChangePasswordAsync();
                var verifyWin1 = await WaitForPasswordWindowAsync();
                verifyWin1.FindControl<TextBox>("PasswordBox")!.Text = "pw-first";
                verifyWin1.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var newCancelWin = await WaitForPasswordWindowAsync(verifyWin1);
                vm.Refresh();
                newCancelWin.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(changeCancelTask);

                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.True(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);

                // 4. Change password: complete -> new password works and Running stays false.
                var changeTask = page.ExecuteChangePasswordAsync();
                var verifyWin2 = await WaitForPasswordWindowAsync();
                verifyWin2.FindControl<TextBox>("PasswordBox")!.Text = "pw-first";
                verifyWin2.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var newWin = await WaitForPasswordWindowAsync(verifyWin2);
                newWin.FindControl<TextBox>("PasswordBox")!.Text = "pw-second";
                newWin.FindControl<TextBox>("ConfirmBox")!.Text = "pw-second";
                newWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(changeTask);

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.True(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);
                Assert.NotNull(HistoryCrypto.TryUnwrapPasswordFile(workDir, "pw-second"));

                // 5. Remove password: first click arms, second click cancel after refresh clears Running, second click confirm removes protection.
                await page.ExecuteRemovePasswordAsync();
                Assert.True(vm.PasswordArmed);

                var removeCancelTask = page.ExecuteRemovePasswordAsync();
                var removeCancelWin = await WaitForPasswordWindowAsync();
                vm.Refresh();
                removeCancelWin.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(removeCancelTask);

                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.True(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);

                await page.ExecuteRemovePasswordAsync();
                Assert.True(vm.PasswordArmed);
                var removeTask = page.ExecuteRemovePasswordAsync();
                var removeWin = await WaitForPasswordWindowAsync();
                removeWin.FindControl<TextBox>("PasswordBox")!.Text = "pw-second";
                removeWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await AwaitOperationAsync(removeTask);

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.False(vm.Selected!.IsRunning);
                Assert.False(vm.Selected.Running);
                Assert.False(vm.Selected.IsProtected);
                Assert.True(vm.CanManagePassword);
                Assert.True(vm.CanModifySelected);
                Assert.True(vm.CanCloneSelected);
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            HistoryCrypto.ResetUnlockAttempts();
            Loc.Instance.Apply(prevLang);
            AppSettings.DirOverride = savedOverride;
        }
    });

    [AvaloniaFact]
    public async Task ProfilesPageCloneRunningProfileResetAndWindowsReservedNames() => await WithTempHomeAsync(async baseDir =>
    {
        var savedOverride = AppSettings.DirOverride;
        var prevLang = Loc.Instance.CurrentCode;
        HistoryCrypto.ResetUnlockAttempts();
        try
        {
            Loc.Instance.Apply("en");
            var defDir = Profiles.DefaultDir(baseDir);
            Directory.CreateDirectory(defDir);
            AppSettings.DirOverride = defDir;

            var resetTargetDir = Profiles.Create(baseDir, "ResetMe");
            var resetKey = HistoryCrypto.LoadOrCreateKey(resetTargetDir)!;
            SettingsService.WriteEncryptedSettings(Path.Combine(resetTargetDir, "settings.json"), resetKey, new AppSettings
            {
                Providers = [new ProviderConfig { Name = "ResetP", BaseUrl = "https://reset.example/v1", Model = "m" }],
            });
            File.WriteAllBytes(Path.Combine(resetTargetDir, "history.db"), "dummy"u8.ToArray());

            var vm = new ProfilesViewModel();
            var page = new ProfilesPage { DataContext = vm };
            using var history = new History(defDir);
            var liveSettings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "LiveP", BaseUrl = "https://live.example/v1", ApiKey = "sk-live", Model = "live-m" }],
            };
            var svc = new SettingsService(liveSettings);
            var host = new Window { Content = page, Width = 800, Height = 600 };
            page.Initialize(history, svc, host);
            host.Show();
            Pump(4);
            try
            {
                // 1. Cloning the currently running default profile uses live fallback settings when settings.json is absent.
                vm.Selected = vm.Rows.First(r => r.IsRunning);
                vm.StartCloneCommand.Execute(null);
                vm.CloneName = "RunningCopy";
                await page.ExecuteCloneAsync();

                Assert.False(vm.StatusIsError, vm.Status);
                Assert.Equal("RunningCopy", vm.Selected?.Name);
                var copyDir = Profiles.DirOf(baseDir, "RunningCopy")!;
                Assert.True(File.Exists(Path.Combine(copyDir, "settings.json")));
                Assert.False(File.Exists(Path.Combine(copyDir, "history.db")));
                AppSettings.DirOverride = copyDir;
                var loadedCopy = SettingsService.Load();
                Assert.Equal("sk-live", Assert.Single(loadedCopy.Providers).ApiKey);
                AppSettings.DirOverride = defDir;

                // 2. Reserved Windows device names and invalid path forms are rejected with localized error.
                Assert.False(Profiles.IsValidName("bad "));
                Assert.False(Profiles.IsValidName("a\nb"));
                foreach (var bad in new[] { "CON", "nul", "COM1.txt", "LPT9", "..", ".", "bad.", "default" })
                {
                    Assert.False(Profiles.IsValidName(bad), $"Expected invalid profile name: '{bad}'");
                    vm.NewName = bad;
                    Assert.False(vm.CanCreateNew);
                    vm.CreateCommand.Execute(null);
                    Assert.True(vm.StatusIsError);
                    Assert.Equal(Loc.T("SettingsVM_Profiles_NameInvalid"), vm.Status);
                }

                // 3. Profiles.Reset clears settings/history/key on a non-running profile cleanly.
                Profiles.Reset(baseDir, "ResetMe");
                Assert.True(Directory.Exists(resetTargetDir));
                Assert.False(File.Exists(Path.Combine(resetTargetDir, "settings.json")));
                Assert.False(File.Exists(Path.Combine(resetTargetDir, "history.db")));
                Assert.False(File.Exists(HistoryCrypto.KeyPath(resetTargetDir)));
            }
            finally
            {
                host.Close();
            }
        }
        finally
        {
            HistoryCrypto.ResetUnlockAttempts();
            Loc.Instance.Apply(prevLang);
            AppSettings.DirOverride = savedOverride;
        }
    });
}
