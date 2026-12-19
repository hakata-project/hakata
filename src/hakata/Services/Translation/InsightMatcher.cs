using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Result of applying a word-insight variant locally to the output text.</summary>
internal readonly record struct ReplacementResult(string UpdatedText, int NewCaret, string StatusMessage, string AppliedText);

/// <summary>Pure text-matching and local replacement logic for word-insight variants.</summary>
internal static class InsightMatcher
{
    /// <summary>Replaces either the active selection or the best-matching phrase from
    /// <paramref name="insight"/> in <paramref name="current"/> with <paramref name="text"/>.</summary>
    internal static bool TryApplyVariant(
        string current,
        WordInsight? insight,
        string text,
        int selectionStart,
        int selectionEnd,
        out ReplacementResult result)
    {
        if (string.IsNullOrEmpty(text))
        {
            result = default;
            return false;
        }

        current ??= "";
        var start = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, current.Length);

        if (end > start)
        {
            // Keep outer whitespace and sentence/wrapping punctuation intact when the user selected a word
            // with trailing space, comma, period, or quotes and the replacement itself doesn't carry them.
            var origStart = start;
            var origEnd = end;
            if (!IsTrimPunctuation(text[0]))
                while (start < end && IsTrimPunctuation(current[start])) start++;
            if (!IsTrimPunctuation(text[^1]))
                while (end > start && IsTrimPunctuation(current[end - 1])) end--;
            if (end <= start) { start = origStart; end = origEnd; }

            var adapted = MatchLeadingCapitalization(current.AsSpan(start, end - start), text);
            var updated = string.Concat(current.AsSpan(0, start), adapted, current.AsSpan(end));
            result = new ReplacementResult(updated, start + adapted.Length, Loc.T("Services_Insight_ReplacedSelection"), adapted);
            return true;
        }

        if (insight is not null && TryFindMatch(current, insight, text, out var matchStart, out var matchLength))
        {
            var matchedSpan = current.AsSpan(matchStart, matchLength);
            var adapted = MatchLeadingCapitalization(matchedSpan, text);
            var updated = string.Concat(current.AsSpan(0, matchStart), adapted, current.AsSpan(matchStart + matchLength));
            result = new ReplacementResult(updated, matchStart + adapted.Length, Loc.T("Services_Insight_ReplacedVariant"), adapted);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Locates the span in <paramref name="output"/> corresponding to <paramref name="insight"/>
    /// (preferring <see cref="WordInsight.Current"/>, then <see cref="WordInsight.Original"/> and alternatives)
    /// for highlight-on-click navigation.</summary>
    internal static bool TryFindSpan(string output, WordInsight? insight, out int matchStart, out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        if (string.IsNullOrEmpty(output) || insight is null) return false;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(insight.Current)) candidates.Add(insight.Current.Trim());
        if (!string.IsNullOrWhiteSpace(insight.ActiveVariant)) candidates.Add(insight.ActiveVariant.Trim());
        if (!string.IsNullOrWhiteSpace(insight.Original)) candidates.Add(insight.Original.Trim());
        foreach (var alt in insight.Alternatives)
        {
            if (alt is not null && !string.IsNullOrWhiteSpace(alt.Text))
                candidates.Add(alt.Text.Trim());
        }

        var distinct = candidates.Distinct(StringComparer.Ordinal).ToList();
        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            foreach (var candidate in distinct)
            {
                if (TryFindBounded(output, candidate, comparison, out matchStart))
                {
                    matchLength = candidate.Length;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Locates <see cref="WordInsight.Word"/> inside <paramref name="source"/> for bidirectional highlighting.</summary>
    internal static bool TryFindSourceSpan(string source, WordInsight? insight, out int matchStart, out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        var word = insight?.Word?.Trim() ?? "";
        if (string.IsNullOrEmpty(source) || word.Length == 0) return false;

        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            if (TryFindBounded(source, word, comparison, out matchStart))
            {
                matchLength = word.Length;
                return true;
            }
        }
        return false;
    }

    /// <summary>Preserves sentence-initial capitalization when replacing an uppercase-leading span with a
    /// lowercase-leading variant, without altering acronyms or mixed-case tokens (e.g. "API", "iPhone").</summary>
    static string MatchLeadingCapitalization(ReadOnlySpan<char> matched, string replacement)
    {
        if (matched.Length == 0 || replacement.Length == 0) return replacement;
        if (!char.IsUpper(matched[0]) || !char.IsLower(replacement[0])) return replacement;
        // Skip if replacement already has internal uppercase letters (like "iPhone" or "eBay")
        for (var i = 1; i < replacement.Length; i++)
            if (char.IsUpper(replacement[i])) return replacement;
        return char.ToUpper(replacement[0]) + replacement[1..];
    }

    /// <summary>Finds the best bounded match among the insight's phrases, strictly preferring
    /// <see cref="WordInsight.Current"/> → <see cref="WordInsight.ActiveVariant"/> → <see cref="WordInsight.Original"/>
    /// before falling back to longest-first alternatives (and exact case before case-insensitive within each tier).</summary>
    internal static bool TryFindMatch(
        string output,
        WordInsight insight,
        string replacement,
        out int matchStart,
        out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        if (output.Length == 0) return false;

        var trimmedReplacement = replacement.Trim();
        var primary = new List<string>(3);
        var cur = insight.Current?.Trim() ?? "";
        var active = insight.ActiveVariant?.Trim() ?? "";
        var orig = insight.Original?.Trim() ?? "";
        if (cur.Length > 0 && !string.Equals(cur, trimmedReplacement, StringComparison.Ordinal))
            primary.Add(cur);
        if (active.Length > 0 && !string.Equals(active, trimmedReplacement, StringComparison.Ordinal))
            primary.Add(active);
        if (orig.Length > 0 && !string.Equals(orig, trimmedReplacement, StringComparison.Ordinal))
            primary.Add(orig);

        var primaryDistinct = primary.Distinct(StringComparer.Ordinal).ToList();
        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            foreach (var candidate in primaryDistinct)
            {
                if (TryFindBounded(output, candidate, comparison, out matchStart))
                {
                    matchLength = candidate.Length;
                    return true;
                }
            }
        }

        var altCandidates = new List<string>();
        foreach (var alt in insight.Alternatives)
        {
            if (alt is null) continue;
            var altText = alt.Text?.Trim() ?? "";
            if (altText.Length > 0 && !string.Equals(altText, trimmedReplacement, StringComparison.Ordinal))
                altCandidates.Add(altText);
        }

        var orderedAlts = altCandidates
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(t => t.Length);

        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            foreach (var candidate in orderedAlts)
            {
                if (TryFindBounded(output, candidate, comparison, out matchStart))
                {
                    matchLength = candidate.Length;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Finds the first occurrence of <paramref name="candidate"/> in <paramref name="text"/>
    /// whose alphanumeric/combining edges sit on word boundaries (unspaced scripts such as CJK and Thai do not
    /// require whitespace boundaries).</summary>
    internal static bool TryFindBounded(string text, string candidate, StringComparison comparison, out int index)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(candidate) || candidate.Length > text.Length)
        {
            index = -1;
            return false;
        }
        var pos = 0;
        while (pos <= text.Length - candidate.Length)
        {
            var hit = text.IndexOf(candidate, pos, comparison);
            if (hit < 0) break;
            var leftOk = hit == 0 || !IsWordPartChar(candidate[0]) || IsUnspacedScriptChar(candidate[0])
                || !IsWordPartChar(text[hit - 1]) || IsUnspacedScriptChar(text[hit - 1]);
            var end = hit + candidate.Length;
            var rightOk = end == text.Length || !IsWordPartChar(candidate[^1]) || IsUnspacedScriptChar(candidate[^1])
                || !IsWordPartChar(text[end]) || IsUnspacedScriptChar(text[end]);
            if (leftOk && rightOk)
            {
                index = hit;
                return true;
            }
            pos = hit + 1;
        }
        index = -1;
        return false;
    }

    /// <summary>Strips outer whitespace and sentence/wrapping punctuation so selecting a word with
    /// an adjacent comma, period, or quotes still matches cached insights.</summary>
    internal static string NormalizePhraseEdgePunctuation(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return "";
        var span = phrase.AsSpan().Trim();
        var start = 0;
        var end = span.Length;
        while (start < end && IsTrimPunctuation(span[start])) start++;
        while (end > start && IsTrimPunctuation(span[end - 1])) end--;
        return end > start ? span[start..end].Trim().ToString() : span.ToString();
    }

    internal static bool IsTrimPunctuation(char c) =>
        char.IsWhiteSpace(c) || c is '.' or ',' or ';' or ':' or '!' or '?' or '"' or '\'' or '`'
            or '«' or '»' or '„' or '“' or '”' or '‘' or '’' or '(' or ')' or '[' or ']' or '{' or '}'
            or '—' or '–' or '…' or '。' or '、' or '，' or '！' or '？' or '「' or '」' or '『' or '』';

    /// <summary>Determines the actual rendered phrase written into <paramref name="after"/> by Smart AI
    /// so inline underlines and popover anchoring survive grammatical inflection (e.g. "рекомендация" → "рекомендаций").</summary>
    internal static string ExtractSmartAppliedPhrase(string before, string after, string chosenVariant)
    {
        var trimmedChoice = chosenVariant?.Trim() ?? "";
        if (string.IsNullOrEmpty(after) || trimmedChoice.Length == 0) return trimmedChoice;

        // Fast path: chosen variant appears verbatim (preserving exact casing as written in `after`).
        if (TryFindBounded(after, trimmedChoice, StringComparison.Ordinal, out var exactIdx) ||
            TryFindBounded(after, trimmedChoice, StringComparison.OrdinalIgnoreCase, out exactIdx))
            return after.Substring(exactIdx, trimmedChoice.Length);

        if (string.IsNullOrEmpty(before)) return trimmedChoice;

        // Inflected path: isolate the single changed span between `before` and `after`, snapped to word boundaries.
        var maxPrefix = Math.Min(before.Length, after.Length);
        var prefix = 0;
        while (prefix < maxPrefix && before[prefix] == after[prefix]) prefix++;
        while (prefix > 0 && IsWordChar(after[prefix - 1]) &&
               ((prefix < after.Length && IsWordChar(after[prefix])) || (prefix < before.Length && IsWordChar(before[prefix]))))
            prefix--;

        var suffix = 0;
        var maxSuffix = Math.Min(before.Length - prefix, after.Length - prefix);
        while (suffix < maxSuffix && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix]) suffix++;
        while (suffix > 0 && IsWordChar(after[after.Length - suffix]) &&
               ((after.Length - suffix > prefix && IsWordChar(after[after.Length - suffix - 1])) ||
                (before.Length - suffix > prefix && IsWordChar(before[before.Length - suffix - 1]))))
            suffix--;

        var changedLen = after.Length - prefix - suffix;
        if (changedLen > 0)
        {
            var changed = after.Substring(prefix, changedLen).Trim();
            var maxReasonableLen = Math.Max(trimmedChoice.Length * 2 + 24, 80);
            var choiceWords = CountWords(trimmedChoice);
            var changedWords = CountWords(changed);
            var hasDisjointPunctuation = ContainsClausePunctuation(changed) && !ContainsClausePunctuation(trimmedChoice);
            if (changed.Length > 0 && changed.Length <= maxReasonableLen &&
                !hasDisjointPunctuation && changedWords <= choiceWords + 2 &&
                TryFindBounded(after, changed, StringComparison.Ordinal, out _))
                return changed;

            // Multi-point agreement edit (e.g. demonstrative + noun + later verb): pick the single best
            // stem-matching word inside the changed span instead of underlining the entire clause.
            if (changed.Length > 0 && choiceWords == 1 &&
                TryFindBestInflectedToken(changed, trimmedChoice, out var bestToken) &&
                TryFindBounded(after, bestToken, StringComparison.Ordinal, out _))
                return bestToken;
        }

        return trimmedChoice;
    }

    static int CountWords(string s)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in s)
        {
            if (IsWordPartChar(ch))
            {
                if (!inWord) { count++; inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return Math.Max(1, count);
    }

    static bool ContainsClausePunctuation(string s)
    {
        foreach (var ch in s)
            if (ch is ',' or ';' or ':' or '.' or '!' or '?' or '—' or '–' or '\n' or '\r')
                return true;
        return false;
    }

    static bool TryFindBestInflectedToken(string span, string choice, out string best)
    {
        best = "";
        var bestScore = 0;
        var choiceLower = choice.ToLowerInvariant();
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && !IsWordPartChar(span[i])) i++;
            var start = i;
            while (i < span.Length && IsWordPartChar(span[i])) i++;
            var len = i - start;
            if (len < 2) continue;
            var token = span.Substring(start, len);
            var tokenLower = token.ToLowerInvariant();
            var shared = 0;
            var max = Math.Min(choiceLower.Length, tokenLower.Length);
            while (shared < max && choiceLower[shared] == tokenLower[shared]) shared++;
            var minStem = Math.Min(3, choiceLower.Length);
            if (shared >= minStem && shared > bestScore)
            {
                bestScore = shared;
                best = token;
            }
        }
        return best.Length > 0;
    }

    static bool IsWordPartChar(char c) =>
        char.IsLetterOrDigit(c) ||
        CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    static bool IsWordChar(char c) => IsWordPartChar(c) && !IsUnspacedScriptChar(c);

    static bool IsUnspacedScriptChar(char c) =>
        c is (>= '\u3040' and <= '\u30FF') // Hiragana, Katakana
          or (>= '\u31F0' and <= '\u31FF') // Katakana Phonetic Extensions
          or (>= '\u3400' and <= '\u4DBF') // CJK Extension A
          or (>= '\u4E00' and <= '\u9FFF') // CJK Unified Ideographs
          or (>= '\uF900' and <= '\uFAFF') // CJK Compatibility Ideographs
          or (>= '\u0E00' and <= '\u0E7F') // Thai
          or (>= '\u0E80' and <= '\u0EFF') // Lao
          or (>= '\u1000' and <= '\u109F') // Burmese / Myanmar
          or (>= '\u1780' and <= '\u17FF'); // Khmer
}
