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
    const int MaxAbbreviationLength = 4;
    const string Quotes = "\"«»„“”「」『』《》";
    const string QuotesAndBrackets = "()[]{}" + Quotes;
    const string Apostrophes = "'‘’";

    /// <summary>Marks that never belong to the word before them. A dot may: "Dr."</summary>
    const string TrailingMarks = ",;:!?…。、，！？：；";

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

        insight.OutputStart = start; // a revert brings the known place back too
        var end = start + insight.Current.Trim().Length;
        var adapted = MatchLeadingCapitalization(current, start, text);
        var updated = string.Concat(current.AsSpan(0, start), adapted, current.AsSpan(end));
        result = new ReplacementResult(updated, start + adapted.Length, Loc.T("Services_Insight_ReplacedVariant"), adapted);
        return true;
    }

    /// <summary>What <see cref="TryApplyVariant"/> would make of the translation, without touching the insight. False also
    /// when the result cannot be told in advance.</summary>
    internal static bool TryPreviewVariant(
        string current, WordInsight insight, string text, int selectionStart, int selectionEnd, out ReplacementResult result)
    {
        if (!TryApplyVariant(current, insight.Clone(), text, selectionStart, selectionEnd, out result)) return false;
        var isOriginal = string.Equals(insight.Original.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!isOriginal) return true;
        // The original wording comes back together with the text around it, which the AI may have changed.
        var textBefore = InsightTracker.FindTextBefore(insight, current);
        return textBefore is null || textBefore == result.UpdatedText;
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

    /// <summary>The phrase to look up for a selection: "advice" for "advice,", or a replacement would remove the comma too.
    /// With a dot, brackets or quotes inside, the outer ones may belong to the phrase ("e.g.", "plan (draft)") and stay.</summary>
    internal static string TrimSelectedPhrase(string? selection)
    {
        var phrase = NormalizePhraseEdgePunctuation(selection);
        var hasMarksInside = phrase.AsSpan().ContainsAny("." + QuotesAndBrackets);
        return hasMarksInside ? selection!.Trim().TrimEnd(TrailingMarks.ToCharArray()) : phrase;
    }

    /// <summary>Cuts off the marks that older versions saved around the word, as in "advice," or "(advice)": a replacement
    /// must leave them in the text.</summary>
    internal static void CutOuterMarks(WordInsight insight, string output)
    {
        // They may be nested: "«advice.»,".
        while (TryCutTrailingMarks(insight) || TryCutDot(insight, output) || TryCutQuotes(insight)) { }
    }

    static bool TryCutTrailingMarks(WordInsight insight)
    {
        var word = insight.Current.TrimEnd(TrailingMarks.ToCharArray());
        return TryCut(insight, "", insight.Current[word.Length..], otherMarks: "." + TrailingMarks);
    }

    static bool TryCutDot(WordInsight insight, string output)
    {
        var word = insight.Current.TrimEnd('.');
        var dots = insight.Current[word.Length..];
        if (dots == "." && !IsSentenceEnd(output, insight.Current)) return false;
        return TryCut(insight, "", dots, otherMarks: "." + TrailingMarks);
    }

    static bool TryCutQuotes(WordInsight insight)
    {
        var quotes = (QuotesAndBrackets + Apostrophes).ToCharArray();
        var word = insight.Current.Trim(quotes);
        if (word.AsSpan().ContainsAny(QuotesAndBrackets)) return false; // "plan (draft)"

        var start = insight.Current.Length - insight.Current.TrimStart(quotes).Length;
        var before = insight.Current[..start];
        var after = insight.Current[(start + word.Length)..];
        var isPair = before.Length > 0 && after.Length > 0;
        if (!isPair && (before + after).AsSpan().ContainsAny(Apostrophes)) return false; // "the dogs'"
        return TryCut(insight, before, after, QuotesAndBrackets);
    }

    /// <summary>Cuts <paramref name="before"/> and <paramref name="after"/> off all phrases of the insight. Returns false
    /// when there is nothing to cut or the marks have to be replaced together with the word.</summary>
    static bool TryCut(WordInsight insight, string before, string after, string otherMarks)
    {
        var isWordLeft = insight.Current.Length > before.Length + after.Length;
        if (before.Length + after.Length == 0 || !isWordLeft) return false;
        // When only the original has a comma, the text has lost it, and a revert brings it back.
        if (!HasMarks(insight.Original)) return false;
        // A variant with other marks ("Good day." for "Hi!") has to replace the old ones.
        if (insight.Alternatives.Exists(a => a is not null && HasOtherMarks(Cut(a.Text)))) return false;

        var variant = insight.ActiveVariant; // a new Current resets it
        insight.Current = Cut(insight.Current);
        insight.Original = Cut(insight.Original);
        insight.ActiveVariant = Cut(variant);
        foreach (var alt in insight.Alternatives)
            if (alt is not null) alt.Text = Cut(alt.Text);
        return true;

        bool HasMarks(string text) =>
            text.Length > before.Length + after.Length &&
            text.StartsWith(before, StringComparison.Ordinal) && text.EndsWith(after, StringComparison.Ordinal);

        bool HasOtherMarks(string text) =>
            text.Length > 0 && (otherMarks.Contains(text[^1]) || (before.Length > 0 && otherMarks.Contains(text[0])));

        // French puts spaces between the word and the marks, they stay in the text too.
        string Cut(string text) => HasMarks(text) ? text[before.Length..^after.Length].Trim() : text;
    }

    /// <summary>True when the dot of <paramref name="phrase"/> ends a sentence wherever the phrase stands: a new line, a
    /// capital letter or a quote follows. "Dr. Smith" looks the same, so a short word keeps its dot.</summary>
    static bool IsSentenceEnd(string output, string phrase)
    {
        var lastWord = phrase[(phrase.LastIndexOf(' ') + 1)..].TrimEnd('.');
        var places = InsightTracker.FindAll(output, phrase);
        return places.Count > 0 && places.TrueForAll(place =>
        {
            var rest = output[(place + phrase.Length)..].TrimStart(' ', '\t', '\u00A0');
            if (rest.Length == 0 || rest[0] is '\n' or '\r') return true;
            var isNewSentence = Quotes.Contains(rest[0]) || (char.IsLetter(rest[0]) && !char.IsLower(rest[0]));
            return isNewSentence && lastWord.Length > MaxAbbreviationLength;
        });
    }

    internal static bool IsTrimPunctuation(char c) =>
        char.IsWhiteSpace(c) || c is '.' or ',' or ';' or ':' or '!' or '?' or '"' or '\'' or '`'
            or '«' or '»' or '„' or '“' or '”' or '‘' or '’' or '(' or ')' or '[' or ']' or '{' or '}'
            or '—' or '–' or '…' or '。' or '、' or '，' or '！' or '？' or '「' or '」' or '『' or '』';

    internal static List<(int Start, int End)> FindWords(string s)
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

    /// <summary>Finds the phrases of <paramref name="text"/> that are <paramref name="choice"/> in another grammatical form
    /// ("рекомендацию" for "рекомендация"): each word begins like its counterpart.</summary>
    internal static List<(int Start, int End)> FindInflected(string text, string choice)
    {
        var found = new List<(int Start, int End)>();
        var words = FindWords(text);
        var choiceWords = FindWords(choice);
        if (choiceWords.Count == 0) return found;
        for (var first = 0; first + choiceWords.Count <= words.Count; first++)
        {
            var matched = 0;
            while (matched < choiceWords.Count &&
                   HasSameStem(text.AsSpan()[words[first + matched].Start..words[first + matched].End],
                       choice.AsSpan()[choiceWords[matched].Start..choiceWords[matched].End]))
                matched++;
            if (matched == choiceWords.Count) found.Add((words[first].Start, words[first + matched - 1].End));
        }
        return found;
    }

    /// <summary>True when the common beginning is long enough for two forms of one word: "совет" and "совета", but not
    /// "совет" and "совершенно".</summary>
    internal static bool HasSameStem(ReadOnlySpan<char> word, ReadOnlySpan<char> choice)
    {
        var shared = 0;
        while (shared < word.Length && shared < choice.Length &&
               char.ToLowerInvariant(word[shared]) == char.ToLowerInvariant(choice[shared])) shared++;
        return shared >= Math.Min(3, choice.Length) && shared * 2 >= Math.Max(word.Length, choice.Length);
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
