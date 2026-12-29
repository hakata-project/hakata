using System;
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
    /// <summary>For a text that the detector can name but the model should check: below every threshold of the callers.</summary>
    const double UnsureConfidence = 0.65;

    readonly record struct ScriptMapping(string Iso, double Confidence);
    readonly record struct ExpectedScripts(ScriptFamily Primary, ScriptFamily Secondary = ScriptFamily.Other);

    static readonly ScriptMapping?[] UniqueScriptIsoByFamily = CreateUniqueScriptIsos();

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
        ScanScripts(span, scriptCounts, out var totalLetters);
        if (totalLetters == 0) return false;

        if (!IsExpectedScriptMismatch(scriptCounts, totalLetters, expected.Value))
            return false;

        if (TryDetectFromScanned(span, scriptCounts, totalLetters, ownLanguages, out var iso, out var confidence))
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
        ScanScripts(text, scriptCounts, out var totalLetters);
        if (totalLetters == 0) return false;

        return TryDetectFromScanned(text, scriptCounts, totalLetters, ownLanguages, out iso, out confidence);
    }

    static bool TryDetectFromScanned(
        ReadOnlySpan<char> text,
        ReadOnlySpan<int> scriptCounts,
        int totalLetters,
        IReadOnlySet<string>? ownLanguages,
        out string iso,
        out double confidence)
    {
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
            (jaCount * 10 >= totalLetters * 3 || (totalLetters <= 16 && cyrillic == 0 && arabic == 0 && hangul == 0)))
        {
            iso = "ja";
            confidence = 1.0;
            return true;
        }

        if (hangul >= 2 &&
            cyrillic * 2 <= hangul &&
            arabic * 2 <= hangul &&
            jaCount * 2 <= hangul &&
            hangul * 10 >= totalLetters * 2)
        {
            iso = "ko";
            confidence = 1.0;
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
            // Short pure-Han compounds (e.g. 設定画面, 日本語, 東京駅) are frequently Japanese kanji;
            // keep their confidence below the auto-route threshold so LLM detection disambiguates ja vs zh.
            confidence = han <= 12 ? UnsureConfidence : 0.95;
            return true;
        }

        // A unique script can only reach >= 60% if none of the shared scripts exceed 40%.
        if (latin * 10 <= totalLetters * 4 &&
            cyrillic * 10 <= totalLetters * 4 &&
            arabic * 10 <= totalLetters * 4 &&
            TryUniqueScript(scriptCounts, totalLetters, out iso, out confidence))
        {
            return true;
        }

        // 2. Scripts of several languages.
        // Prefer Cyrillic / Arabic over Latin when Latin is likely embedded tech terms/names (>=25% non-Latin).
        var cjk = jaCount + hangul;
        LanguageTable table;
        // some letters of another script in a Latin text can be the message, and the rest just code or a log around it
        var isMixed = false;
        if (cyrillic >= 3 && cyrillic * 10 >= totalLetters * 2.5 && cyrillic >= arabic && cyrillic > cjk)
            table = LanguageTable.Cyrillic;
        else if (arabic >= 3 && arabic * 10 >= totalLetters * 2.5 && arabic > cjk)
            table = LanguageTable.Arabic;
        else if (latin * 10 >= totalLetters * 5 && latin > cjk * 2)
        {
            table = LanguageTable.Latin;
            var otherLetters = totalLetters - latin;
            isMixed = otherLetters >= 10 || otherLetters * 10 >= totalLetters;
        }
        else
        {
            iso = string.Empty;
            confidence = 0;
            return false;
        }

        return ScoreByTable(text, table, isMixed, ownLanguages, out iso, out confidence);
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
        ScanScripts(text.AsSpan(), scriptCounts, out var totalLetters);
        if (totalLetters == 0) return false;

        return IsExpectedScriptMismatch(scriptCounts, totalLetters, expected.Value);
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
        var sep = iso.IndexOf('_');
        if (sep >= 0)
        {
            var suffix = iso[(sep + 1)..];
            if (suffix.Equals("arab", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Arabic);
            if (suffix.Equals("cyrl", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Cyrillic);
            if (suffix.Equals("latn", StringComparison.OrdinalIgnoreCase))
                return new ExpectedScripts(ScriptFamily.Latin);
            iso = iso[..sep];
        }
        return IsoToScriptLookup.TryGetValue(iso, out var script) ? script : null;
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
                // an unlisted source is most often a wrong guess of an earlier version about a short text
                if (Languages.CanonicalIso(entry.From) is { } fromCanonical && !Languages.IsUnlisted(fromCanonical) &&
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

    static bool TryUniqueScript(ReadOnlySpan<int> counts, int total, out string iso, out double confidence)
    {
        var threshold = total * 0.6;
        for (var i = 0; i < UniqueScriptIsoByFamily.Length; i++)
        {
            if (UniqueScriptIsoByFamily[i] is { } mapping && counts[i] >= threshold)
            {
                iso = mapping.Iso;
                confidence = mapping.Confidence;
                return true;
            }
        }
        iso = string.Empty;
        confidence = 0;
        return false;
    }

    static void ScanScripts(
        ReadOnlySpan<char> text,
        Span<int> scriptCounts,
        out int totalLetters)
    {
        totalLetters = 0;
        var pos = 0;
        while (TryNextToken(text, ref pos, out var token))
        {
            if (IsUrlOrEmail(token)) continue;

            for (var i = 0; i < token.Length;)
            {
                var c = token[i];
                if (c <= 127)
                {
                    i++;
                    if ((uint)((c | 0x20) - 'a') <= ('z' - 'a'))
                    {
                        scriptCounts[(int)ScriptFamily.Latin]++;
                        totalLetters++;
                    }
                    continue;
                }

                Rune.DecodeFromUtf16(token[i..], out var rune, out var consumed);
                i += consumed;
                if (!Rune.IsLetter(rune)) continue;

                scriptCounts[(int)Classify(rune)]++;
                totalLetters++;
            }
        }
    }

    static bool TryNextToken(ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> token)
    {
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;
        if (pos >= text.Length)
        {
            token = default;
            return false;
        }

        var start = pos;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
            pos++;
        token = text[start..pos];
        return true;
    }

    static bool IsUrlOrEmail(ReadOnlySpan<char> token)
    {
        token = token.Trim("(<[\"'");
        if (token.Length >= 4)
        {
            var c0 = (char)(token[0] | 0x20);
            if (c0 == 'h')
            {
                if (token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    token.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (c0 == 'w' && token.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return token.Contains('@') && token.Contains('.');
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
