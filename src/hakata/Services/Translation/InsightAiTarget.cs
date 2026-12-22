using System;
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

    /// <summary>False when the model has left the chosen word as it was, changed identical ones too, or answered with the
    /// marks.</summary>
    internal bool IsChangedIn(string updated)
    {
        if (Spot.Length == 0) return true;
        if (CountOf(updated, Prompts.SpotOpen) > CountOf(existing, Prompts.SpotOpen) ||
            CountOf(updated, Prompts.SpotClose) > CountOf(existing, Prompts.SpotClose))
            return false;
        var lostWords = InsightTracker.FindAll(existing, word).Count - InsightTracker.FindAll(updated, word).Count;
        if (lostWords > 1) return false;
        CompareWithAnswer(updated, out var isWordChanged, out var isNeighbourChanged);
        // "совет" → "хороший совет" only adds a word next to it, but then no identical word may be missing.
        return isWordChanged || (isNeighbourChanged && lostWords <= 0);
    }

    void CompareWithAnswer(string updated, out bool isWordChanged, out bool isNeighbourChanged)
    {
        isWordChanged = false;
        isNeighbourChanged = false;
        var trimmed = existing.TrimStart(); // the answer comes trimmed, and that is not a change of the first word
        var wordStart = start - (existing.Length - trimmed.Length);
        var wordEnd = wordStart + word.Length;
        var position = 0;
        foreach (var segment in TextDiff.Compute(trimmed.TrimEnd(), updated))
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
