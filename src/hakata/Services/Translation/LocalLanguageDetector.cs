using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text;
using Hakata.Models;

namespace Hakata.Infrastructure;

public sealed record LanguageDetectionResult(string Iso, double Confidence);

/// <summary>
/// Zero-token statistical + Unicode-script language detector.
/// The script alone names most languages; the ones that share a script are told apart by letter trigrams and frequent words.
/// </summary>
public static partial class LocalLanguageDetector
{
    enum ScriptFamily
    {
        Other,
        Latin,
        Cyrillic,
        Arabic,
        Greek,
        Hebrew,
        Thai,
        Hangul,
        Kana,
        Han,
        Georgian,
        Armenian,
        Devanagari,
        Bengali,
        Tamil,
        Telugu,
        Kannada,
        Malayalam,
        Gujarati,
        Gurmukhi,
        Oriya,
        Burmese,
        Khmer,
        Lao,
        Sinhala,
        Ethiopic,
        Thaana,
    }

    const int ScriptCount = (int)ScriptFamily.Thaana + 1;
    const int MaxMarkupScan = 2048;
    /// <summary>For a text that the detector can name but the model should check: below every threshold of the callers.</summary>
    const double UnsureConfidence = 0.65;

    readonly record struct ScriptMapping(string Iso, double Confidence);
    readonly record struct ExpectedScripts(ScriptFamily Primary, ScriptFamily Secondary = ScriptFamily.Other);
    readonly record struct ScriptScanMetrics(int TotalLetters, int PlainLatinInRuns, int NonIdentLatin, int NonIdentLatinWords);

    static readonly ScriptMapping?[] UniqueScriptIsoByFamily = CreateUniqueScriptIsos();

    // Chinese pronouns, particles, and simplified-only characters absent from Japanese Joyo/JIS kanji.
    // Safe for both ja (detecting JA+ZH mixes) and zh (confirming Chinese prose over Japanese kanji).
    const string ChineseExclusive =
        "你她吗嗎呢吧啊么麼很哪怎您咱们們这还给让谁请为说对时过气园电脑动经发开关书买卖认识听见读错误检测报处网际欢谢够应该虽进运选择设备码视频语译简帮须统驱软录页车东长业问题样从现头饭话调论证变总线级结继续练习门间难离杂飞马验鱼鸟龙齐费资质贵转轻较输办达边钱铁键钟风顺预领显图团压实传两乐权广联艺药卫觉观览计赞释阅隐灵";

    // Additional Traditional Chinese forms whose modern Japanese Shinjitai counterparts use different codepoints.
    // Checked only when kana == 0 (pure-Han text) so Japanese text containing kyujitai or 這う is unaffected.
    // Excludes 个 and common Japanese Jinmeiyo Kyujitai surname/institution kanji (邊, 齊, 國, 學, 廣, 萬).
    const string ChineseTraditionalOnly =
        "這沒氣會來經腦體發關點寫讀聽賣應當實將從傳轉區壓處據畫圖團變顯驗檢總譯證讓歡鐵錢錄說對與裡辦檔灣臺兩號條樣樂權數聲藝藥覺觀覽觸贊輕辭醫釋閱隨隱雙雜靈靜餘黨";

    static readonly SearchValues<char> ChineseExclusiveChars = SearchValues.Create(ChineseExclusive);
    static readonly SearchValues<char> ChineseZhChars = SearchValues.Create(ChineseExclusive + ChineseTraditionalOnly);

    static readonly FrozenDictionary<string, ExpectedScripts> IsoToScript = BuildIsoToScript();
    static readonly FrozenDictionary<string, ExpectedScripts>.AlternateLookup<ReadOnlySpan<char>> IsoToScriptLookup =
        IsoToScript.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// Detects the language ISO-639-1 code locally with zero API tokens.
    /// Returns null when the input is too ambiguous (e.g. a single shared word or unsupported script).
    /// </summary>
    public static string? DetectUnambiguous(string? text) =>
        TryDetectCore(text.AsSpan(), null, out var iso, out _) ? iso : null;

    /// <summary>
    /// Detects the language and returns a confidence score in [0, 1], or null when ambiguous.
    /// </summary>
    /// <param name="ownLanguages">
    /// Codes of the languages the user works with, as this detector returns them. They raise the confidence in such a
    /// language, but never change which language is found.
    /// </param>
    public static LanguageDetectionResult? Detect(string? text, IReadOnlySet<string>? ownLanguages = null) =>
        TryDetectCore(text.AsSpan(), ownLanguages, out var iso, out var confidence)
            ? new LanguageDetectionResult(iso, confidence)
            : null;

    /// <summary>
    /// Checks script compatibility with <paramref name="sourceIso"/> and, when incompatible,
    /// performs local language detection in the same pass without rescanning <paramref name="text"/>.
    /// </summary>
    public static bool CheckScriptAndDetect(
        string? text, string? sourceIso, out LanguageDetectionResult? detected, IReadOnlySet<string>? ownLanguages = null)
    {
        detected = null;
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sourceIso) ||
            string.Equals(sourceIso, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = ExpectedScriptFor(sourceIso.AsSpan());
        if (expected is null) return false;

        var span = text.AsSpan();
        Span<int> scriptCounts = stackalloc int[ScriptCount];
        var metrics = ScanScripts(span, scriptCounts);
        if (metrics.TotalLetters == 0) return false;

        if (!IsExpectedScriptMismatch(scriptCounts, metrics.TotalLetters, expected.Value))
            return false;

        if (TryDetectFromScanned(span, scriptCounts, metrics, ownLanguages, out var iso, out var confidence))
            detected = new LanguageDetectionResult(iso, confidence);
        return true;
    }

    static bool TryDetectCore(
        ReadOnlySpan<char> text, IReadOnlySet<string>? ownLanguages, out string iso, out double confidence)
    {
        iso = string.Empty;
        confidence = 0;
        if (text.IsWhiteSpace()) return false;

        Span<int> scriptCounts = stackalloc int[ScriptCount];
        var metrics = ScanScripts(text, scriptCounts);
        if (metrics.TotalLetters == 0) return false;

        return TryDetectFromScanned(text, scriptCounts, metrics, ownLanguages, out iso, out confidence);
    }

    static bool TryDetectFromScanned(
        ReadOnlySpan<char> text,
        ReadOnlySpan<int> scriptCounts,
        ScriptScanMetrics metrics,
        IReadOnlySet<string>? ownLanguages,
        out string iso,
        out double confidence)
    {
        var totalLetters = metrics.TotalLetters;
        // 1. Unique scripts (instant 100% identification, 0 tokens).
        // Even a single Kana or >=2 Hangul/Han characters mixed with English product names
        // (e.g. "TypeScriptのUIを改善してGitHubに公開したい") identifies the language.
        var kana = scriptCounts[(int)ScriptFamily.Kana];
        var han = scriptCounts[(int)ScriptFamily.Han];
        var hangul = scriptCounts[(int)ScriptFamily.Hangul];
        var cyrillic = scriptCounts[(int)ScriptFamily.Cyrillic];
        var arabic = scriptCounts[(int)ScriptFamily.Arabic];
        var latin = scriptCounts[(int)ScriptFamily.Latin];

        var jaCount = kana + han;
        if (kana >= 1 &&
            cyrillic * 2 <= jaCount &&
            arabic * 2 <= jaCount &&
            hangul * 2 <= jaCount &&
            (jaCount * 10 >= totalLetters * 3 ||
             (totalLetters <= 16 && jaCount + latin == totalLetters && metrics.PlainLatinInRuns == 0)))
        {
            iso = "ja";
            var isMixedJa = IsMixedWithOtherScripts(jaCount, latin, metrics) ||
                            (han > 0 && ContainsNonIgnoredAny(text, ChineseExclusiveChars));
            confidence = isMixedJa ? UnsureConfidence : 1.0;
            return true;
        }

        if (hangul >= 2 &&
            cyrillic * 2 <= hangul &&
            arabic * 2 <= hangul &&
            jaCount * 2 <= hangul &&
            hangul * 10 >= totalLetters * 2)
        {
            iso = "ko";
            var isMixedKo = IsMixedWithOtherScripts(hangul, latin, metrics);
            confidence = isMixedKo ? UnsureConfidence : 1.0;
            return true;
        }

        if (han >= 2 &&
            kana == 0 &&
            cyrillic * 2 <= han &&
            arabic * 2 <= han &&
            hangul * 2 <= han &&
            han * 10 >= totalLetters * 3)
        {
            iso = "zh";
            var isMixedZh = IsMixedWithOtherScripts(han, latin, metrics);
            // Pure-Han compounds without Chinese grammar/function characters (e.g. 設定画面 or Japanese headlines)
            // stay below the auto-route threshold so LLM detection disambiguates ja vs zh.
            confidence = han > 12 && !isMixedZh && ContainsNonIgnoredAny(text, ChineseZhChars) ? 0.95 : UnsureConfidence;
            return true;
        }

        // A unique script can only reach >= 60% if none of the shared scripts exceed 40%.
        if (latin * 10 <= totalLetters * 4 &&
            cyrillic * 10 <= totalLetters * 4 &&
            arabic * 10 <= totalLetters * 4 &&
            TryUniqueScript(scriptCounts, metrics, out iso, out confidence))
        {
            return true;
        }

        // 2. Scripts of several languages.
        // Prefer Cyrillic / Arabic over Latin when Latin is likely embedded tech terms/names (>=25% non-Latin).
        var cjk = jaCount + hangul;
        LanguageTable table;
        // some letters of another script in a text can be a message among code, logs, or another language
        bool isMixed;
        if (cyrillic >= 3 && cyrillic * 10 >= totalLetters * 2.5 && cyrillic >= arabic && cyrillic > cjk)
        {
            table = LanguageTable.Cyrillic;
            isMixed = IsMixedWithOtherScripts(cyrillic, latin, metrics);
        }
        else if (arabic >= 3 && arabic * 10 >= totalLetters * 2.5 && arabic > cjk)
        {
            table = LanguageTable.Arabic;
            isMixed = IsMixedWithOtherScripts(arabic, latin, metrics);
        }
        else if (latin * 10 >= totalLetters * 5 && latin > cjk * 2)
        {
            table = LanguageTable.Latin;
            var otherLetters = totalLetters - latin;
            isMixed = otherLetters >= 10 || otherLetters * 10 >= totalLetters ||
                      (cjk >= 1 && totalLetters <= 20);
        }
        else
        {
            iso = string.Empty;
            confidence = 0;
            return false;
        }

        return ScoreByTable(text, table, isMixed, ownLanguages, out iso, out confidence);
    }

    static bool ContainsNonIgnoredAny(ReadOnlySpan<char> text, SearchValues<char> chars)
    {
        if (!text.ContainsAny(chars))
            return false;

        var pos = 0;
        while (TryNextToken(text, ref pos, out var token, out _))
        {
            if (!IsIgnoredToken(token) && token.ContainsAny(chars))
                return true;
        }
        return false;
    }

    static bool IsMixedWithOtherScripts(int primaryLetters, int latinLetters, ScriptScanMetrics metrics)
    {
        var totalLetters = metrics.TotalLetters;
        var otherNonLatin = totalLetters - primaryLetters - latinLetters;
        if ((otherNonLatin >= 1 && otherNonLatin * 4 >= totalLetters) ||
            (otherNonLatin >= 4 && otherNonLatin * 5 >= totalLetters) ||
            (otherNonLatin >= 6 && otherNonLatin * 10 >= totalLetters))
            return true;

        var plainLatinInRuns = metrics.PlainLatinInRuns;
        return (plainLatinInRuns >= 10 && plainLatinInRuns * 10 >= totalLetters * 2) ||
               plainLatinInRuns >= 25 ||
               (plainLatinInRuns >= 4 && latinLetters >= primaryLetters) ||
               (metrics.NonIdentLatinWords >= 2 && metrics.NonIdentLatin >= 6 && metrics.NonIdentLatin >= primaryLetters);
    }

    /// <summary>
    /// True when <paramref name="text"/> is predominantly written in a Unicode script that cannot
    /// represent <paramref name="sourceIso"/> (e.g. Russian Cyrillic text when Japanese or English is selected).
    /// </summary>
    public static bool IsScriptIncompatible(string? text, string? sourceIso)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sourceIso) ||
            string.Equals(sourceIso, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = ExpectedScriptFor(sourceIso.AsSpan());
        if (expected is null) return false;

        Span<int> scriptCounts = stackalloc int[ScriptCount];
        var metrics = ScanScripts(text.AsSpan(), scriptCounts);
        if (metrics.TotalLetters == 0) return false;

        return IsExpectedScriptMismatch(scriptCounts, metrics.TotalLetters, expected.Value);
    }

    static bool IsExpectedScriptMismatch(ReadOnlySpan<int> scriptCounts, int totalLetters, ExpectedScripts expected)
    {
        if (expected.Primary == ScriptFamily.Han)
        {
            var kana = scriptCounts[(int)ScriptFamily.Kana];
            if (kana >= 2 && kana * 10 >= totalLetters)
                return true;
        }
        var matching = expected.Primary == ScriptFamily.Kana
            ? scriptCounts[(int)ScriptFamily.Kana] + scriptCounts[(int)ScriptFamily.Han]
            : scriptCounts[(int)expected.Primary];
        if (expected.Secondary != ScriptFamily.Other)
            matching += scriptCounts[(int)expected.Secondary];
        return matching * 10 < totalLetters * 2;
    }

    static ExpectedScripts? ExpectedScriptFor(ReadOnlySpan<char> iso)
    {
        iso = iso.Trim();
        if (iso.IsEmpty) return null;

        Span<char> normalizedBuf = stackalloc char[32];
        scoped ReadOnlySpan<char> lookup;
        if (iso.IndexOf('-') >= 0 && iso.Length <= normalizedBuf.Length)
        {
            for (var i = 0; i < iso.Length; i++)
                normalizedBuf[i] = iso[i] == '-' ? '_' : iso[i];
            lookup = normalizedBuf[..iso.Length];
        }
        else
        {
            lookup = iso;
        }

        if (Languages.TryExactCanonicalIso(lookup, out var canonical))
            lookup = canonical.AsSpan();

        var sep = lookup.IndexOf('_');
        if (sep >= 0)
        {
            var suffix = lookup[(sep + 1)..];
            var nextSep = suffix.IndexOf('_');
            var subtag = nextSep >= 0 ? suffix[..nextSep] : suffix;
            if (subtag.Equals("arab", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Arabic);
            if (subtag.Equals("cyrl", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Cyrillic);
            if (subtag.Equals("latn", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Latin);
            lookup = lookup[..sep];
            if (Languages.TryExactCanonicalIso(lookup, out var canonicalBase))
                lookup = canonicalBase.AsSpan();
        }
        return IsoToScriptLookup.TryGetValue(lookup, out var script) ? script : null;
    }

    /// <summary>
    /// Picks a target language when the detected source language matches the current target,
    /// using the opposite language from settings or recent history. Returns null if no alternative
    /// paired language is known and detected is already English.
    /// </summary>
    public static string? ResolveSmartTarget(
        string detectedIso,
        string currentTargetIso,
        AppSettings settings,
        IReadOnlyList<HistoryEntry>? history)
    {
        if (!Languages.SameLanguageFamily(detectedIso, currentTargetIso))
            return currentTargetIso;

        if (Languages.CanonicalIso(settings.SourceLang) is { } srcCanonical &&
            !Languages.SameLanguageFamily(srcCanonical, detectedIso))
            return srcCanonical;

        if (history is not null)
        {
            foreach (var entry in history)
            {
                if (Languages.CanonicalIso(entry.To) is { } toCanonical &&
                    !Languages.SameLanguageFamily(toCanonical, detectedIso))
                    return toCanonical;
                if (Languages.CanonicalIso(entry.From) is { } fromCanonical &&
                    !Languages.SameLanguageFamily(fromCanonical, detectedIso))
                    return fromCanonical;
            }
        }

        if (settings.FavoriteLanguages is { Count: > 0 } favorites)
        {
            foreach (var fav in favorites)
            {
                if (Languages.CanonicalIso(fav) is { } canonical &&
                    !Languages.SameLanguageFamily(canonical, detectedIso))
                    return canonical;
            }
        }

        return Languages.SameLanguageFamily(detectedIso, "en") ? null : "en";
    }

    static bool TryUniqueScript(
        ReadOnlySpan<int> counts, ScriptScanMetrics metrics, out string iso, out double confidence)
    {
        var threshold = metrics.TotalLetters * 0.6;
        var latin = counts[(int)ScriptFamily.Latin];
        for (var i = 0; i < UniqueScriptIsoByFamily.Length; i++)
        {
            if (UniqueScriptIsoByFamily[i] is { } mapping && counts[i] >= threshold)
            {
                iso = mapping.Iso;
                confidence = IsMixedWithOtherScripts(counts[i], latin, metrics)
                    ? Math.Min(mapping.Confidence, UnsureConfidence)
                    : mapping.Confidence;
                return true;
            }
        }
        iso = string.Empty;
        confidence = 0;
        return false;
    }

    static bool IsInlineHtmlTag(ReadOnlySpan<char> tag)
    {
        if (tag.Length < 3 || tag[0] != '<')
            return false;
        var start = tag[1] == '/' ? 2 : 1;
        if (start >= tag.Length || !char.IsAsciiLetter(tag[start]))
            return false;

        var end = start + 1;
        while (end < tag.Length)
        {
            var c = tag[end];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or ':')
                end++;
            else
                break;
        }

        var name = tag[start..end];
        return name.Length switch
        {
            1 => name[0] is 'a' or 'A' or 'b' or 'B' or 'i' or 'I' or 's' or 'S' or 'u' or 'U',
            2 => name.Equals("em", StringComparison.OrdinalIgnoreCase),
            3 => name.Equals("sub", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("sup", StringComparison.OrdinalIgnoreCase),
            4 => name.Equals("span", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("mark", StringComparison.OrdinalIgnoreCase),
            5 => name.Equals("small", StringComparison.OrdinalIgnoreCase),
            6 => name.Equals("strong", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    static ScriptScanMetrics ScanScripts(ReadOnlySpan<char> text, Span<int> scriptCounts)
    {
        var totalLetters = 0;
        var plainLatinInRuns = 0;
        var nonIdentLatin = 0;
        var nonIdentLatinWords = 0;

        var latinRunTokens = 0;
        var runLowerLatin = 0;
        var runTitleLatin = 0;
        var runHasLower = false;
        var runCapsWords = 0;
        var runCapsLatin = 0;

        void FlushLatinRun()
        {
            if (latinRunTokens >= 2 && runHasLower)
                plainLatinInRuns += runLowerLatin + runTitleLatin;
            if (runCapsWords >= 3 && runCapsLatin >= 16)
                plainLatinInRuns += runCapsLatin;
            latinRunTokens = 0;
            runLowerLatin = 0;
            runTitleLatin = 0;
            runHasLower = false;
            runCapsWords = 0;
            runCapsLatin = 0;
        }

        void CommitLatinSegment(int segLatin, int segUpper, int segLower, bool segFirstUpper, bool segHasDigit)
        {
            latinRunTokens++;
            if (segHasDigit) return;
            if (segUpper == 0)
            {
                runLowerLatin += segLatin;
                runHasLower = true;
                nonIdentLatin += segLatin;
                nonIdentLatinWords++;
            }
            else if (segUpper == 1 && segFirstUpper && segLower >= 1)
            {
                runTitleLatin += segLatin;
                nonIdentLatin += segLatin;
                nonIdentLatinWords++;
            }
            else if (segUpper == segLatin)
            {
                runCapsLatin += segLatin;
                if (segLatin >= 2)
                    runCapsWords++;
            }
        }

        var pos = 0;
        while (TryNextToken(text, ref pos, out var token, out _, out var hadRunBreak))
        {
            if (hadRunBreak && latinRunTokens > 0)
                FlushLatinRun();

            if (IsIgnoredToken(token))
            {
                FlushLatinRun();
                continue;
            }

            var segLatin = 0;
            var segUpper = 0;
            var segLower = 0;
            var segFirstUpper = false;
            var segHasDigit = false;

            for (var i = 0; i < token.Length;)
            {
                var c = token[i];
                if (c <= 127)
                {
                    i++;
                    if ((uint)(c - 'a') <= ('z' - 'a'))
                    {
                        scriptCounts[(int)ScriptFamily.Latin]++;
                        totalLetters++;
                        segLatin++;
                        segLower++;
                    }
                    else if ((uint)(c - 'A') <= ('Z' - 'A'))
                    {
                        scriptCounts[(int)ScriptFamily.Latin]++;
                        totalLetters++;
                        if (segLatin == 0) segFirstUpper = true;
                        segLatin++;
                        segUpper++;
                    }
                    else if ((uint)(c - '0') <= ('9' - '0'))
                    {
                        segHasDigit = true;
                    }
                    continue;
                }

                Rune.DecodeFromUtf16(token[i..], out var rune, out var consumed);
                i += consumed;
                if (!Rune.IsLetter(rune)) continue;
                // Do not count Hangul medial/trailing Jamo (U+1160..U+11FF) as separate letters so NFD matches NFC.
                if (rune.Value is >= 0x1160 and <= 0x11FF) continue;

                var script = Classify(rune);
                scriptCounts[(int)script]++;
                totalLetters++;
                if (script == ScriptFamily.Latin)
                {
                    if (segLatin == 0) segFirstUpper = Rune.IsUpper(rune);
                    segLatin++;
                    if (Rune.IsUpper(rune))
                        segUpper++;
                    else
                        segLower++;
                }
                else
                {
                    if (segLatin > 0)
                    {
                        CommitLatinSegment(segLatin, segUpper, segLower, segFirstUpper, segHasDigit);
                        segLatin = 0;
                        segUpper = 0;
                        segLower = 0;
                        segFirstUpper = false;
                    }
                    segHasDigit = false;
                    FlushLatinRun();
                }
            }

            if (segLatin > 0)
                CommitLatinSegment(segLatin, segUpper, segLower, segFirstUpper, segHasDigit);
        }

        FlushLatinRun();
        return new ScriptScanMetrics(totalLetters, plainLatinInRuns, nonIdentLatin, nonIdentLatinWords);
    }

    static bool TryNextToken(ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> token, out int start) =>
        TryNextToken(text, ref pos, out token, out start, out _);

    static bool TryNextToken(
        ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> token, out int start, out bool hadRunBreak)
    {
        hadRunBreak = false;
        while (pos < text.Length)
        {
            var c = text[pos];
            if (char.IsWhiteSpace(c))
            {
                if (c is '\n' or '\r')
                    hadRunBreak = true;
                pos++;
                continue;
            }
            if (c == '<' && TrySkipHtmlTag(text, pos, out var afterTag))
            {
                if (!hadRunBreak && !IsInlineHtmlTag(text[pos..afterTag]))
                    hadRunBreak = true;
                pos = afterTag;
                continue;
            }
            if (c == '(' && pos > 0 && text[pos - 1] == ']' && TrySkipMarkdownUrl(text, pos, out var afterUrl))
            {
                pos = afterUrl;
                continue;
            }
            break;
        }

        if (pos >= text.Length)
        {
            token = default;
            start = pos;
            return false;
        }

        start = pos;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
        {
            if (pos > start)
            {
                var c = text[pos];
                if (c == '<' && TrySkipHtmlTag(text, pos, out _))
                    break;
                if (c == '(' && text[pos - 1] == ']' && TrySkipMarkdownUrl(text, pos, out _))
                    break;
            }
            pos++;
        }
        token = text[start..pos];
        return true;
    }

    static bool TrySkipHtmlTag(ReadOnlySpan<char> text, int pos, out int nextPos)
    {
        nextPos = pos;
        if (pos + 2 >= text.Length || text[pos] != '<')
            return false;

        if (text[pos..].StartsWith("<!--", StringComparison.Ordinal))
        {
            var searchLen = Math.Min(text.Length - (pos + 4), MaxMarkupScan);
            var closeIdx = text.Slice(pos + 4, searchLen).IndexOf("-->", StringComparison.Ordinal);
            if (closeIdx >= 0)
            {
                nextPos = pos + 4 + closeIdx + 3;
                return true;
            }
            return false;
        }

        var isClosing = text[pos + 1] == '/';
        var i = pos + (isClosing ? 2 : 1);
        if (i >= text.Length || !char.IsAsciiLetter(text[i]))
            return false;

        var nameStart = i;
        var nameHasUpper = false;
        while (i < text.Length && i - nameStart < 64)
        {
            var c = text[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or ':')
            {
                if (char.IsAsciiLetterUpper(c))
                    nameHasUpper = true;
                i++;
            }
            else
                break;
        }
        if (i >= text.Length)
            return false;

        if (isClosing)
        {
            while (i < text.Length && text[i] is ' ' or '\t')
                i++;
            if (i < text.Length && text[i] == '>')
            {
                nextPos = i + 1;
                return true;
            }
            return false;
        }

        var afterName = text[i];
        if (afterName == '>')
        {
            nextPos = i + 1;
            return true;
        }
        if (afterName == '/')
        {
            if (i + 1 < text.Length && text[i + 1] == '>')
            {
                nextPos = i + 2;
                return true;
            }
            return false;
        }
        if (!char.IsWhiteSpace(afterName))
            return false;

        var limit = Math.Min(text.Length, pos + MaxMarkupScan);
        var hasEquals = false;
        var hasQuotedAttr = false;
        var hasNewline = false;
        var boolAttrs = 0;
        var boolAttrHasNonLower = false;
        var precededByAsciiWordChar = pos > 0 && char.IsAsciiLetterOrDigit(text[pos - 1]);

        while (i < limit)
        {
            while (i < limit && char.IsWhiteSpace(text[i]))
            {
                if (text[i] is '\n' or '\r')
                    hasNewline = true;
                i++;
            }
            if (i >= limit)
                return false;

            if (text[i] == '/')
            {
                if (i + 1 >= limit || text[i + 1] != '>')
                    return false;
                i++;
            }
            if (text[i] == '>')
            {
                if (!hasEquals && boolAttrs > 0 &&
                    (hasNewline || precededByAsciiWordChar || nameHasUpper || boolAttrs > 1 || boolAttrHasNonLower))
                    return false;
                if (hasEquals && !hasQuotedAttr && boolAttrs > 0 &&
                    (precededByAsciiWordChar || boolAttrs > 2 || boolAttrHasNonLower))
                    return false;
                if (hasQuotedAttr && precededByAsciiWordChar && boolAttrs > 2)
                    return false;
                nextPos = i + 1;
                return true;
            }

            // Parse HTML attribute: attrName (WS? '=' WS? (quoted | unquoted))?
            if (!char.IsAsciiLetter(text[i]) && text[i] is not ('_' or ':' or '@'))
                return false;
            var attrAllLower = true;
            while (i < limit)
            {
                var c = text[i];
                if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.' or '@')
                {
                    if (!(char.IsAsciiLetterLower(c) || c == '-'))
                        attrAllLower = false;
                    i++;
                }
                else
                    break;
            }
            if (i >= limit)
                return false;

            var afterAttr = i;
            while (i < limit && text[i] is ' ' or '\t')
                i++;

            if (i < limit && text[i] == '=')
            {
                hasEquals = true;
                i++;
                while (i < limit && text[i] is ' ' or '\t')
                    i++;
                if (i >= limit)
                    return false;

                if (text[i] is '"' or '\'')
                {
                    var quote = text[i++];
                    while (i < limit && text[i] != quote)
                        i++;
                    if (i >= limit)
                        return false;
                    hasQuotedAttr = true;
                    i++;
                }
                else
                {
                    var valStart = i;
                    while (i < limit && !char.IsWhiteSpace(text[i]) && text[i] != '>')
                    {
                        var vc = text[i];
                        if (vc is '<' or '"' or '\'' or '`')
                            return false;
                        if (vc == '/' && i + 1 < limit && text[i + 1] == '>')
                            break;
                        i++;
                    }
                    if (i == valStart)
                        return false;
                }
            }
            else
            {
                if (afterAttr < limit && !char.IsWhiteSpace(text[afterAttr]) && text[afterAttr] is not ('>' or '/'))
                    return false;
                boolAttrs++;
                if (!attrAllLower)
                    boolAttrHasNonLower = true;
            }
        }
        return false;
    }

    static bool TrySkipMarkdownUrl(ReadOnlySpan<char> text, int pos, out int nextPos)
    {
        nextPos = pos;
        if (pos + 2 >= text.Length || text[pos] != '(')
            return false;

        var limit = Math.Min(text.Length, pos + MaxMarkupScan);
        var destStart = pos + 1;
        while (destStart < limit && text[destStart] is ' ' or '\t')
            destStart++;
        if (destStart >= limit)
            return false;
        var angleBracketed = text[destStart] == '<';
        int destEnd;
        int afterDest;
        var depth = 1;

        if (angleBracketed)
        {
            destStart++;
            var closeAngle = -1;
            for (var i = destStart; i < limit; i++)
            {
                var c = text[i];
                if (c is '\n' or '\r' or '<')
                    return false;
                if (c == '>')
                {
                    closeAngle = i;
                    break;
                }
            }
            if (closeAngle < 0)
                return false;
            destEnd = closeAngle;
            afterDest = closeAngle + 1;
        }
        else
        {
            var i = destStart;
            for (; i < limit; i++)
            {
                var c = text[i];
                if (c is '\n' or '\r')
                    return false;
                if (char.IsWhiteSpace(c))
                    break;
                if (c == '(')
                    depth++;
                else if (c == ')')
                {
                    if (--depth == 0)
                        break;
                }
            }
            if (i >= limit)
                return false;
            destEnd = i;
            afterDest = i;
        }

        var dest = text[destStart..destEnd];
        if (dest.IsEmpty)
            return false;

        var isExplicitScheme =
            dest.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            dest.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            dest.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            dest.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

        if (!isExplicitScheme && !IsMarkdownLinkTarget(dest))
            return false;

        if (afterDest < limit && text[afterDest] == ')')
        {
            nextPos = afterDest + 1;
            return true;
        }

        if (afterDest >= limit || !char.IsWhiteSpace(text[afterDest]))
            return false;

        if (!angleBracketed && depth > 1)
            return false;

        var j = afterDest;
        while (j < limit && text[j] is ' ' or '\t')
            j++;
        if (j < limit && text[j] == ')')
        {
            nextPos = j + 1;
            return true;
        }
        if (j < limit && text[j] is '"' or '\'' or '(')
        {
            var closeQuote = text[j] == '(' ? ')' : text[j];
            j++;
            while (j < limit)
            {
                var c = text[j];
                if (c is '\n' or '\r')
                    return false;
                if (c == '\\' && j + 1 < limit)
                {
                    j += 2;
                    continue;
                }
                if (c == closeQuote)
                {
                    j++;
                    while (j < limit && text[j] is ' ' or '\t')
                        j++;
                    if (j < limit && text[j] == ')')
                    {
                        nextPos = j + 1;
                        return true;
                    }
                    return false;
                }
                j++;
            }
            return false;
        }

        if (isExplicitScheme)
        {
            nextPos = afterDest;
            return true;
        }
        return false;
    }

    static bool IsMarkdownLinkTarget(ReadOnlySpan<char> dest)
    {
        if (dest[0] is '/' or '#' || dest.StartsWith("./") || dest.StartsWith("../"))
            return true;
        if (dest.Contains('/'))
            return true;

        var pathEnd = dest.IndexOfAny('?', '#');
        var path = pathEnd >= 0 ? dest[..pathEnd] : dest;
        return path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".php", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsIgnoredToken(ReadOnlySpan<char> token)
    {
        if (token.IndexOf("://") >= 0)
            return true;

        var trimmed = token.Trim("(<[\"'`");
        if (trimmed.Length >= 4 && trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (trimmed.Contains('@') && trimmed.Contains('.'))
            return true;

        return IsFilePath(trimmed);
    }

    static bool IsFilePath(ReadOnlySpan<char> token)
    {
        if (token.Length >= 3 &&
            char.IsAsciiLetter(token[0]) &&
            token[1] == ':' &&
            (token[2] == '\\' || token[2] == '/'))
            return true;

        var slashes = 0;
        var backslashes = 0;
        foreach (var c in token)
        {
            if (c == '/') slashes++;
            else if (c == '\\') backslashes++;
        }

        if (slashes >= 3 || backslashes >= 2)
            return true;

        if (slashes >= 2 &&
            ((token.Length > 0 && token[0] == '/') ||
             token.StartsWith("~/") ||
             token.StartsWith("./") ||
             token.StartsWith("../")))
            return true;

        return false;
    }

    static ScriptFamily Classify(Rune rune)
    {
        var cp = rune.Value;
        if (cp < 0x0700)
        {
            if (cp is (>= 0x0041 and <= 0x007A) or (>= 0x00C0 and <= 0x02AF)) return ScriptFamily.Latin;
            if (cp is >= 0x0400 and <= 0x052F) return ScriptFamily.Cyrillic;
            if (cp is >= 0x0600 and <= 0x06FF) return ScriptFamily.Arabic;
            if (cp is >= 0x0370 and <= 0x03FF) return ScriptFamily.Greek;
            if (cp is >= 0x0590 and <= 0x05FF) return ScriptFamily.Hebrew;
            if (cp is >= 0x0530 and <= 0x058F) return ScriptFamily.Armenian;
            return ScriptFamily.Other;
        }

        if (cp is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF)) return ScriptFamily.Han;
        if (cp is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF)) return ScriptFamily.Kana;
        if (cp is (>= 0xAC00 and <= 0xD7AF) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F)) return ScriptFamily.Hangul;
        if (cp is >= 0x1E00 and <= 0x1EFF) return ScriptFamily.Latin;
        if (cp is >= 0x1F00 and <= 0x1FFF) return ScriptFamily.Greek;
        if (cp is (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)) return ScriptFamily.Arabic;
        if (cp is >= 0x0780 and <= 0x07BF) return ScriptFamily.Thaana;
        if (cp is >= 0x0E00 and <= 0x0E7F) return ScriptFamily.Thai;
        if (cp is >= 0x0E80 and <= 0x0EFF) return ScriptFamily.Lao;
        if (cp is >= 0x0900 and <= 0x097F) return ScriptFamily.Devanagari;
        if (cp is >= 0x0980 and <= 0x09FF) return ScriptFamily.Bengali;
        if (cp is >= 0x0A00 and <= 0x0A7F) return ScriptFamily.Gurmukhi;
        if (cp is >= 0x0A80 and <= 0x0AFF) return ScriptFamily.Gujarati;
        if (cp is >= 0x0B00 and <= 0x0B7F) return ScriptFamily.Oriya;
        if (cp is >= 0x0B80 and <= 0x0BFF) return ScriptFamily.Tamil;
        if (cp is >= 0x0C00 and <= 0x0C7F) return ScriptFamily.Telugu;
        if (cp is >= 0x0C80 and <= 0x0CFF) return ScriptFamily.Kannada;
        if (cp is >= 0x0D00 and <= 0x0D7F) return ScriptFamily.Malayalam;
        if (cp is >= 0x0D80 and <= 0x0DFF) return ScriptFamily.Sinhala;
        if (cp is >= 0x1000 and <= 0x109F) return ScriptFamily.Burmese;
        if (cp is >= 0x1780 and <= 0x17FF) return ScriptFamily.Khmer;
        if (cp is >= 0x1200 and <= 0x137F) return ScriptFamily.Ethiopic;
        if (cp is (>= 0x10A0 and <= 0x10FF) or (>= 0x1C90 and <= 0x1CBF)) return ScriptFamily.Georgian;
        return ScriptFamily.Other;
    }
}
