using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hakata.Infrastructure;

/// <summary>
/// Installs the GNOME Shell extension that ships with Hakata for the current user. GNOME looks for new and changed
/// extensions only at login.
/// </summary>
/// <param name="runTool">Runs a command line tool; returns its output, or null when that has failed.</param>
/// <param name="getLoginTime">Returns when the running GNOME Shell was started, or null when that is unknown.</param>
public sealed partial class GnomeShellExtension(
    Func<string, string?>? getEnv = null,
    string? bundledDirectory = null,
    Func<string, string[], string?>? runTool = null,
    Func<DateTime?>? getLoginTime = null)
{
    internal const string Uuid = "hakata-shell-bridge@regularentropy.github.io";
    const string ShellSettings = "org.gnome.shell";
    const int ToolTimeoutMs = 3000;

    readonly Func<string, string?> env = getEnv ?? Environment.GetEnvironmentVariable;
    readonly string bundled = bundledDirectory ??
        Path.Combine(AppContext.BaseDirectory, "integrations", "gnome-shell-extension");
    readonly Func<string, string[], string?> run = runTool ?? RunTool;
    readonly Func<DateTime?> loginTime = getLoginTime ?? GetShellStartTime;
    bool? isShellSupported;

    string InstalledDirectory => Path.Combine(
        LinuxDesktopIntegration.GetDataHome(env), "gnome-shell", "extensions", Uuid);

    /// <summary>True on a GNOME version that can run the extension, as long as it is not installed.</summary>
    public bool CanInstall =>
        IsGnome() && !Directory.Exists(InstalledDirectory) && (isShellSupported ??= IsShellSupported());

    /// <summary>True when the extension was installed after the user has logged in, so GNOME does not know it yet.</summary>
    public bool NeedsNewLogin =>
        IsGnome() && Directory.Exists(InstalledDirectory) && Directory.GetLastWriteTime(InstalledDirectory) > loginTime();

    /// <exception cref="Exception">The extension could not be copied or turned on.</exception>
    public void Install()
    {
        EditList("enabled-extensions", isListed: true);
        EditList("disabled-extensions", isListed: false);
        if (new DirectoryInfo(InstalledDirectory).LinkTarget is not null)
            File.Delete(InstalledDirectory); // a link to a folder that is gone
        CopyFiles();
    }

    /// <exception cref="Exception">The extension could not be turned off or deleted.</exception>
    public void Remove()
    {
        if (!IsOwnCopy())
            return;
        EditList("enabled-extensions", isListed: false);
        Directory.Delete(InstalledDirectory, recursive: true);
    }

    /// <summary>Replaces an installed copy that came with another version of Hakata.</summary>
    public void RefreshIfOutdated()
    {
        if (IsOwnCopy() && Directory.Exists(bundled) && !IsUpToDate())
            CopyFiles();
    }

    /// <summary>False for a link, which developers use: it leads to their source code.</summary>
    bool IsOwnCopy()
    {
        var directory = new DirectoryInfo(InstalledDirectory);
        return directory.Exists && directory.LinkTarget is null;
    }

    bool IsUpToDate() => Directory.GetFiles(bundled).All(file =>
    {
        var installed = Path.Combine(InstalledDirectory, Path.GetFileName(file));
        return File.Exists(installed) && File.ReadAllBytes(installed).AsSpan().SequenceEqual(File.ReadAllBytes(file));
    });

    void CopyFiles()
    {
        Directory.CreateDirectory(InstalledDirectory);
        foreach (var file in Directory.GetFiles(bundled))
            File.Copy(file, Path.Combine(InstalledDirectory, Path.GetFileName(file)), overwrite: true);
        Directory.SetLastWriteTime(InstalledDirectory, DateTime.Now); // for NeedsNewLogin: replacing files does not change it
    }

    bool IsGnome() =>
        (env("XDG_CURRENT_DESKTOP") ?? "").Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase);

    bool IsShellSupported()
    {
        var metadataPath = Path.Combine(bundled, "metadata.json");
        if (!File.Exists(metadataPath) || run("gnome-shell", ["--version"]) is not { } output)
            return false;

        var majorVersion = MajorVersion().Match(output).Value; // "GNOME Shell 50.1"
        using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
        return metadata.RootElement.GetProperty("shell-version").EnumerateArray()
            .Any(version => version.GetString() == majorVersion);
    }

    /// <summary>Adds the extension to one of GNOME's lists of extensions, or takes it out. The others stay.</summary>
    void EditList(string key, bool isListed)
    {
        var text = run("gsettings", ["get", ShellSettings, key])
            ?? throw new InvalidOperationException("Could not read the GNOME settings.");
        List<string> extensions = [.. QuotedName().Matches(text).Select(match => match.Groups[1].Value)];
        if (extensions.Contains(Uuid) == isListed)
            return;

        if (isListed)
            extensions.Add(Uuid);
        else
            extensions.Remove(Uuid);
        var list = $"[{string.Join(", ", extensions.Select(name => $"'{name}'"))}]";
        if (run("gsettings", ["set", ShellSettings, key, list]) is null)
            throw new InvalidOperationException("Could not change the GNOME settings.");
    }

    static DateTime? GetShellStartTime()
    {
        try
        {
            return Process.GetProcessesByName("gnome-shell").Max(process => (DateTime?)process.StartTime);
        }
        catch (Exception)
        {
            return null; // it has just exited
        }
    }

    static string? RunTool(string tool, string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            return process.WaitForExit(ToolTimeoutMs) && process.ExitCode == 0 ? output : null;
        }
        catch (Exception)
        {
            return null; // not installed
        }
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex MajorVersion();

    [GeneratedRegex("'([^']*)'")]
    private static partial Regex QuotedName();
}
