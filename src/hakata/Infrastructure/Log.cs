using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.Infrastructure;

/// <summary>
/// The app's log files in the profile's logs folder. hakata.log never carries the user's texts, so it can be
/// attached to a bug report; requests.log is written only at <see cref="LogLevel.Max"/> and holds them openly.
/// </summary>
internal static class Log
{
    internal const string FileName = "hakata.log";
    internal const string RequestsFileName = "requests.log";

    /// <summary>A file past this size is kept once as .old and started again.</summary>
    internal const long MaxFileBytes = 5 * 1024 * 1024;

    /// <summary>A shorter key is a placeholder for a local server ("ollama"), and hiding it would only garble the text.</summary>
    const int MinKeyLength = 8;

    static readonly Lock Gate = new();
    static readonly ConcurrentDictionary<string, bool> ApiKeys = new();

    /// <summary>What is written. The level is stored in the encrypted settings, so until they are read
    /// warnings are on: a failure to read the settings must not go unnoticed.</summary>
    internal static LogLevel Level { get; set; } = LogLevel.Warnings;

    /// <summary>The folder the logs go to; null until <see cref="Use"/>, and nothing is written then.</summary>
    internal static string? Dir { get; set; }

    /// <summary>Sends the log to the logs folder of a profile.</summary>
    internal static void Use(string profileDir) => Dir = Path.Combine(profileDir, "logs");

    /// <summary>A crash or an unexpected exception, with its stack and inner exceptions.</summary>
    internal static void Error(string message, Exception? ex, [CallerFilePath] string source = "")
    {
        if (Level >= LogLevel.Errors) WriteLine("ERROR", source, $"{message}{Environment.NewLine}{HideAnswer(ex, $"{ex}")}");
    }

    /// <summary>A failure that left the user without a feature while the app goes on.</summary>
    internal static void Warn(string message, Exception? ex = null, [CallerFilePath] string source = "")
    {
        if (Level < LogLevel.Warnings) return;
        var text = ex is null ? message : $"{message}: {Causes(ex)}";
        WriteLine("WARN ", source, text.ReplaceLineEndings(" "));
    }

    internal static void Info(string message, [CallerFilePath] string source = "")
    {
        if (Level >= LogLevel.Normal) WriteLine("INFO ", source, message);
    }

    internal static void Debug(string message, [CallerFilePath] string source = "")
    {
        if (Level >= LogLevel.Max) WriteLine("DEBUG", source, message);
    }

    /// <summary>One provider request with its answer. <paramref name="dir"/> is the log folder at the time the
    /// request was sent: an answer that ends after a profile switch still belongs to the old profile.</summary>
    internal static void Request(string? dir, params string[] sections)
    {
        if (Level >= LogLevel.Max) Append(dir, RequestsFileName, "", [.. sections, ""]);
    }

    /// <summary>Remembers a provider key, so that it is cut out of every entry even when its format is unknown.</summary>
    internal static void HideKey(string? key)
    {
        if (key is { Length: >= MinKeyLength }) ApiKeys.TryAdd(key, true);
    }

    /// <summary>Hides API keys and other secrets, and the login and parameters of URLs.</summary>
    internal static string Scrub(string text)
    {
        // longest first: a key typed in parts was remembered in parts, and a part must not break up the whole
        foreach (var key in ApiKeys.Keys.OrderByDescending(k => k.Length))
            text = text.Replace(key, SecretGuard.MaskText, StringComparison.Ordinal);
        text = Regex.Replace(text, @"(https?://)[^/\s:@]+:[^/\s@]+@", "$1***@", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(https?://[^\s?#""']+)\?[^\s#""']+", "$1?[REDACTED]", RegexOptions.IgnoreCase);

        var secrets = SecretGuard.Detect(text);
        if (secrets is null) return text;
        // a check that did not finish may have missed a key
        return secrets.IsIncomplete ? "[hidden: the check for secrets did not finish]" : SecretGuard.Mask(text, secrets);
    }

    /// <summary>The exception and its inner ones on one line: for a failed connection only the inner one names the reason.</summary>
    internal static string Causes(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            if (!text.Contains(inner.Message, StringComparison.Ordinal)) // a wrapper often repeats the message
                text += $" <- {inner.GetType().Name}: {inner.Message}";
        return HideAnswer(ex, text);
    }

    /// <summary>Cuts out the answer of the model that an exception quotes: it may be the user's text.</summary>
    static string HideAnswer(Exception? ex, string text)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex.Data.Contains(ProviderErrors.QuotesAnswerDataKey))
                text = text.Replace(ex.Message, "[unexpected answer, its text is not logged]", StringComparison.Ordinal);
        return text;
    }

    static void WriteLine(string level, string source, string message) =>
        Append(Dir, FileName, $"{level} [{ClassName(source)}] ", message);

    /// <summary>Appends one entry. Its sections are scrubbed one by one, because the check for secrets has a length limit.</summary>
    static void Append(string? dir, string fileName, string prefix, params string[] sections)
    {
        if (dir is null) return;
        var time = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        try
        {
            var text = string.Join(Environment.NewLine, sections.Select(Scrub));
            var path = Path.Combine(dir, fileName);
            lock (Gate)
            {
                StoreFile.EnsurePrivateDir(dir);
                if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes)
                    File.Move(path, path + ".old", overwrite: true);
                StoreFile.AppendRestricted(path, $"{time} {prefix}{text}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // a log that cannot be written must not break what it reports on
        }
    }

    // the path comes from the build machine, so its separator may be foreign to this system;
    // "App.axaml.cs" and "GlobalHotkeyService.X11.cs" are parts of App and GlobalHotkeyService
    static string ClassName(string source) =>
        source[(source.LastIndexOfAny(['/', '\\']) + 1)..].Split('.')[0];
}
