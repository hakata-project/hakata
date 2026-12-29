using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>A variant as it is written in the translation. <paramref name="Start"/> is null when its place is uncertain.</summary>
internal readonly record struct RenderedVariant(string Text, int? Start);

/// <summary>The word an AI rewrite has to change. When the translation has identical words, <see cref="Spot"/> shows the
/// model the chosen one, and the answer is checked, because the model may change another one all the same.</summary>
internal sealed class InsightAiTarget
{
    const int SpotContextChars = 40;

    /// <summary>Articles, prepositions and pronouns change together with the word; longer words have to stay.</summary>
    const int MaxFunctionWordLength = 4;

    readonly string existing;
    readonly string word;
    readonly int start;

    InsightAiTarget(string existing, string word, int start, string spot)
    {
        this.existing = existing;
        this.word = word;
        this.start = start;
        Spot = spot;
    }

    /// <summary>The marked word with the text around it; empty when there is nothing to tell apart.</summary>
    internal string Spot { get; }

    internal static InsightAiTarget For(string existing, WordInsight? insight, int start)
    {
        if (insight is null || start < 0) return new InsightAiTarget(existing, "", 0, "");
        var word = insight.Current.Trim();
        var hasIdentical = InsightTracker.FindAll(existing, word).Count > 1;
        return new InsightAiTarget(existing, word, start, hasIdentical ? MarkWord(existing, start, start + word.Length) : "");
    }

    /// <summary>Takes more and more text around the word until that fragment occurs only once.</summary>
    static string MarkWord(string text, int start, int end)
    {
        for (var context = SpotContextChars; ; context *= 2)
        {
            var from = Math.Max(0, start - context);
            var to = Math.Min(text.Length, end + context);
            var fragment = text[from..to];
            var isUnique = text.IndexOf(fragment, StringComparison.Ordinal) == text.LastIndexOf(fragment, StringComparison.Ordinal);
            if (isUnique) return text[from..start] + Prompts.SpotOpen + text[start..end] + Prompts.SpotClose + text[end..to];
        }
    }

    /// <summary>False when the model has rewritten words that <paramref name="variant"/> does not concern, left the chosen
    /// word as it was, changed identical ones too, or answered with the marks. With <paramref name="isAdjusting"/> the
    /// variant is already in the text and only the words around it are fitted, so the word may stay.</summary>
    internal bool IsChangedIn(string updated, string variant, bool isAdjusting = false)
    {
        if (word.Length == 0) return true;
        if (HasRewrittenOtherWords(updated, variant)) return false;
        CompareWithAnswer(updated, out var isWordChanged, out var isNeighbourChanged);
        // there is no other word to take for this one
        if (Spot.Length == 0) return isAdjusting || isWordChanged || HasAddedPartOf(updated, variant);
        if (CountOf(updated, Prompts.SpotOpen) > CountOf(existing, Prompts.SpotOpen) ||
            CountOf(updated, Prompts.SpotClose) > CountOf(existing, Prompts.SpotClose))
            return false;
        var lostWords = InsightTracker.FindAll(existing, word).Count - InsightTracker.FindAll(updated, word).Count;
        if (lostWords > 1) return false;
        // "совет" → "хороший совет" only adds a word next to it, but then no identical word may be missing.
        return isWordChanged || (isNeighbourChanged && lostWords <= 0);
    }

    /// <summary>A variant may keep the word and add to it, also away from it: "gave" → "gave up", "I gave it up".</summary>
    bool HasAddedPartOf(string updated, string variant) =>
        InsightTracker.FindAll(updated, variant.Trim()).Count > InsightTracker.FindAll(existing, variant.Trim()).Count ||
        WordsOf(variant.Replace(word, " ")).Exists(part => CountForms(updated, part) > CountForms(existing, part));

    void CompareWithAnswer(string updated, out bool isWordChanged, out bool isNeighbourChanged)
    {
        isWordChanged = false;
        isNeighbourChanged = false;
        var position = 0;
        foreach (var segment in CompareTrimmed(updated, out var wordStart, out var wordEnd))
        {
            var end = segment.Kind == DiffKind.Added ? position : position + segment.Text.Length;
            if (segment.Kind != DiffKind.Unchanged)
            {
                if (position < wordEnd && end > wordStart) isWordChanged = true;
                else if (position <= wordEnd && end >= wordStart && segment.Text.Any(char.IsLetterOrDigit)) // not just punctuation
                    isNeighbourChanged = true;
            }
            position = end;
        }
    }

    /// <summary>The answer comes trimmed, and that is not a change of the first word.</summary>
    IReadOnlyList<DiffSegment> CompareTrimmed(string updated, out int wordStart, out int wordEnd)
    {
        var trimmed = existing.TrimStart();
        wordStart = start - (existing.Length - trimmed.Length);
        wordEnd = wordStart + word.Length;
        return TextDiff.Compute(trimmed.TrimEnd(), updated);
    }

    /// <summary>Another form of the same word ("wichtiger" → "wichtige") is agreement with the variant, any other word is not.</summary>
    bool HasRewrittenOtherWords(string updated, string variant)
    {
        var lostWords = new List<string>();
        var addedWords = new List<string>();
        var addedElsewhere = new List<string>();
        var position = 0;
        var changeStart = -1; // where the current run of changes begins
        foreach (var segment in CompareTrimmed(updated, out var wordStart, out var wordEnd))
        {
            if (segment.Kind == DiffKind.Unchanged)
            {
                position += segment.Text.Length;
                changeStart = -1;
                continue;
            }
            if (changeStart < 0) changeStart = position;
            var words = InsightMatcher.FindWords(segment.Text);
            if (segment.Kind == DiffKind.Added)
            {
                var isAtTheWord = changeStart <= wordEnd && position >= wordStart;
                var texts = words.ConvertAll(w => segment.Text[w.Start..w.End]);
                addedWords.AddRange(texts);
                if (!isAtTheWord) addedElsewhere.AddRange(texts);
                continue;
            }
            foreach (var (from, to) in words)
            {
                var isTheWord = position + from < wordEnd && position + to > wordStart;
                if (!isTheWord) lostWords.Add(segment.Text[from..to]);
            }
            position += segment.Text.Length;
        }

        var ownWords = WordsOf(variant);
        return lostWords.Exists(lost => !IsFormOfAny(lost, addedWords)) ||
               addedElsewhere.Exists(added => !IsFormOfAny(added, lostWords) && !IsFormOfAny(added, ownWords));
    }

    static bool IsFormOfAny(string word, List<string> others)
    {
        if (word.Any(char.IsDigit)) return others.Contains(word); // a number has no forms
        return word.Length <= MaxFunctionWordLength ||
               others.Exists(other => InsightMatcher.HasSameStem(word, other) || AreShortForms(word, other));
    }

    /// <summary>Agreement can leave only the first letters of a short word: "belle" → "beau", "these" → "this".</summary>
    static bool AreShortForms(string word, string other) =>
        word.Length is >= 2 and <= 6 && other.Length is >= 2 and <= 6 &&
        string.Compare(word, 0, other, 0, 2, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>True when the model has undone the replacement of <paramref name="original"/> by <paramref name="variant"/>:
    /// the longest word that only the original has is there again.</summary>
    internal bool BringsBack(string updated, string original, string variant)
    {
        var ownWords = WordsOf(variant);
        var replaced = WordsOf(original).FindAll(w => !ownWords.Exists(own => InsightMatcher.HasSameStem(w, own))).MaxBy(w => w.Length)
                       ?? original;
        return CountForms(updated, replaced) > CountForms(existing, replaced);
    }

    /// <summary>Forms are found by the words of the text, which a script without spaces does not have.</summary>
    static int CountForms(string text, string word) =>
        Math.Max(InsightMatcher.FindInflected(text, word).Count, InsightTracker.FindAll(text, word).Count);

    static List<string> WordsOf(string text) => InsightMatcher.FindWords(text).ConvertAll(w => text[w.Start..w.End]);

    /// <summary>Finds the variant in the answer, possibly inflected. The place is given only when it is certain: a revert
    /// puts the original word there.</summary>
    internal RenderedVariant FindRendered(string updated, string variant)
    {
        variant = variant.Trim();
        var before = existing[..start];
        var after = existing[(start + word.Length)..];
        if (word.Length > 0 && TryFindBetween(updated, before.TrimStart(), after.TrimEnd(), out var replacement))
            return replacement;

        var written = InsightTracker.FindAll(updated, variant);
        if (written.Count == 1 && InsightTracker.FindAll(before + after, variant).Count == 0)
            return new RenderedVariant(updated.Substring(written[0], variant.Length), written[0]);

        var inflected = InsightMatcher.FindInflected(updated, variant)
            .FindAll(p => InsightTracker.FindAll(existing, updated[p.Start..p.End]).Count == 0);
        if (inflected.Count != 1) return new RenderedVariant(variant, null);
        var (from, to) = inflected[0];
        // The model could have inflected a similar word that was there before.
        var isCertain = InsightMatcher.FindInflected(before + after, variant).Count == 0;
        return new RenderedVariant(updated[from..to], isCertain ? from : null);
    }

    /// <summary>When the text around the word is the same, all that stands between has replaced it.</summary>
    static bool TryFindBetween(string updated, string before, string after, out RenderedVariant replacement)
    {
        replacement = default;
        var end = updated.Length - after.Length;
        if (end <= before.Length || !updated.StartsWith(before, StringComparison.Ordinal) ||
            !updated.EndsWith(after, StringComparison.Ordinal))
            return false;
        replacement = new RenderedVariant(updated[before.Length..end], before.Length);
        return !string.IsNullOrWhiteSpace(replacement.Text);
    }

    static int CountOf(string text, char mark)
    {
        var count = 0;
        foreach (var c in text)
            if (c == mark) count++;
        return count;
    }
}
