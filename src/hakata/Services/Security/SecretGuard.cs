using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>Sensitivity level for <see cref="SecretGuard"/> scanning.</summary>
public enum SecretProtectionLevel
{
    Off = 0,
    Standard = 1,
    Strict = 2,
}

/// <summary>Configuration for <see cref="SecretGuard"/> scanning.</summary>
public sealed record SecretGuardOptions(
    SecretProtectionLevel Level = SecretProtectionLevel.Standard,
    IReadOnlyList<string>? Allowlist = null,
    IReadOnlyList<string>? CustomPatterns = null)
{
    public static SecretGuardOptions Default { get; } = new();
    public static SecretGuardOptions Strict { get; } = new(SecretProtectionLevel.Strict);
}

/// <summary>Location of a matched secret within the scanned input text.</summary>
public sealed record SecretSpan(int Start, int Length, string Kind, string? Preview = null)
{
    internal string? CanonicalKind { get; init; }
}

/// <summary>Single masked entry captured for optional local round-trip restoration.</summary>
public sealed record SecretMaskEntry(string Placeholder, string OriginalValue, string Kind);

/// <summary>Result of masking secrets with reversible placeholders for local round-trip translation.</summary>
public sealed record SecretMaskSession(string MaskedText, IReadOnlyList<SecretMaskEntry> Entries, bool HasTranslatableText = true)
{
    /// <summary>Restores original secret values in <paramref name="translatedText"/> in a single pass
    /// wherever session placeholders survived, preventing cascade substitution.</summary>
    public string Restore(string translatedText)
    {
        if (string.IsNullOrEmpty(translatedText) || Entries.Count == 0)
            return translatedText ?? "";

        var map = new Dictionary<string, string>(Entries.Count, StringComparer.Ordinal);
        foreach (var entry in Entries)
            map.TryAdd(entry.Placeholder, entry.OriginalValue);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder(translatedText.Length);
        var cursor = 0;
        while (cursor < translatedText.Length)
        {
            var start = translatedText.IndexOf("⟪SECRET_", cursor, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(translatedText, cursor, translatedText.Length - cursor);
                break;
            }
            var end = translatedText.IndexOf('⟫', start);
            if (end < 0)
            {
                sb.Append(translatedText, cursor, translatedText.Length - cursor);
                break;
            }
            var token = translatedText.Substring(start, end - start + 1);
            if (map.TryGetValue(token, out var original) && used.Add(token))
            {
                sb.Append(translatedText, cursor, start - cursor);
                sb.Append(original);
                cursor = end + 1;
            }
            else
            {
                sb.Append(translatedText, cursor, start - cursor + 1);
                cursor = start + 1;
            }
        }
        return sb.ToString();
    }
}

/// <summary>Result of scanning text for accidentally pasted API keys, login tokens, or credentials.</summary>
public sealed record SecretDetection(
    string Kind,
    int Count = 1,
    IReadOnlyList<SecretSpan>? Spans = null,
    bool IsIncomplete = false)
{
    public bool CanMask => !IsIncomplete && Spans is { Count: > 0 };

    /// <summary>Formats a concise, safe summary label including a redacted preview of the first match when available.</summary>
    public string FormatSummary()
    {
        var preview = Spans is { Count: > 0 } && !string.IsNullOrEmpty(Spans[0].Preview)
            ? $" ({Spans[0].Preview})"
            : "";
        return Count > 1
            ? Loc.T("Services_Secret_SummaryMore", Kind, preview, Count - 1)
            : $"{Kind}{preview}";
    }
}

/// <summary>
/// Local, zero-network detector for AI API keys, authentication/login tokens, private keys,
/// connection strings, HTTP auth headers, embedded credentials, and high-entropy secrets in context.
/// Never logs or exposes raw secret values - only category labels, counts, redacted previews, and spans.
/// </summary>
public static partial class SecretGuard
{
    const int MaxScanChars = 262_144;
    const int MaxMatches = 64;
    public const string MaskText = "[REDACTED]";

    /// <summary>Lives only in memory, so a placeholder cannot be used to guess its secret.</summary>
    static readonly byte[] PlaceholderKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Returns true when <paramref name="url"/> points to a local loopback host (Ollama, LM Studio, local proxy),
    /// where data never leaves the local machine.
    /// </summary>
    public static bool IsLocalEndpoint(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        var host = uri.DnsSafeHost;
        if (string.IsNullOrEmpty(host))
            return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// Scans <paramref name="text"/> and returns the primary secret category, total non-overlapping
    /// detections, and character spans in <paramref name="text"/>, or null when clean.
    /// Fails closed when input exceeds <see cref="MaxScanChars"/> or a rule times out.
    /// </summary>
    public static SecretDetection? Detect(string? text, SecretGuardOptions? options = null)
    {
        var opts = options ?? SecretGuardOptions.Default;
        if (opts.Level == SecretProtectionLevel.Off || string.IsNullOrWhiteSpace(text))
            return null;

        var prepared = PrepareScan(text);
        if (prepared.Clean.Length < 8)
            return null;

        var scan = prepared.Scan;
        var scanSpan = scan.AsSpan();
        var incomplete = prepared.Truncated;
        var state = new ScanState(text, prepared, opts);

        // Single-pass SIMD bucket gates: on clean prose without secret prefixes or key/value delimiters,
        // almost all ~75 rules are skipped in 3 vectorized memory scans instead of 75 separate loops.
        var hasRareOrdinal = scanSpan.ContainsAny(GlobalRarePrefixOrdinal);
        var hasRareIgnoreCase = scanSpan.ContainsAny(GlobalRarePrefixIgnoreCase);
        var hasKeyValueDelim = scanSpan.IndexOfAny(':', '=') >= 0;
        var hasDotForDiscord = scanSpan.Length >= 58 && scanSpan.Slice(24).IndexOf('.') >= 0;
        var hasStrictTrigger = opts.Level >= SecretProtectionLevel.Strict && scanSpan.ContainsAnyInRange('0', '9');

        if (hasRareOrdinal)
        {
            if (!RunRuleBucket(scan, scanSpan, RarePrefixOrdinalRules, opts.Level, ref state))
                incomplete = true;
        }

        if (hasRareIgnoreCase)
        {
            if (scanSpan.Contains("curl".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                !ScanCurlCredentials(scan, ref state))
                incomplete = true;
            if (!RunRuleBucket(scan, scanSpan, RarePrefixIgnoreCaseRules, opts.Level, ref state))
                incomplete = true;
        }

        if (hasKeyValueDelim)
        {
            if (!RunRuleBucket(scan, scanSpan, KeyValueRules, opts.Level, ref state))
                incomplete = true;
        }

        if (hasDotForDiscord)
        {
            if (!RunRuleBucket(scan, scanSpan, DiscordRules, opts.Level, ref state))
                incomplete = true;
        }

        if (hasStrictTrigger)
        {
            if (!RunRuleBucket(scan, scanSpan, StrictRules, opts.Level, ref state))
                incomplete = true;
        }

        // Dedicated multi-cookie scanner so multiple sensitive cookies in one Cookie:/Set-Cookie: header are all caught.
        if (hasKeyValueDelim && scanSpan.Contains("cookie".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            if (!ScanCookieHeaders(scan, ref state))
                incomplete = true;
        }

        // Contextual AWS Secret Access Key pairing when an AWS Access Key ID was already detected.
        if (state.HasAwsAccessKey)
        {
            if (!ScanAwsPairedSecrets(scanSpan, ref state))
                incomplete = true;
        }

        // Contextual high-entropy secrets next to multilingual secret keywords (e.g. "пароль: ...", "My token is ...").
        if (!ScanContextualEntropySecrets(scan, scanSpan, ref state))
            incomplete = true;

        // User-defined custom regex rules.
        if (opts.CustomPatterns is { Count: > 0 })
        {
            if (!ScanCustomPatterns(scan, opts.CustomPatterns, ref state))
                incomplete = true;
        }

        if (state.PrimaryKind is not null)
        {
            var merged = MergeSpans(state.MaskSpans);
            return new SecretDetection(state.PrimaryKind, state.Count, merged, incomplete || state.ForceIncomplete);
        }

        if (incomplete)
            return new SecretDetection(Loc.T("Services_Secret_UnverifiedIncomplete"), 1, Spans: [], IsIncomplete: true);

        if (LooksLikeStandaloneOpaqueToken(prepared.Clean.AsSpan(), opts))
        {
            var (origStart, origLength) = prepared.MapToOriginal(0, prepared.Clean.Length);
            if (origLength > 0 && !IsAllowlisted(text.AsSpan(origStart, origLength), opts.Allowlist))
            {
                var opaqueKind = Loc.T("Services_Secret_OpaqueToken");
                var span = new SecretSpan(origStart, origLength, opaqueKind, FormatPreview(text, origStart, origLength, "opaque login or API token"))
                {
                    CanonicalKind = "opaque login or API token",
                };
                return new SecretDetection(opaqueKind, 1, [span]);
            }
        }

        return null;
    }

    /// <summary>Replaces detected secret spans in <paramref name="text"/> with <see cref="MaskText"/>.</summary>
    public static string Mask(string text, SecretDetection? detection = null, SecretGuardOptions? options = null) =>
        MaskWithLocations(text, detection, options).MaskedText;

    /// <summary>Replaces detected secret spans in <paramref name="text"/> with <see cref="MaskText"/>,
    /// returning the masked text together with the start index of each inserted mask token.</summary>
    internal static (string MaskedText, IReadOnlyList<int> MaskStarts) MaskWithLocations(
        string text, SecretDetection? detection = null, SecretGuardOptions? options = null)
    {
        if (string.IsNullOrEmpty(text))
            return (text ?? "", []);

        detection ??= Detect(text, options);
        if (detection?.Spans is not { Count: > 0 } spans)
            return (text, []);

        var ordered = MergeSpans(spans);
        var sb = new StringBuilder(text.Length);
        var maskStarts = new List<int>(ordered.Count);
        var cursor = 0;
        foreach (var span in ordered)
        {
            if (span.Length <= 0 || span.Start < cursor || span.Start >= text.Length)
                continue;
            var end = Math.Min(text.Length, span.Start + span.Length);
            sb.Append(text, cursor, span.Start - cursor);
            maskStarts.Add(sb.Length);
            sb.Append(MaskText);
            cursor = end;
        }
        sb.Append(text, cursor, text.Length - cursor);
        return (sb.ToString(), maskStarts);
    }

    /// <summary>
    /// Replaces detected secret spans with unique placeholders (<c>⟪SECRET_1a2b3c4d_1⟫</c>) so text can be translated
    /// without sending secrets to the provider and restored locally afterward. A secret keeps its placeholder while the
    /// text around it is edited, so the finished parts of a long translation are not sent again.
    /// </summary>
    public static SecretMaskSession MaskForRoundTrip(string text, SecretDetection? detection = null, SecretGuardOptions? options = null)
    {
        if (string.IsNullOrEmpty(text))
            return new SecretMaskSession(text ?? "", [], HasTranslatableText: false);

        detection ??= Detect(text, options);
        if (detection?.Spans is not { Count: > 0 } spans)
            return new SecretMaskSession(text, [], HasTranslatableText: !string.IsNullOrWhiteSpace(text));

        var ordered = MergeSpans(spans);
        var sb = new StringBuilder(text.Length);
        var entries = new List<SecretMaskEntry>(ordered.Count);
        var numberByTag = new Dictionary<string, int>(StringComparer.Ordinal);
        var cursor = 0;
        var hasTranslatable = false;
        foreach (var span in ordered)
        {
            if (span.Length <= 0 || span.Start < cursor || span.Start >= text.Length)
                continue;
            var end = Math.Min(text.Length, span.Start + span.Length);
            if (!hasTranslatable && ContainsTranslatableChar(text.AsSpan(cursor, span.Start - cursor)))
                hasTranslatable = true;
            var original = text.Substring(span.Start, end - span.Start);
            var placeholder = NextPlaceholder(original, text, numberByTag);
            sb.Append(text, cursor, span.Start - cursor);
            sb.Append(placeholder);
            entries.Add(new SecretMaskEntry(placeholder, original, span.Kind));
            cursor = end;
        }
        if (!hasTranslatable && ContainsTranslatableChar(text.AsSpan(cursor, text.Length - cursor)))
            hasTranslatable = true;
        sb.Append(text, cursor, text.Length - cursor);
        return new SecretMaskSession(sb.ToString(), entries, hasTranslatable);
    }

    /// <summary>Whether <paramref name="translation"/> has the placeholders of <paramref name="source"/>, each as often and
    /// no other: only those are restored.</summary>
    internal static bool KeepsPlaceholders(string source, string translation) =>
        PlaceholdersIn(source).SequenceEqual(PlaceholdersIn(translation));

    static IEnumerable<string> PlaceholdersIn(string text) =>
        PlaceholderRegex().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal);

    // the form NextPlaceholder writes
    [GeneratedRegex(@"⟪SECRET_[0-9a-f]{8}_[0-9]+⟫")]
    private static partial Regex PlaceholderRegex();

    /// <summary>A keyed hash of the secret and a number that tells apart the placeholders with the same hash. A number
    /// whose placeholder the text already holds is skipped.</summary>
    static string NextPlaceholder(string secret, string text, Dictionary<string, int> numberByTag)
    {
        var hash = HMACSHA256.HashData(PlaceholderKey, Encoding.UTF8.GetBytes(secret));
        var tag = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        var number = numberByTag.GetValueOrDefault(tag);
        string placeholder;
        do placeholder = $"⟪SECRET_{tag}_{++number}⟫";
        while (text.Contains(placeholder, StringComparison.Ordinal));
        numberByTag[tag] = number;
        return placeholder;
    }

    /// <summary>
    /// Returns true when <paramref name="text"/> contains non-secret letters outside the detected spans
    /// (i.e. masking leaves actual content worth sending for translation).
    /// </summary>
    public static bool HasTranslatableTextOutsideSpans(string? text, SecretDetection? detection)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        if (detection?.Spans is not { Count: > 0 } spans)
            return ContainsTranslatableChar(text.AsSpan());

        var ordered = MergeSpans(spans);
        var cursor = 0;
        foreach (var span in ordered)
        {
            if (span.Length <= 0 || span.Start < cursor || span.Start >= text.Length)
                continue;
            if (ContainsTranslatableChar(text.AsSpan(cursor, span.Start - cursor)))
                return true;
            cursor = Math.Min(text.Length, span.Start + span.Length);
        }
        return ContainsTranslatableChar(text.AsSpan(cursor, text.Length - cursor));
    }

    static bool ContainsTranslatableChar(ReadOnlySpan<char> slice)
    {
        foreach (var ch in slice)
        {
            if (char.IsLetter(ch))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Produces a safe, redacted preview of a matched span (e.g. <c>sk-p…7890</c> or <c>••••</c>)
    /// so the user can identify which secret was flagged without exposing the credential.
    /// </summary>
    public static string FormatPreview(string text, SecretSpan span) =>
        FormatPreview(text, span.Start, span.Length, span.CanonicalKind ?? span.Kind);

    static string FormatPreview(string text, int start, int length, string kind)
    {
        if (start < 0 || length <= 0 || start + length > text.Length)
            return "••••";

        if (kind.Contains("private key", StringComparison.OrdinalIgnoreCase) ||
            kind.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            kind.Contains("card", StringComparison.OrdinalIgnoreCase))
            return "••••";

        var slice = text.AsSpan(start, length).Trim();
        if (slice.Length < 14 || slice.IndexOfAny("\r\n \t") >= 0)
            return "••••";

        return $"{slice[..4]}…{slice[^4..]}";
    }
}
