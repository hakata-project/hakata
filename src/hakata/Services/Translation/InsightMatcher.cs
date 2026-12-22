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
    /// <summary>Replaces the word of <paramref name="insight"/> in <paramref name="current"/> with <paramref name="text"/>.
    /// The selection matters only when it covers that word. Returns false when the word is missing or the user has to
    /// choose between identical ones.</summary>
    internal static bool TryApplyVariant(
        string current,
        WordInsight? insight,
        string text,
        int selectionStart,
        int selectionEnd,
        out ReplacementResult result)
    {
        result = default;
        current ??= "";
        if (insight is null || string.IsNullOrEmpty(text)) return false;
        InsightTracker.TakeCurrentFromSelection(insight, current, selectionStart, selectionEnd);
        if (!InsightTracker.TryFindTarget(current, insight, selectionStart, selectionEnd, out var start)) return false;

        var end = start + insight.Current.Trim().Length;
        var adapted = MatchLeadingCapitalization(current, start, text);
        var updated = string.Concat(current.AsSpan(0, start), adapted, current.AsSpan(end));
        result = new ReplacementResult(updated, start + adapted.Length, Loc.T("Services_Insight_ReplacedVariant"), adapted);
        return true;
    }

    /// <summary>Locates the span in <paramref name="output"/> to show for <paramref name="insight"/> (popover anchor,
    /// navigation). Of several identical words it is the first one, so a replacement must not rely on it.</summary>
    internal static bool TryFindSpan(string output, WordInsight? insight, out int matchStart, out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        if (string.IsNullOrEmpty(output) || insight is null) return false;
        var places = InsightTracker.FindShownPlaces(output, insight);
        if (places.Count == 0) return false;
        matchStart = places[0];
        matchLength = insight.Current.Trim().Length;
        return true;
    }

    /// <summary>Finds the insight whose word on screen is <paramref name="phrase"/>, preferring the one known to stand at
    /// <paramref name="outputStart"/>. An edited insight belongs only to the word it replaced: the same phrase elsewhere is
    /// another word.</summary>
    internal static WordInsight? FindByOutputPhrase(IEnumerable<WordInsight> insights, string output, string phrase, int outputStart)
    {
        WordInsight? untouched = null;
        foreach (var insight in insights)
        {
            if (insight is null) continue;
            if (!string.Equals(NormalizePhraseEdgePunctuation(insight.Current), phrase, StringComparison.OrdinalIgnoreCase)) continue;
            if (outputStart < 0) return insight;
            if (InsightTracker.TryFindTarget(output, insight, 0, 0, out var start) &&
                start < outputStart + phrase.Length && start + insight.Current.Trim().Length > outputStart)
                return insight;
            if (!insight.CanRevertWord) untouched ??= insight;
        }
        return untouched;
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
    static string MatchLeadingCapitalization(string text, int start, string replacement)
    {
        if (start >= text.Length || replacement.Length == 0) return replacement;
        if (!char.IsUpper(text[start]) || !char.IsLower(replacement[0])) return replacement;
        // Mid-sentence capitals belong to the replaced word itself (English "I", German nouns), not to its position.
        if (!IsSentenceStart(text, start)) return replacement;
        // Skip if replacement already has internal uppercase letters (like "iPhone" or "eBay")
        for (var i = 1; i < replacement.Length; i++)
            if (char.IsUpper(replacement[i])) return replacement;
        return char.ToUpper(replacement[0]) + replacement[1..];
    }

    /// <summary>True when only punctuation, spaces or digits separate <paramref name="start"/> from the beginning of
    /// the text, a line, a sentence or a quotation.</summary>
    static bool IsSentenceStart(string text, int start)
    {
        if (start > 0 && text[start - 1] is '"' or '«' or '„' or '“' or '‘' or '「' or '『') return true;
        for (var i = start - 1; i >= 0; i--)
        {
            var c = text[i];
            if (c is '\n' or '\r' or '.' or '!' or '?' or '…' or ':' or '。' or '！' or '？') return true;
            if (IsWordPartChar(c) && !char.IsDigit(c)) return false;
        }
        return true;
    }

    /// <summary>Finds the first occurrence of <paramref name="candidate"/> in <paramref name="text"/>
    /// at or after <paramref name="startAt"/> whose alphanumeric/combining edges sit on word boundaries (unspaced scripts such as CJK and Thai do not
    /// require whitespace boundaries).</summary>
    internal static bool TryFindBounded(string text, string candidate, StringComparison comparison, out int index, int startAt = 0)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(candidate) || candidate.Length > text.Length)
        {
            index = -1;
            return false;
        }
        var pos = startAt;
        while (pos <= text.Length - candidate.Length)
        {
            var hit = text.IndexOf(candidate, pos, comparison);
            if (hit < 0) break;
            var leftOk = hit == 0 || !IsWordPartChar(candidate[0]) || IsUnspacedScriptChar(candidate[0])
                || !IsWordPartChar(text[hit - 1]) || IsUnspacedScriptChar(text[hit - 1]);
            var end = hit + candidate.Length;
            var rightOk = end == text.Length || !IsWordPartChar(candidate[^1]) || IsUnspacedScriptChar(candidate[^1])
                || (!IsWordPartChar(text[end]) && !IsContractionTail(text, end)) || IsUnspacedScriptChar(text[end]);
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

    /// <summary>True for an apostrophe that continues the word ("can't", "we'll"). A possessive or contracted "'s"
    /// is not part of the word, so "dog" is still found in "dog's".</summary>
    static bool IsContractionTail(string text, int index)
    {
        if (text[index] is not ('\'' or '’')) return false;
        var letter = index + 1;
        if (letter >= text.Length || !IsWordPartChar(text[letter])) return false;
        var isPossessive = text[letter] is 's' or 'S' &&
            (letter + 1 == text.Length || !IsWordPartChar(text[letter + 1]));
        return !isPossessive;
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

        // Fast path: chosen variant was written verbatim (preserving exact casing as written in `after`). An occurrence
        // that was there before is another word: the chosen one may be inflected.
        var isWritten = InsightTracker.FindAll(after, trimmedChoice).Count >
            InsightTracker.FindAll(before ?? "", trimmedChoice).Count;
        if (isWritten &&
            (TryFindBounded(after, trimmedChoice, StringComparison.Ordinal, out var exactIdx) ||
             TryFindBounded(after, trimmedChoice, StringComparison.OrdinalIgnoreCase, out exactIdx)))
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
            var choiceWords = CountWords(trimmedChoice);
            var changedWords = CountWords(changed);
            // "важное мнение" → "важной рекомендации": the adjective only agrees with the word and must not be reverted
            // with it. When the word is not recognised there, no phrase is better than one with somebody else's words.
            if (changedWords > choiceWords)
                return TryFindInflectedPhrase(changed, trimmedChoice, out var inflected) ? inflected : trimmedChoice;
            if (changed.Length > 0 && TryFindBounded(after, changed, StringComparison.Ordinal, out _))
                return changed;
        }

        return trimmedChoice;
    }

    static int CountWords(string s) => Math.Max(1, FindWords(s).Count);

    static List<(int Start, int End)> FindWords(string s)
    {
        var words = new List<(int Start, int End)>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && !IsWordPartChar(s[i])) i++;
            var start = i;
            while (i < s.Length && IsWordPartChar(s[i])) i++;
            if (i > start) words.Add((start, i));
        }
        return words;
    }

    /// <summary>Finds the words of <paramref name="span"/> that are <paramref name="choice"/> in another grammatical form:
    /// each shares the beginning with its counterpart, and the longest match wins.</summary>
    static bool TryFindInflectedPhrase(string span, string choice, out string best)
    {
        best = "";
        var bestScore = 0;
        var spanWords = FindWords(span);
        var choiceWords = FindWords(choice);
        for (var first = 0; choiceWords.Count > 0 && first + choiceWords.Count <= spanWords.Count; first++)
        {
            var score = 0;
            for (var i = 0; i < choiceWords.Count; i++)
            {
                var stem = SharedStem(span.AsSpan(spanWords[first + i].Start..spanWords[first + i].End),
                    choice.AsSpan(choiceWords[i].Start..choiceWords[i].End));
                if (stem == 0) { score = 0; break; }
                score += stem;
            }
            if (score <= bestScore) continue;
            bestScore = score;
            best = span[spanWords[first].Start..spanWords[first + choiceWords.Count - 1].End];
        }
        return best.Length > 0;
    }

    /// <summary>Length of the common beginning of two words, or 0 when it is too short to be the same word.</summary>
    static int SharedStem(ReadOnlySpan<char> word, ReadOnlySpan<char> choice)
    {
        var shared = 0;
        while (shared < word.Length && shared < choice.Length &&
               char.ToLowerInvariant(word[shared]) == char.ToLowerInvariant(choice[shared])) shared++;
        return shared >= Math.Min(3, choice.Length) ? shared : 0;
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
