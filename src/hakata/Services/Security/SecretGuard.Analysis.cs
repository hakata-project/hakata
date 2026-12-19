using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Hakata.Infrastructure;

namespace Hakata.Services;

public static partial class SecretGuard
{
    static readonly string[] IgnoredFileExtensions =
    [
        ".dll", ".exe", ".cs", ".axaml", ".xaml", ".json", ".xml", ".yaml", ".yml",
        ".toml", ".ini", ".txt", ".md", ".pdf", ".png", ".jpg", ".jpeg", ".gif",
        ".svg", ".zip", ".gz", ".tar", ".nupkg", ".log", ".config", ".csproj", ".sln",
    ];

    static readonly HashSet<string> PlaceholderExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "undefined", "null", "none", "true", "false", "placeholder", "changeme",
        "replace_me", "replaceme", "redacted", "your_token", "your-token",
        "password", "passwd", "pwd", "secret", "token", "api_key", "apikey",
        "secret_key", "access_token", "refresh_token", "private_key", "client_secret",
        "string", "number", "integer", "boolean", "object", "array",
        "required", "optional", "missing", "invalid", "expired", "unknown",
        "default", "sample", "example", "dummy", "test", "testing",
    };

    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> PlaceholderExactSpan =
        PlaceholderExact.GetAlternateLookup<ReadOnlySpan<char>>();

    static readonly SearchValues<string> PlaceholderSubstrings = OrdIgnoreCase(
        "your_api_key", "your-api-key", "insert_your", "insert-your",
        "example_key", "example-key", "example_token", "example-token",
        "your_secret", "your-secret", "replace_with");

    static readonly SearchValues<char> InvisibleChars = SearchValues.Create(
        "\u00AD\u200B\u200C\u200D\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2060\u2066\u2067\u2068\u2069" +
        "\uFE00\uFE01\uFE02\uFE03\uFE04\uFE05\uFE06\uFE07\uFE08\uFE09\uFE0A\uFE0B\uFE0C\uFE0D\uFE0E\uFE0F\uFEFF");

    ref struct ScanState(string original, PreparedScan prepared, SecretGuardOptions options)
    {
        public List<(int Start, int End)>? MatchedSpans { get; private set; }
        public List<SecretSpan>? MaskSpans { get; private set; }
        public string? PrimaryKind { get; private set; }
        public int Count { get; private set; }
        public bool HasAwsAccessKey { get; private set; }
        public bool ForceIncomplete { get; set; }
        public SecretGuardOptions Options { get; } = options;

        public readonly bool Overlaps(int start, int end)
        {
            if (MatchedSpans is null) return false;
            foreach (var (s, e) in MatchedSpans)
            {
                if (start < e && end > s)
                    return true;
            }
            return false;
        }

        public bool TryAdd(int matchStart, int matchEnd, int maskStart, int maskEnd, string kind, string kindKey)
        {
            // Deduplicate on the actual secret span rather than broad surrounding syntax so a wide
            // wrapper match (e.g. curl flags, URL auth, SAS query, GCP JSON) cannot hide distinct secrets inside it.
            var spanStart = maskEnd > maskStart ? maskStart : matchStart;
            var spanEnd = maskEnd > maskStart ? maskEnd : matchEnd;
            if (Overlaps(spanStart, spanEnd))
                return true;

            var (origStart, origLength) = prepared.MapToOriginal(maskStart, maskEnd);
            if (origLength > 0 && IsAllowlisted(original.AsSpan(origStart, origLength), Options.Allowlist))
                return true;

            if (Count >= MaxMatches)
                return false;

            MatchedSpans ??= [];
            MatchedSpans.Add((spanStart, spanEnd));

            var localizedKind = Loc.T(kindKey);
            if (origLength > 0)
            {
                MaskSpans ??= [];
                var preview = FormatPreview(original, origStart, origLength, kind);
                MaskSpans.Add(new SecretSpan(origStart, origLength, localizedKind, preview)
                {
                    CanonicalKind = kind,
                });
            }

            if (string.Equals(kind, "AWS access key", StringComparison.Ordinal))
                HasAwsAccessKey = true;

            PrimaryKind ??= localizedKind;
            Count++;
            return true;
        }
    }

    static bool RunRuleBucket(string scan, ReadOnlySpan<char> scanSpan, Rule[] rules, SecretProtectionLevel level, ref ScanState state)
    {
        var complete = true;
        foreach (var rule in rules)
        {
            if (rule.MinLevel > level)
                continue;
            if (!MatchesPreFilter(scanSpan, rule))
                continue;

            try
            {
                // Zero-allocation fast path for full-match rules (no group extraction needed).
                if (!rule.MaskGroup1 && !rule.CheckPlaceholderGroup)
                {
                    foreach (var m in rule.Pattern.EnumerateMatches(scanSpan))
                    {
                        var candidate = scanSpan.Slice(m.Index, m.Length);
                        if (ValidateCandidate(scanSpan, rule, candidate, candidate, m.Index))
                        {
                            if (!state.TryAdd(m.Index, m.Index + m.Length, m.Index, m.Index + m.Length, rule.Kind, rule.KindKey))
                            {
                                complete = false;
                                break;
                            }
                            if (IsUnterminatedPrivateKey(rule.Kind, candidate))
                                state.ForceIncomplete = true;
                        }
                    }
                    continue;
                }

                var match = rule.Pattern.Match(scan);
                while (match.Success)
                {
                    if (TryValidateRuleMatch(scanSpan, rule, match, out var maskStart, out var maskEnd))
                    {
                        if (!state.TryAdd(match.Index, match.Index + match.Length, maskStart, maskEnd, rule.Kind, rule.KindKey))
                        {
                            complete = false;
                            break;
                        }
                    }
                    match = match.NextMatch();
                }
            }
            catch (RegexMatchTimeoutException)
            {
                complete = false;
            }
        }
        return complete;
    }

    static bool IsUnterminatedPrivateKey(string kind, ReadOnlySpan<char> match) =>
        (string.Equals(kind, "private key", StringComparison.Ordinal) &&
         !match.Contains("-----END ".AsSpan(), StringComparison.Ordinal)) ||
        (string.Equals(kind, "PuTTY private key", StringComparison.Ordinal) &&
         !match.Contains("Private-MAC:".AsSpan(), StringComparison.Ordinal));

    static bool TryValidateRuleMatch(ReadOnlySpan<char> scanSpan, in Rule rule, Match match, out int maskStart, out int maskEnd)
    {
        Group? captured = null;
        for (var i = 1; i < match.Groups.Count; i++)
        {
            if (match.Groups[i].Success)
            {
                captured = match.Groups[i];
                break;
            }
        }

        var fullSlice = scanSpan.Slice(match.Index, match.Length);
        var candidateIndex = rule.CheckPlaceholderGroup && captured is not null ? captured.Index : match.Index;
        var candidateLength = rule.CheckPlaceholderGroup && captured is not null ? captured.Length : match.Length;
        var candidate = scanSpan.Slice(candidateIndex, candidateLength);

        if (rule.MaskGroup1 && captured is not null)
        {
            maskStart = captured.Index;
            maskEnd = captured.Index + captured.Length;
        }
        else
        {
            maskStart = match.Index;
            maskEnd = match.Index + match.Length;
        }

        var codeIndex = captured is not null ? captured.Index : match.Index;
        return ValidateCandidate(scanSpan, rule, fullSlice, candidate, codeIndex);
    }

    static bool ValidateCandidate(
        ReadOnlySpan<char> scanSpan,
        in Rule rule,
        ReadOnlySpan<char> fullSlice,
        ReadOnlySpan<char> candidate,
        int codeIndex)
    {
        if (IsPlaceholder(candidate))
            return false;
        if (rule.RequireTokenShape && !HasTokenCharacterMix(candidate))
            return false;
        if (rule.RequireDigit && !candidate.ContainsAnyInRange('0', '9'))
            return false;
        if (rule.AllowPlainLowercasePassword && IsLikelyProseWordForAssignment(fullSlice, candidate))
            return false;
        if (rule.IgnoreCodeExpressions && IsCode(scanSpan, codeIndex, candidate))
            return false;

        return rule.Validator switch
        {
            ExtraValidator.JwtHeader => IsValidJwtHeader(candidate),
            ExtraValidator.BasicAuthBase64 => IsValidBasicAuthBase64(candidate),
            ExtraValidator.LuhnCard => PassesLuhn(candidate),
            _ => true,
        };
    }

    static bool ScanCurlCredentials(string scan, ref ScanState state)
    {
        try
        {
            var scanSpan = scan.AsSpan();
            foreach (var cmd in CurlCommandLineRegex().EnumerateMatches(scanSpan))
            {
                var cmdStart = cmd.Index;
                var cmdText = scan.Substring(cmdStart, cmd.Length);
                var flag = CurlCredentialFlagRegex().Match(cmdText);
                while (flag.Success)
                {
                    var valGroup = flag.Groups[1].Success ? flag.Groups[1] : flag.Groups[2];
                    if (valGroup.Success)
                    {
                        var valSlice = scanSpan.Slice(cmdStart + valGroup.Index, valGroup.Length);
                        if (!IsPlaceholder(valSlice))
                        {
                            var mStart = cmdStart + flag.Index;
                            var mEnd = mStart + flag.Length;
                            var vStart = cmdStart + valGroup.Index;
                            var vEnd = vStart + valGroup.Length;
                            if (!state.TryAdd(mStart, mEnd, vStart, vEnd, "curl credentials", "Services_Secret_CurlCredentials"))
                                return false;
                        }
                    }
                    flag = flag.NextMatch();
                }
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    static bool ScanCookieHeaders(string scan, ref ScanState state)
    {
        try
        {
            var scanSpan = scan.AsSpan();
            foreach (var header in CookieHeaderLineRegex().EnumerateMatches(scanSpan))
            {
                var lineStart = header.Index;
                var line = scan.Substring(lineStart, header.Length);
                var pair = SensitiveCookiePairRegex().Match(line);
                while (pair.Success)
                {
                    var valGroup = pair.Groups[1];
                    if (valGroup.Success)
                    {
                        var valSlice = scanSpan.Slice(lineStart + valGroup.Index, valGroup.Length);
                        if (!IsPlaceholder(valSlice))
                        {
                            var mStart = lineStart + pair.Index;
                            var mEnd = mStart + pair.Length;
                            var vStart = lineStart + valGroup.Index;
                            var vEnd = vStart + valGroup.Length;
                            if (!state.TryAdd(mStart, mEnd, vStart, vEnd, "session cookie", "Services_Secret_SessionCookie"))
                                return false;
                        }
                    }
                    pair = pair.NextMatch();
                }
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    static bool ScanAwsPairedSecrets(ReadOnlySpan<char> scanSpan, ref ScanState state)
    {
        try
        {
            foreach (var match in AwsPairedSecretCandidateRegex().EnumerateMatches(scanSpan))
            {
                var candidate = scanSpan.Slice(match.Index, match.Length);
                if (!state.Overlaps(match.Index, match.Index + match.Length) &&
                    !IsPlaceholder(candidate) &&
                    HasTokenCharacterMix(candidate) &&
                    ShannonEntropy(candidate) >= 3.8)
                {
                    if (!state.TryAdd(match.Index, match.Index + match.Length, match.Index, match.Index + match.Length, "AWS secret access key", "Services_Secret_AwsSecretAccessKey"))
                        return false;
                }
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    static bool ScanContextualEntropySecrets(string scan, ReadOnlySpan<char> scanSpan, ref ScanState state)
    {
        if (!scanSpan.ContainsAny(ContextKeywordTriggerValues))
            return true;

        const int contextProximityChars = 72;
        const int maxContextTokenLen = 1024;
        var minEntropy = state.Options.Level == SecretProtectionLevel.Strict ? 3.2 : 3.45;
        var minLen = state.Options.Level == SecretProtectionLevel.Strict ? 12 : 16;

        try
        {
            foreach (var kw in ContextKeywordRegex().EnumerateMatches(scanSpan))
            {
                var windowStart = kw.Index + kw.Length;
                if (scanSpan.Length - windowStart < minLen)
                    continue;

                // Tokens must start within 72 chars of the keyword (and before any blank line),
                // but the slice extends far enough to avoid truncating long secrets at offset 72.
                var windowLen = Math.Min(contextProximityChars + maxContextTokenLen + 1, scanSpan.Length - windowStart);
                var window = scanSpan.Slice(windowStart, windowLen);
                var blankIdx = window.IndexOf("\n\n".AsSpan(), StringComparison.Ordinal);
                if (blankIdx >= 0) window = window[..blankIdx];
                blankIdx = window.IndexOf("\r\n\r\n".AsSpan(), StringComparison.Ordinal);
                if (blankIdx >= 0) window = window[..blankIdx];

                foreach (var tok in ContextTokenCandidateRegex().EnumerateMatches(window))
                {
                    if (tok.Index >= contextProximityChars) break;
                    if (tok.Length < minLen) continue;
                    var absStart = windowStart + tok.Index;
                    var absEnd = absStart + tok.Length;
                    var val = window.Slice(tok.Index, tok.Length);
                    if (!state.Overlaps(absStart, absEnd) &&
                        IsContextualSecretCandidate(scanSpan, absStart, val, minEntropy))
                    {
                        if (!state.TryAdd(absStart, absEnd, absStart, absEnd, "secret in context", "Services_Secret_SecretInContext"))
                            return false;
                    }
                }
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    static bool IsContextualSecretCandidate(ReadOnlySpan<char> scanSpan, int absStart, ReadOnlySpan<char> val, double minEntropy)
    {
        if (IsPlaceholder(val))
            return false;
        if (val.Contains("://".AsSpan(), StringComparison.Ordinal) || Guid.TryParse(val, out _))
            return false;
        if (absStart > 0 && scanSpan[absStart - 1] is not ('"' or '\'' or '`') && CodeExpressionRegex().IsMatch(val))
            return false;

        foreach (var ext in IgnoredFileExtensions)
        {
            if (val.EndsWith(ext.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hasSymbol = false;
        var isAllHex = true;
        foreach (var ch in val)
        {
            if (ch is >= 'A' and <= 'Z') { hasUpper = true; if (ch > 'F') isAllHex = false; }
            else if (ch is >= 'a' and <= 'z') { hasLower = true; if (ch > 'f') isAllHex = false; }
            else if (ch is >= '0' and <= '9') { hasDigit = true; }
            else { hasSymbol = true; isAllHex = false; }
        }

        if (!hasDigit || (!hasUpper && !hasLower))
            return false;

        if (val.IndexOfAny('.', '-') >= 0 && val.IndexOfAny("/+=!") < 0)
        {
            if (IsMultiSegmentWithoutRandomPart(val))
                return false;
        }

        var classes = (hasUpper ? 1 : 0) + (hasLower ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
        if (classes < 3 && !(isAllHex && val.Length >= 32))
            return false;

        return ShannonEntropy(val) >= minEntropy;
    }

    static bool ScanCustomPatterns(string scan, IReadOnlyList<string> patterns, ref ScanState state)
    {
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            Regex regex;
            try
            {
                regex = new Regex(raw, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            catch (ArgumentException)
            {
                continue;
            }

            try
            {
                var match = regex.Match(scan);
                while (match.Success)
                {
                    if (match.Length > 0)
                    {
                        var target = match.Groups.Count > 1 && match.Groups[1].Success ? match.Groups[1] : match;
                        if (!state.TryAdd(match.Index, match.Index + match.Length, target.Index, target.Index + target.Length, "custom secret pattern", "Services_Secret_CustomPattern"))
                            return false;
                    }
                    match = match.NextMatch();
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        return true;
    }

    static bool IsValidJwtHeader(ReadOnlySpan<char> token)
    {
        var dot = token.IndexOf('.');
        if (dot < 4) return false;

        var headerB64 = token[..dot];
        if (headerB64.Length > 512) return false;

        Span<byte> decoded = stackalloc byte[384];
        if (Base64Url.DecodeFromChars(headerB64, decoded, out _, out var written) != OperationStatus.Done)
            return false;
        if (written < 7 || decoded[0] != (byte)'{')
            return false;

        var json = decoded[..written];
        return json.IndexOf("\"alg\""u8) >= 0 ||
               json.IndexOf("\"enc\""u8) >= 0 ||
               json.IndexOf("\"typ\""u8) >= 0;
    }

    static bool IsValidBasicAuthBase64(ReadOnlySpan<char> base64)
    {
        if (base64.Length > 512) return false;

        Span<byte> bytes = stackalloc byte[384];
        if (!Convert.TryFromBase64Chars(base64, bytes, out var written) || written < 3)
            return false;

        var slice = bytes[..written];
        var colon = slice.IndexOf((byte)':');
        if (colon <= 0 || colon >= slice.Length - 1) return false;

        foreach (var b in slice)
        {
            if (b < 0x20 || b == 0x7F)
                return false;
        }
        return true;
    }

    static bool PassesLuhn(ReadOnlySpan<char> candidate)
    {
        var sum = 0;
        var digitCount = 0;
        var alt = false;
        for (var i = candidate.Length - 1; i >= 0; i--)
        {
            var ch = candidate[i];
            if (ch is ' ' or '-') continue;
            if (ch is < '0' or > '9') return false;
            var n = ch - '0';
            if (alt)
            {
                n *= 2;
                if (n > 9) n -= 9;
            }
            sum += n;
            alt = !alt;
            digitCount++;
        }
        return digitCount is >= 13 and <= 19 && sum % 10 == 0;
    }

    static bool IsAllowlisted(ReadOnlySpan<char> value, IReadOnlyList<string>? allowlist)
    {
        if (allowlist is not { Count: > 0 })
            return false;

        var trimmed = value.Trim();
        foreach (var entry in allowlist)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            if (trimmed.Equals(entry.AsSpan().Trim(), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static IReadOnlyList<SecretSpan> MergeSpans(IReadOnlyList<SecretSpan>? spans)
    {
        if (spans is null || spans.Count == 0)
            return [];
        if (spans.Count == 1)
            return spans[0].Length > 0 ? spans : [];

        var sorted = new List<SecretSpan>(spans);
        sorted.Sort(static (a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : b.Length.CompareTo(a.Length);
        });

        var merged = new List<SecretSpan>(sorted.Count);
        foreach (var span in sorted)
        {
            if (span.Length <= 0) continue;
            if (merged.Count == 0)
            {
                merged.Add(span);
                continue;
            }

            var prev = merged[^1];
            var prevEnd = prev.Start + prev.Length;
            var curEnd = span.Start + span.Length;
            if (span.Start <= prevEnd)
            {
                if (curEnd > prevEnd)
                    merged[^1] = prev with { Length = curEnd - prev.Start };
            }
            else
            {
                merged.Add(span);
            }
        }
        return merged;
    }

    readonly record struct PreparedScan(string Clean, string Scan, int StartOffset, int[]? OrigIndices, bool Truncated)
    {
        public (int Start, int Length) MapToOriginal(int scanStart, int scanEnd)
        {
            if (scanEnd <= scanStart) return (0, 0);
            if (OrigIndices is null)
                return (StartOffset + scanStart, scanEnd - scanStart);

            var s = Math.Clamp(scanStart, 0, OrigIndices.Length - 1);
            var eLast = Math.Clamp(scanEnd - 1, s, OrigIndices.Length - 1);
            var origStart = OrigIndices[s];
            var origEnd = OrigIndices[eLast] + 1;
            return (origStart, Math.Max(0, origEnd - origStart));
        }
    }

    static PreparedScan PrepareScan(string text)
    {
        var span = text.AsSpan();
        var start = 0;
        while (start < span.Length && (char.IsWhiteSpace(span[start]) || InvisibleChars.Contains(span[start])))
            start++;

        var end = span.Length;
        while (end > start && (char.IsWhiteSpace(span[end - 1]) || InvisibleChars.Contains(span[end - 1])))
            end--;

        var inner = span.Slice(start, end - start);
        var hasInvisible = inner.IndexOfAny(InvisibleChars) >= 0;

        string clean;
        int[]? origIndices = null;
        if (!hasInvisible)
        {
            clean = start == 0 && end == text.Length ? text : text[start..end];
        }
        else
        {
            var sb = new StringBuilder(inner.Length);
            var map = new List<int>(inner.Length);
            for (var i = start; i < end; i++)
            {
                var ch = span[i];
                if (InvisibleChars.Contains(ch)) continue;
                sb.Append(ch);
                map.Add(i);
            }
            clean = sb.ToString();
            origIndices = map.ToArray();
        }

        var truncated = clean.Length > MaxScanChars;
        var scan = truncated ? clean[..MaxScanChars] : clean;
        return new PreparedScan(clean, scan, start, origIndices, truncated);
    }

    static bool IsCode(ReadOnlySpan<char> scanSpan, int index, ReadOnlySpan<char> value) =>
        (index == 0 || scanSpan[index - 1] is not ('"' or '\'')) &&
        CodeExpressionRegex().IsMatch(value);

    static bool HasTokenCharacterMix(ReadOnlySpan<char> value)
    {
        var hasUpper = false;
        var hasLower = false;
        foreach (var ch in value)
        {
            if (ch is >= '0' and <= '9') return true;
            if (ch is >= 'A' and <= 'Z') { hasUpper = true; if (hasLower) return true; }
            else if (ch is >= 'a' and <= 'z') { hasLower = true; if (hasUpper) return true; }
        }
        return false;
    }

    static bool IsLikelyProseWordForAssignment(ReadOnlySpan<char> fullMatch, ReadOnlySpan<char> value)
    {
        var v = value.Trim().Trim("\"'");
        if (fullMatch.Contains("password".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            fullMatch.Contains("passwd".AsSpan(), StringComparison.OrdinalIgnoreCase))
            return false;

        if (v.Length < 20)
        {
            foreach (var ch in v)
            {
                if (ch is not (>= 'a' and <= 'z'))
                    return false;
            }
            return true;
        }
        return false;
    }

    static bool IsPlaceholder(ReadOnlySpan<char> value)
    {
        var v = value.Trim().Trim("\"'");
        if (v.IsEmpty) return true;

        var first = v[0];
        var last = v[^1];
        if ((first == '<' && last == '>') ||
            (first == '[' && last == ']') ||
            (last == '}' && v.StartsWith("${".AsSpan(), StringComparison.Ordinal)) ||
            (v.StartsWith("{{".AsSpan(), StringComparison.Ordinal) && v.EndsWith("}}".AsSpan(), StringComparison.Ordinal)))
            return true;

        if (PlaceholderExactSpan.Contains(v))
            return true;

        if (v.ContainsAny(PlaceholderSubstrings))
            return true;

        // Zero-allocation check for repeated-character placeholders ("********", "sk-xxxx...", "ghp_xxxx...", "sk_live_0000...").
        var body = StripKnownPrefix(v);
        if (body.Length >= 8)
        {
            char c0 = '\0', c1 = '\0';
            var distinct = 0;
            foreach (var ch in body)
            {
                if (ch is '-' or '_') continue;
                var lower = ch is >= 'A' and <= 'Z' ? (char)(ch | 0x20) : ch;
                if (distinct == 0) { c0 = lower; distinct = 1; }
                else if (lower == c0) continue;
                else if (distinct == 1) { c1 = lower; distinct = 2; }
                else if (lower == c1) continue;
                else { distinct = 3; break; }
            }
            if (distinct <= 2)
                return true;
        }

        return false;
    }

    static ReadOnlySpan<char> StripKnownPrefix(ReadOnlySpan<char> v)
    {
        var body = v;
        for (var pass = 0; pass < 2; pass++)
        {
            var sep = body.IndexOfAny('-', '_');
            if (sep >= 1 && sep <= 8 && body.Length - sep - 1 >= 8)
                body = body[(sep + 1)..];
            else
                break;
        }
        return body;
    }

    static bool LooksLikeStandaloneOpaqueToken(ReadOnlySpan<char> trimmed, SecretGuardOptions options)
    {
        var minLen = options.Level == SecretProtectionLevel.Strict ? 20 : 24;
        if (trimmed.Length < minLen || trimmed.Length > 1024)
            return false;

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
                return false;
        }

        if (trimmed.Contains("://".AsSpan(), StringComparison.Ordinal) ||
            trimmed[0] == '/' ||
            trimmed.StartsWith("./".AsSpan(), StringComparison.Ordinal) ||
            trimmed.StartsWith("../".AsSpan(), StringComparison.Ordinal) ||
            (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/')))
            return false;

        if (Guid.TryParse(trimmed, out _))
            return false;

        foreach (var ext in IgnoredFileExtensions)
        {
            if (trimmed.EndsWith(ext.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hasSymbol = false;
        var isAllHex = true;

        foreach (var ch in trimmed)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                hasUpper = true;
                if (ch > 'F') isAllHex = false;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                hasLower = true;
                if (ch > 'f') isAllHex = false;
            }
            else if (ch is >= '0' and <= '9')
            {
                hasDigit = true;
            }
            else if (ch is '_' or '-' or '.' or '+' or '/' or '=' or '~')
            {
                hasSymbol = true;
                isAllHex = false;
            }
            else if (options.Level >= SecretProtectionLevel.Strict &&
                     ch is '!' or '@' or '#' or '$' or '%' or '^' or '&' or '*' or '(' or ')')
            {
                hasSymbol = true;
                isAllHex = false;
            }
            else
            {
                return false;
            }
        }

        if (!hasDigit || (!hasUpper && !hasLower) || isAllHex)
            return false;

        if (IsPlaceholder(trimmed))
            return false;

        if (trimmed.IndexOfAny('.', '-') >= 0 && trimmed.IndexOfAny("/+=~!#$%^&*()") < 0)
        {
            if (IsMultiSegmentWithoutRandomPart(trimmed))
                return false;
        }

        var entropy = ShannonEntropy(trimmed);
        var classes = (hasUpper ? 1 : 0) + (hasLower ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
        var threshold = options.Level == SecretProtectionLevel.Strict ? 3.2 : 3.4;
        return (classes >= 3 && entropy >= threshold) || (trimmed.Length >= 32 && entropy >= threshold + 0.2);
    }

    static bool IsMultiSegmentWithoutRandomPart(ReadOnlySpan<char> value)
    {
        var segments = 0;
        var hasRandom = false;
        var rest = value;
        while (!rest.IsEmpty)
        {
            var sep = rest.IndexOfAny('.', '-');
            var seg = sep < 0 ? rest : rest[..sep];
            rest = sep < 0 ? ReadOnlySpan<char>.Empty : rest[(sep + 1)..];
            if (seg.IsEmpty) continue;

            segments++;
            if (!hasRandom && seg.Length >= 12)
            {
                var hasLetter = false;
                var hasDigit = false;
                foreach (var ch in seg)
                {
                    if (char.IsLetter(ch)) hasLetter = true;
                    else if (char.IsDigit(ch)) hasDigit = true;
                    if (hasLetter && hasDigit) break;
                }
                if (hasLetter && hasDigit && ShannonEntropy(seg) >= 3.1)
                    hasRandom = true;
            }
        }
        return segments >= 3 && !hasRandom;
    }

    static double ShannonEntropy(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return 0;

        Span<int> ascii = stackalloc int[128];
        Dictionary<char, int>? nonAscii = null;
        var total = value.Length;
        foreach (var ch in value)
        {
            if (ch < 128)
            {
                ascii[ch]++;
            }
            else
            {
                nonAscii ??= [];
                nonAscii.TryGetValue(ch, out var cur);
                nonAscii[ch] = cur + 1;
            }
        }

        double entropy = 0;
        var invTotal = 1.0 / total;
        for (var i = 0; i < ascii.Length; i++)
        {
            var c = ascii[i];
            if (c == 0) continue;
            var p = c * invTotal;
            entropy -= p * Math.Log2(p);
        }
        if (nonAscii is not null)
        {
            foreach (var c in nonAscii.Values)
            {
                var p = c * invTotal;
                entropy -= p * Math.Log2(p);
            }
        }
        return entropy;
    }

    static readonly SearchValues<string> ContextKeywordTriggerValues = OrdIgnoreCase(
        "password", "passwd", "secret", "token", "api key", "apikey", "api_key", "auth", "credential", "bearer",
        "парол", "токен", "ключ", "секрет", "доступ");

    [GeneratedRegex(@"\b(?:Cookie|Set-Cookie)\s*:[^\r\n]{1,2048}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex CookieHeaderLineRegex();

    [GeneratedRegex(@"\b(?:session(?:id|_id)?|sid|ssid|auth(?:_?token)?|access_token|refresh_token|id_token|jwt|__Secure-[A-Za-z0-9._-]+|__Host-[A-Za-z0-9._-]+|connect\.sid|JSESSIONID|PHPSESSID|ASP\.NET_SessionId|remember_token|user_session)\s*=\s*([A-Za-z0-9._~%+/=-]{12,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex SensitiveCookiePairRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/=])[A-Za-z0-9+/]{40}(?![A-Za-z0-9+/=])", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AwsPairedSecretCandidateRegex();

    [GeneratedRegex(@"(?:\b(?:password|passwd|secret|token|api[_ -]?key|auth(?:_?key)?|credential|bearer)\b|(?:парол[ьяюем]?|токен[ауео]?|ключ[ауео]?|секрет[ауео]?|доступ[ауео]?))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex ContextKeywordRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9._~+/=-])[A-Za-z0-9][A-Za-z0-9._~+/=!@#$%^&*-]{11,1023}(?![A-Za-z0-9._~+/=-])", RegexOptions.CultureInvariant, 50)]
    private static partial Regex ContextTokenCandidateRegex();
}
