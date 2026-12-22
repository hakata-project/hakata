using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Hakata.Infrastructure;

/// <summary>Finds the name an app has in the desktop's app menu.</summary>
internal static class LinuxAppNames
{
    /// <summary>The parts of a desktop file that matter here.</summary>
    sealed record DesktopEntry(string? Name, string WindowClass, bool IsHidden);

    /// <param name="appId">Name of the app's desktop file, or its window class.</param>
    /// <returns>Null when there is no name that means something to the user.</returns>
    internal static string? Resolve(string appId, Func<string, string?>? getEnv = null, CultureInfo? culture = null)
    {
        var id = appId.Trim();
        if (id.Length == 0)
            return null;

        culture ??= CultureInfo.CurrentUICulture;
        var files = GetAppDirectories(getEnv ?? Environment.GetEnvironmentVariable).SelectMany(GetDesktopFiles).ToList();
        foreach (var file in files)
        {
            var isSameName = Path.GetFileNameWithoutExtension(file).Equals(id, StringComparison.OrdinalIgnoreCase);
            if (isSameName && TryRead(file, culture)?.Name is { } name)
                return name;
        }
        foreach (var file in files)
        {
            // Hidden ones are helpers, for example for opening links, with names like "Code - URL Handler".
            var entry = TryRead(file, culture);
            if (entry is { IsHidden: false } && entry.WindowClass.Equals(id, StringComparison.OrdinalIgnoreCase))
                return entry.Name;
        }
        return IsTechnical(id) ? null : id;
    }

    /// <summary>For example "org.example.App", "notepad.exe" (Wine) or "steam_app_570".</summary>
    static bool IsTechnical(string id) => id.Contains('.') || id.StartsWith("steam_app_", StringComparison.Ordinal);

    /// <summary>In the order of the XDG Base Directory specification.</summary>
    static IEnumerable<string> GetAppDirectories(Func<string, string?> getEnv)
    {
        const string apps = "applications";
        yield return Path.Combine(LinuxDesktopIntegration.GetDataHome(getEnv), apps);

        var dataDirectories = getEnv("XDG_DATA_DIRS");
        if (string.IsNullOrWhiteSpace(dataDirectories))
            dataDirectories = "/usr/local/share:/usr/share";
        foreach (var directory in dataDirectories.Split(':', StringSplitOptions.RemoveEmptyEntries))
            yield return Path.Combine(directory, apps);
    }

    static string[] GetDesktopFiles(string directory)
    {
        try
        {
            return Directory.GetFiles(directory, "*.desktop");
        }
        catch (Exception)
        {
            return []; // most systems do not have all of these directories
        }
    }

    static DesktopEntry? TryRead(string path, CultureInfo culture)
    {
        try
        {
            var values = new Dictionary<string, string>();
            var isMainSection = false;
            foreach (var line in File.ReadLines(path))
            {
                if (line.StartsWith('['))
                {
                    if (isMainSection)
                        break;
                    isMainSection = line.Trim() == "[Desktop Entry]";
                }
                var separator = line.IndexOf('=');
                if (isMainSection && separator > 0)
                    values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }

            var regionKey = $"Name[{culture.Name.Replace('-', '_')}]";
            var languageKey = $"Name[{culture.TwoLetterISOLanguageName}]";
            string? name = null;
            foreach (var key in new[] { regionKey, languageKey, "Name" })
            {
                if (string.IsNullOrEmpty(name))
                    name = values.GetValueOrDefault(key);
            }
            return new DesktopEntry(
                string.IsNullOrEmpty(name) ? null : name,
                values.GetValueOrDefault("StartupWMClass", ""),
                IsHidden: values.GetValueOrDefault("NoDisplay") == "true");
        }
        catch (Exception)
        {
            return null; // unreadable
        }
    }
}
