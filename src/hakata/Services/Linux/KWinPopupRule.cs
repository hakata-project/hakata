using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Views;

namespace Hakata.Services;

/// <summary>
/// A window rule in the user's Plasma settings that puts the Quick Translate popup above fullscreen windows. KWin keeps
/// "always on top" windows below an active fullscreen window, and only a rule can change the layer of a window.
/// The user can see and remove it in System Settings, Window Rules.
/// </summary>
/// <param name="runTool">Runs one of KDE's config tools; returns its output, or null when that has failed.</param>
internal sealed class KWinPopupRule(Func<string, string[], CancellationToken, Task<string?>>? runTool = null)
{
    const string ConfigFile = "kwinrulesrc";
    const string RuleGroup = "hakata-quick-translate";
    static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(3);

    // KWin 6.8 (6.7.80 is its first development version) finds new groups in the file by itself. It still understands the
    // list of the older versions, but then deletes every rule that is not in it.
    static readonly Version FirstVersionWithoutList = new(6, 7, 80);

    // KWin 6.0 renames all groups when it exits, so the rule would be added again and again.
    static readonly Version FirstSupportedVersion = new(6, 1);

    // Values from KWin's rules.h.
    const string ExactMatch = "1";
    const string RegExpMatch = "3";
    const string Force = "2";

    readonly Func<string, string[], CancellationToken, Task<string?>> run = runTool ?? RunToolAsync;

    /// <summary>
    /// Matches the popup in every language. Also the toast, which has to stay above a pinned popup.
    /// </summary>
    internal static string TitlePattern
    {
        get
        {
            var titles = Loc.Supported
                .Select(language => Loc.Manager.GetString("Quick_Title", CultureInfo.GetCultureInfo(language.Code)))
                .Append(QuickStatusToastWindow.WindowTitle)
                .Distinct();
            return $"^({string.Join('|', titles)})$";
        }
    }

    /// <summary>Adds the rule, or updates it when another version of Hakata has added it.</summary>
    /// <returns>True when KWin has to read its settings again.</returns>
    public async Task<bool> EnsureAsync(Version kwinVersion, CancellationToken ct)
    {
        if (kwinVersion < FirstSupportedVersion)
            return false;

        var titlePattern = TitlePattern;
        var storedPattern = await ReadAsync(RuleGroup, "title", ct).ConfigureAwait(false);
        if (storedPattern is null)
            return false; // the tools are not installed
        if (kwinVersion >= FirstVersionWithoutList)
            return storedPattern != titlePattern && await WriteRuleAsync(titlePattern, ct).ConfigureAwait(false);

        // Settings that are newer than the running KWin (updated, not logged in again): it would lose all rules now.
        var newList = await ReadAsync("General", "Order", ct).ConfigureAwait(false);
        var list = await ReadAsync("General", "rules", ct).ConfigureAwait(false);
        if (newList != "" || list is null)
            return false;

        var isListed = list.Split(',').Contains(RuleGroup);
        if (isListed && storedPattern == titlePattern)
            return false;
        if (!await WriteRuleAsync(titlePattern, ct).ConfigureAwait(false))
            return false;
        return isListed ||
            await WriteAsync("General", "rules", list == "" ? RuleGroup : $"{list},{RuleGroup}", ct).ConfigureAwait(false);
    }

    async Task<bool> WriteRuleAsync(string titlePattern, CancellationToken ct)
    {
        (string Key, string Value)[] entries =
        [
            ("Description", "Hakata: Quick Translate above fullscreen windows"),
            ("wmclass", LinuxDesktopMetadata.AppId),
            ("wmclassmatch", ExactMatch),
            ("titlematch", RegExpMatch),
            ("layer", "popup"),
            ("layerrule", Force),
            ("title", titlePattern), // last: it tells whether the rule is complete
        ];
        foreach (var (key, value) in entries)
        {
            if (!await WriteAsync(RuleGroup, key, value, ct).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    async Task<string?> ReadAsync(string group, string key, CancellationToken ct)
    {
        var output = await run("kreadconfig6", ["--file", ConfigFile, "--group", group, "--key", key], ct).ConfigureAwait(false);
        return output?.TrimEnd('\n');
    }

    async Task<bool> WriteAsync(string group, string key, string value, CancellationToken ct)
    {
        string[] arguments = ["--file", ConfigFile, "--group", group, "--key", key, value];
        return await run("kwriteconfig6", arguments, ct).ConfigureAwait(false) is not null;
    }

    static async Task<string?> RunToolAsync(string tool, string[] arguments, CancellationToken ct)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true });
            if (process is null)
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ToolTimeout);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception)
        {
            return null; // not installed, or too slow
        }
    }
}
