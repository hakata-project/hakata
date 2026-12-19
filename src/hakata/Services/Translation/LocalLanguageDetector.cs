using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Hakata.Models;

namespace Hakata.Infrastructure;

public sealed record LanguageDetectionResult(string Iso, double Confidence);

/// <summary>
/// Zero-token statistical + Unicode-script language detector.
/// Combines Unicode script routing, language-exclusive character/diacritic signals,
/// IDF-weighted stopword matching, and IDF-weighted padded character n-gram profiles.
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
    const int MaxScanLetters = 8192;
    const int MaxScoreLetters = 4096;
    const int StackWordBufLen = 128;
    const int CharFastTableSize = 0x0700;

    readonly record struct ScriptMapping(string Iso, double Confidence);
    readonly record struct ExpectedScripts(ScriptFamily Primary, ScriptFamily Secondary = ScriptFamily.Other);

    static readonly ScriptMapping?[] UniqueScriptIsoByFamily = CreateUniqueScriptIsos();

    static readonly FrozenDictionary<string, ExpectedScripts> IsoToScript = BuildIsoToScript();
    static readonly FrozenDictionary<string, ExpectedScripts>.AlternateLookup<ReadOnlySpan<char>> IsoToScriptLookup =
        IsoToScript.GetAlternateLookup<ReadOnlySpan<char>>();

    sealed record LanguageProfile(
        string Iso,
        ScriptFamily Script,
        string[] Stopwords,
        string[] Ngrams,
        string UniqueChars = "",
        string PreferredChars = "",
        bool UsesDiacritics = true);

    readonly record struct WeightedHit(uint LangMask, double Weight);
    readonly record struct CharSignalMask(uint UniqueMask, uint PreferredMask);

    /// <summary>
    /// Deferred scoring tables: only initialized when statistical scoring is needed
    /// (auto-detection or script-mismatch fallback), avoiding static heap retention on
    /// startup or when explicit source languages match their expected script.
    /// </summary>
    static partial class Tables
    {
        public static readonly uint[] ScriptCandidateMasks = new uint[ScriptCount];
        public static readonly uint DiacriticFreeLatinMask;
        public static readonly string[] ProfileIsos;
        public static readonly FrozenDictionary<string, WeightedHit> StopwordIndex;
        public static readonly FrozenDictionary<string, WeightedHit>.AlternateLookup<ReadOnlySpan<char>> StopwordLookup;
        public static readonly FrozenDictionary<string, WeightedHit> NgramIndex;
        public static readonly FrozenDictionary<string, WeightedHit>.AlternateLookup<ReadOnlySpan<char>> NgramLookup;
        public static readonly CharSignalMask[] CharFastTable = new CharSignalMask[CharFastTableSize];
        public static readonly FrozenDictionary<char, CharSignalMask> CharFallbackIndex;

        static Tables()
        {
            if (Profiles.Length > 32)
                throw new InvalidOperationException("Profiles count exceeds 32-bit candidate mask capacity.");

            ProfileIsos = new string[Profiles.Length];

        var tempStopwords = new Dictionary<string, uint>(StringComparer.Ordinal);
        var tempNgrams = new Dictionary<string, uint>(StringComparer.Ordinal);
        var tempUniqueChars = new Dictionary<char, uint>();
        var tempPreferredChars = new Dictionary<char, uint>();
        uint diacriticFreeLatin = 0;

        for (var i = 0; i < Profiles.Length; i++)
        {
            var p = Profiles[i];
            var bit = 1u << i;
            ProfileIsos[i] = p.Iso;
            ScriptCandidateMasks[(int)p.Script] |= bit;
            if (p.Script == ScriptFamily.Latin && !p.UsesDiacritics)
                diacriticFreeLatin |= bit;

            foreach (var ch in p.UniqueChars)
                tempUniqueChars[ch] = tempUniqueChars.GetValueOrDefault(ch) | bit;

            foreach (var ch in p.PreferredChars)
                tempPreferredChars[ch] = tempPreferredChars.GetValueOrDefault(ch) | bit;

            foreach (var sw in p.Stopwords)
                tempStopwords[sw] = tempStopwords.GetValueOrDefault(sw) | bit;

            foreach (var ng in p.Ngrams)
                tempNgrams[ng] = tempNgrams.GetValueOrDefault(ng) | bit;
        }

        DiacriticFreeLatinMask = diacriticFreeLatin;

        var swDict = new Dictionary<string, WeightedHit>(tempStopwords.Count, StringComparer.Ordinal);
        foreach (var (word, mask) in tempStopwords)
            swDict[word] = new WeightedHit(mask, 6.0 / BitOperations.PopCount(mask));
        StopwordIndex = swDict.ToFrozenDictionary(StringComparer.Ordinal);
        StopwordLookup = StopwordIndex.GetAlternateLookup<ReadOnlySpan<char>>();

        var ngDict = new Dictionary<string, WeightedHit>(tempNgrams.Count, StringComparer.Ordinal);
        foreach (var (ng, mask) in tempNgrams)
        {
            var baseWeight = ng.Length switch { 2 => 1.2, 3 => 2.2, _ => 2.8 };
            ngDict[ng] = new WeightedHit(mask, baseWeight / BitOperations.PopCount(mask));
        }
        NgramIndex = ngDict.ToFrozenDictionary(StringComparer.Ordinal);
        NgramLookup = NgramIndex.GetAlternateLookup<ReadOnlySpan<char>>();

        var fallbackChars = new Dictionary<char, CharSignalMask>();
        var allChars = new HashSet<char>(tempUniqueChars.Keys);
        allChars.UnionWith(tempPreferredChars.Keys);
        foreach (var ch in allChars)
        {
            var signal = new CharSignalMask(
                tempUniqueChars.GetValueOrDefault(ch),
                tempPreferredChars.GetValueOrDefault(ch));
            if (ch < CharFastTableSize)
                CharFastTable[ch] = signal;
            else
                fallbackChars[ch] = signal;
        }
        CharFallbackIndex = fallbackChars.ToFrozenDictionary();
        }
    }

    /// <summary>
    /// Detects the language ISO-639-1 code locally with zero API tokens.
    /// Returns null when the input is too ambiguous (e.g. a single shared word or unsupported script).
    /// </summary>
    public static string? DetectUnambiguous(string? text) =>
        TryDetectCore(text.AsSpan(), out var iso, out _) ? iso : null;

    /// <summary>
    /// Detects the language and returns a confidence score in [0, 1], or null when ambiguous.
    /// </summary>
    public static LanguageDetectionResult? Detect(string? text) =>
        TryDetectCore(text.AsSpan(), out var iso, out var confidence)
            ? new LanguageDetectionResult(iso, confidence)
            : null;

    /// <summary>
    /// Checks script compatibility with <paramref name="sourceIso"/> and, when incompatible,
    /// performs local language detection in the same pass without rescanning <paramref name="text"/>.
    /// </summary>
    public static bool CheckScriptAndDetect(string? text, string? sourceIso, out LanguageDetectionResult? detected)
    {
        detected = null;
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sourceIso) ||
            string.Equals(sourceIso, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = ExpectedScriptFor(sourceIso.AsSpan());
        if (expected is null) return false;

        var span = text.AsSpan();
        Span<int> scriptCounts = stackalloc int[ScriptCount];
        ScanScripts(span, scriptCounts, out var totalLetters, out var hasVietnameseChar, out var hasUrlOrEmail);
        if (totalLetters == 0) return false;

        if (!IsExpectedScriptMismatch(scriptCounts, totalLetters, expected.Value))
            return false;

        if (TryDetectFromScanned(span, scriptCounts, totalLetters, hasVietnameseChar, hasUrlOrEmail, out var iso, out var confidence))
            detected = new LanguageDetectionResult(iso, confidence);
        return true;
    }

    static bool TryDetectCore(ReadOnlySpan<char> text, out string iso, out double confidence)
    {
        iso = string.Empty;
        confidence = 0;
        if (text.IsWhiteSpace()) return false;

        Span<int> scriptCounts = stackalloc int[ScriptCount];
        ScanScripts(text, scriptCounts, out var totalLetters, out var hasVietnameseChar, out var hasUrlOrEmail);
        if (totalLetters == 0) return false;

        return TryDetectFromScanned(text, scriptCounts, totalLetters, hasVietnameseChar, hasUrlOrEmail, out iso, out confidence);
    }

    static bool TryDetectFromScanned(
        ReadOnlySpan<char> text,
        ReadOnlySpan<int> scriptCounts,
        int totalLetters,
        bool hasVietnameseChar,
        bool hasUrlOrEmail,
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
            confidence = han <= 12 ? 0.65 : 0.95;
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

        // 2. Shared-script statistical + diacritic classification.
        // Prefer Cyrillic / Arabic over Latin when Latin is likely embedded tech terms/names (>=25% non-Latin).
        var cjk = jaCount + hangul;
        ScriptFamily dominantScript;
        if (cyrillic >= 3 && cyrillic * 10 >= totalLetters * 2.5 && cyrillic >= arabic && cyrillic > cjk)
            dominantScript = ScriptFamily.Cyrillic;
        else if (arabic >= 3 && arabic * 10 >= totalLetters * 2.5 && arabic > cjk)
            dominantScript = ScriptFamily.Arabic;
        else if (latin * 10 >= totalLetters * 5 && latin > cjk * 2)
            dominantScript = ScriptFamily.Latin;
        else
        {
            iso = string.Empty;
            confidence = 0;
            return false;
        }

        // Vietnamese tone-marked Latin letters are practically 100% unique.
        if (dominantScript == ScriptFamily.Latin && hasVietnameseChar)
        {
            iso = "vi";
            confidence = 0.99;
            return true;
        }

        return ScoreSharedScript(text, dominantScript, totalLetters, hasUrlOrEmail, out iso, out confidence);
    }

    static bool ScoreSharedScript(
        ReadOnlySpan<char> text,
        ScriptFamily script,
        int totalLetters,
        bool hasUrlOrEmail,
        out string iso,
        out double confidence)
    {
        iso = string.Empty;
        confidence = 0;

        var candidateMask = Tables.ScriptCandidateMasks[(int)script];
        if (candidateMask == 0) return false;

        Span<double> scores = stackalloc double[Tables.Profiles.Length];
        Span<int> hits = stackalloc int[Tables.Profiles.Length];
        Span<int> strongHits = stackalloc int[Tables.Profiles.Length];
        Span<int> uniqueCharHits = stackalloc int[Tables.Profiles.Length];

        var hasLatinDiacritics = false;
        var scoredLetters = 0;

        if (!hasUrlOrEmail)
        {
            ScoreSegment(text, candidateMask, scores, hits, strongHits, uniqueCharHits, ref hasLatinDiacritics, ref scoredLetters);
        }
        else
        {
            var pos = 0;
            while (TryNextToken(text, ref pos, out var token) && scoredLetters < MaxScoreLetters)
            {
                if (IsUrlOrEmail(token)) continue;
                ScoreSegment(token, candidateMask, scores, hits, strongHits, uniqueCharHits, ref hasLatinDiacritics, ref scoredLetters);
            }
        }

        // Mild penalty for diacritic-free languages (e.g. English/Dutch/Indonesian) when the text
        // contains Latin diacritics.
        if (script == ScriptFamily.Latin && hasLatinDiacritics)
        {
            var penMask = Tables.DiacriticFreeLatinMask & candidateMask;
            while (penMask != 0)
            {
                var idx = BitOperations.TrailingZeroCount(penMask);
                penMask &= penMask - 1;
                scores[idx] -= 2.2;
            }
        }

        // Find top two candidates.
        var bestIdx = -1;
        var bestScore = double.NegativeInfinity;
        var secondScore = double.NegativeInfinity;
        var cand = candidateMask;
        while (cand != 0)
        {
            var idx = BitOperations.TrailingZeroCount(cand);
            cand &= cand - 1;
            var s = scores[idx];
            if (s > bestScore)
            {
                secondScore = bestScore;
                bestScore = s;
                bestIdx = idx;
            }
            else if (s > secondScore)
            {
                secondScore = s;
            }
        }

        if (bestIdx < 0 || bestScore <= 0) return false;

        // Require clear margin over the runner-up and a minimum evidence threshold.
        var clampedSecond = Math.Max(0.0, secondScore);
        var margin = bestScore - clampedSecond;
        var relativeMargin = margin / Math.Max(bestScore, 1.0);
        var bestHits = hits[bestIdx];

        // Short single words or proper nouns with no stopwords/diacritics and low n-gram evidence stay ambiguous.
        if (bestScore < 3.2 && bestHits < 2)
            return false;

        if (strongHits[bestIdx] == 0 && (bestScore < 8.0 || bestHits < 5))
            return false;

        // If exclusive character(s) match cleanly and no other candidate shares them, accept even short text.
        var hasStrongMargin = margin >= 2.2 || relativeMargin >= 0.22;
        if (!hasStrongMargin)
            return false;

        // Normalize confidence into (0.5, 0.99].
        confidence = Math.Clamp(0.55 + relativeMargin * 0.44, 0.55, 0.99);
        if (totalLetters < 5 && uniqueCharHits[bestIdx] == 0 && bestScore < 6.0)
            return false;

        iso = Tables.ProfileIsos[bestIdx];
        return true;
    }

    static void ScoreSegment(
        ReadOnlySpan<char> segment,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits,
        Span<int> uniqueCharHits,
        ref bool hasLatinDiacritics,
        ref int scoredLetters)
    {
        Span<char> stackBuf = stackalloc char[StackWordBufLen];
        char[]? rentedBuf = null;
        var wordBuf = stackBuf;
        var wordLen = 0;

        try
        {
            for (var i = 0; i < segment.Length && scoredLetters < MaxScoreLetters;)
            {
                var c = segment[i];
                if (c <= 127)
                {
                    if ((uint)(c - 'a') <= ('z' - 'a'))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = c;
                        scoredLetters++;
                        i++;
                        continue;
                    }
                    if ((uint)(c - 'A') <= ('Z' - 'A'))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = (char)(c | 0x20);
                        scoredLetters++;
                        i++;
                        continue;
                    }
                    if (c == '\'' && wordLen > 0 && IsNextRuneLetter(segment[(i + 1)..]))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = '\'';
                        i++;
                        continue;
                    }
                    if (wordLen > 0)
                    {
                        ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
                        wordLen = 0;
                    }
                    i++;
                    continue;
                }

                Rune.DecodeFromUtf16(segment[i..], out var rune, out var consumed);
                i += consumed;

                if (Rune.IsLetter(rune))
                {
                    if (Classify(rune) == ScriptFamily.Latin)
                        hasLatinDiacritics = true;
                    scoredLetters++;
                    var lower = Rune.ToLowerInvariant(rune);

                    if (lower.IsBmp && lower.Value > 127)
                    {
                        if (TryGetCharSignal((char)lower.Value, out var sig))
                            ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: true);
                    }
                    else if (rune.IsBmp && rune.Value > 127 && TryGetCharSignal((char)rune.Value, out var sig))
                    {
                        ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: true);
                    }

                    EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 4);
                    wordLen += lower.EncodeToUtf16(wordBuf[(1 + wordLen)..]);
                }
                else if (rune.Value == '\u2019' && wordLen > 0 && IsNextRuneLetter(segment[i..]))
                {
                    EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                    wordBuf[1 + wordLen++] = '\'';
                }
                else
                {
                    if (wordLen > 0)
                    {
                        ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
                        wordLen = 0;
                    }

                    if (rune.IsBmp)
                    {
                        var ch = (char)rune.Value;
                        if (ch > 127 && TryGetCharSignal(ch, out var sig) && sig.UniqueMask != 0)
                            ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: false);
                    }
                }
            }

            if (wordLen > 0)
                ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
        }
        finally
        {
            if (rentedBuf is not null)
                ArrayPool<char>.Shared.Return(rentedBuf);
        }
    }

    static void EnsureWordCapacity(ref Span<char> wordBuf, ref char[]? rentedBuf, int required)
    {
        if (required <= wordBuf.Length) return;
        var nextSize = Math.Max(required, wordBuf.Length * 2);
        var next = ArrayPool<char>.Shared.Rent(nextSize);
        wordBuf.CopyTo(next);
        if (rentedBuf is not null)
            ArrayPool<char>.Shared.Return(rentedBuf);
        rentedBuf = next;
        wordBuf = next;
    }

    static bool IsNextRuneLetter(ReadOnlySpan<char> rest)
    {
        if (rest.IsEmpty) return false;
        var c = rest[0];
        if (c <= 127)
            return (uint)((c | 0x20) - 'a') <= ('z' - 'a');
        Rune.DecodeFromUtf16(rest, out var nextRune, out _);
        return Rune.IsLetter(nextRune);
    }

    static bool TryGetCharSignal(char ch, out CharSignalMask signal)
    {
        if (ch < CharFastTableSize)
        {
            signal = Tables.CharFastTable[ch];
            return (signal.UniqueMask | signal.PreferredMask) != 0;
        }
        return Tables.CharFallbackIndex.TryGetValue(ch, out signal);
    }

    static void ApplyCharSignal(
        CharSignalMask signal,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits,
        Span<int> uniqueCharHits,
        bool includePreferred)
    {
        var uMask = signal.UniqueMask & candidateMask;
        while (uMask != 0)
        {
            var idx = BitOperations.TrailingZeroCount(uMask);
            uMask &= uMask - 1;
            var seen = ++uniqueCharHits[idx];
            // Strong reward for exclusive letters, diminishing after first few to resist loanwords.
            scores[idx] += seen <= 2 ? 7.0 : 2.0;
            hits[idx]++;
            strongHits[idx]++;
        }

        if (!includePreferred) return;

        var pMask = signal.PreferredMask & candidateMask;
        while (pMask != 0)
        {
            var idx = BitOperations.TrailingZeroCount(pMask);
            pMask &= pMask - 1;
            scores[idx] += 2.8;
            hits[idx]++;
            strongHits[idx]++;
        }
    }

    static void ScoreWord(
        Span<char> wordBuf,
        int wordLen,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits)
    {
        wordBuf[0] = '_';
        wordBuf[wordLen + 1] = '_';

        if (Tables.StopwordLookup.TryGetValue(wordBuf.Slice(1, wordLen), out var swHit))
        {
            var mask = swHit.LangMask & candidateMask;
            while (mask != 0)
            {
                var idx = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                scores[idx] += swHit.Weight;
                hits[idx]++;
                strongHits[idx]++;
            }
        }

        var padded = wordBuf.Slice(0, wordLen + 2);
        var paddedLen = padded.Length;
        for (var i = 0; i <= paddedLen - 2; i++)
        {
            for (var n = 2; n <= 4 && i + n <= paddedLen; n++)
            {
                if (!Tables.NgramLookup.TryGetValue(padded.Slice(i, n), out var ngHit)) continue;
                var mask = ngHit.LangMask & candidateMask;
                while (mask != 0)
                {
                    var idx = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    scores[idx] += ngHit.Weight;
                    hits[idx]++;
                }
            }
        }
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
        ScanScripts(text.AsSpan(), scriptCounts, out var totalLetters, out _, out _);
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
        out int totalLetters,
        out bool hasVietnameseChar,
        out bool hasUrlOrEmail)
    {
        totalLetters = 0;
        hasVietnameseChar = false;
        hasUrlOrEmail = false;
        var pos = 0;
        while (TryNextToken(text, ref pos, out var token))
        {
            if (IsUrlOrEmail(token))
            {
                hasUrlOrEmail = true;
                continue;
            }

            for (var i = 0; i < token.Length;)
            {
                var c = token[i];
                if (c <= 127)
                {
                    i++;
                    if ((uint)((c | 0x20) - 'a') <= ('z' - 'a'))
                    {
                        scriptCounts[(int)ScriptFamily.Latin]++;
                        if (++totalLetters >= MaxScanLetters) return;
                    }
                    continue;
                }

                Rune.DecodeFromUtf16(token[i..], out var rune, out var consumed);
                i += consumed;
                if (!Rune.IsLetter(rune)) continue;

                var cp = rune.Value;
                if (cp is 0x01A0 or 0x01A1 or 0x01AF or 0x01B0 or (>= 0x1EA0 and <= 0x1EF9))
                    hasVietnameseChar = true;

                var script = Classify(rune);
                scriptCounts[(int)script]++;
                if (++totalLetters >= MaxScanLetters) return;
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
            if (cp is (>= 0x0041 and <= 0x007A) or (>= 0x00C0 and <= 0x024F)) return ScriptFamily.Latin;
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
