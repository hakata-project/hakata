using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>A replacement that waits for the user to click one of several identical words.</summary>
public sealed record InsightPick(WordInsight Insight, string Text, bool UseAi, IReadOnlyList<int> Places);

/// <summary>Tells which word of the translation an insight belongs to. Identical words cannot be told apart by the text
/// alone, so the place is known only while the user has pointed at it and the text has not changed since.</summary>
internal static class InsightTracker
{
    const int MaxStates = 20;

    /// <summary>Every place where the insight's word stands now.</summary>
    internal static List<int> FindPlaces(string output, WordInsight insight) =>
        // After "very important" → "important", the word inside another "very important" is not the replaced one.
        FindOutside(output, insight.Current, insight.CanRevertWord ? insight.Original : "");

    /// <summary>Finds the one word to replace: the selected one, the one the user pointed at, or the only one.
    /// Returns false when the word is missing or the user has to choose.</summary>
    internal static bool TryFindTarget(string output, WordInsight insight, int selectionStart, int selectionEnd, out int start)
    {
        var places = FindPlaces(output, insight);
        start = -1;
        if (places.Count == 0) return false;

        var known = insight.OutputStart is { } place && places.Contains(place) ? place : -1;
        var selected = FindSelected(output, insight, places, selectionStart, selectionEnd);
        if (insight.CanRevertWord && known >= 0) start = known; // a revert belongs to the replaced word only
        else if (selected >= 0) start = selected;
        else if (known >= 0) start = known;
        else if (places.Count == 1 && !MayBelongToAnotherWord(insight)) start = places[0];
        return start >= 0;
    }

    /// <summary>Places to underline or open, the known one first. An edited insight has only the word it replaced, or none
    /// when that word cannot be told from identical ones.</summary>
    internal static List<int> FindShownPlaces(string output, WordInsight insight)
    {
        var isKnown = TryFindTarget(output, insight, 0, 0, out var target);
        if (insight.CanRevertWord) return isKnown ? [target] : [];
        var places = FindPlaces(output, insight);
        if (isKnown && places.Remove(target)) places.Insert(0, target);
        return places;
    }

    /// <summary>Remembers the word the user pointed at, unless the span covers none or several of them.</summary>
    internal static void PointAt(WordInsight insight, string output, int start, int length)
    {
        var touched = FindPlaces(output, insight).FindAll(p => Overlaps(p, insight, start, length));
        if (touched.Count == 1) insight.OutputStart = touched[0];
    }

    /// <summary>Binds a looked up insight to the phrase the user had selected. The model may name it in another form
    /// ("совет" for "совета"), which is not there or is another word.</summary>
    internal static void BindToSelection(WordInsight insight, string output, string phrase, int start)
    {
        var isSelected = FindPlaces(output, insight).Exists(p => Overlaps(p, insight, start, phrase.Length));
        if (!isSelected)
        {
            insight.Current = phrase;
            insight.Original = phrase;
        }
        PointAt(insight, output, start, phrase.Length);
    }

    /// <summary>True when the only word left may be an identical one, not the word this insight replaced.</summary>
    internal static bool MayBelongToAnotherWord(WordInsight insight) =>
        insight.CanRevertWord && insight.HadIdenticalWords && insight.OutputStart is null;

    /// <summary>Records that <paramref name="rendered"/> now stands in the translation instead of the insight's word, at
    /// <paramref name="start"/> or at an unknown place.</summary>
    internal static void SetApplied(WordInsight insight, string output, string rendered, string activeVariant, int? start)
    {
        if (string.IsNullOrWhiteSpace(insight.Original) && insight.HasCurrent)
            insight.Original = insight.Current;
        insight.Current = rendered;
        insight.ActiveVariant = activeVariant;
        insight.OutputStart = start;
        insight.HadIdenticalWords = start is null; // the same word found later may not be the one written now
        ForgetSelectedWord(insight);
        insight.SyncActiveState();
        Refresh(insight, output);
    }

    /// <summary>Forgets the edit of a word after the whole translation was restored.</summary>
    internal static void Reset(WordInsight insight, string output)
    {
        var original = string.IsNullOrWhiteSpace(insight.Original) ? insight.Current : insight.Original;
        SetApplied(insight, output, original, activeVariant: "", start: null);
    }

    /// <summary>Updates what depends on the text: whether the word is there, whether it has identical ones, and whether
    /// it can be reverted without the AI.</summary>
    internal static void Refresh(WordInsight insight, string output)
    {
        var count = FindPlaces(output, insight).Count;
        insight.IsMissing = count == 0 && insight.HasCurrent;
        insight.NeedsAiToRevert = insight.IsMissing && FindTextBefore(insight, output) is null;
        if (count > 1) insight.HadIdenticalWords = true;
    }

    /// <summary>Must run after every change of the translation: the known place is no longer valid.</summary>
    internal static void OnOutputChanged(WordInsight insight, string output)
    {
        insight.OutputStart = null;
        Refresh(insight, output);
    }

    /// <summary>Must run before a replacement changes the translation, for all loaded insights.</summary>
    internal static void OnReplacing(IEnumerable<WordInsight> loaded, string output)
    {
        foreach (var insight in loaded) SaveState(insight, output, textBefore: null);
    }

    /// <summary>Records in all loaded insights that a variant of <paramref name="replaced"/> has turned the translation
    /// <paramref name="before"/> into <paramref name="after"/>.</summary>
    internal static void OnReplaced(IEnumerable<WordInsight> loaded, WordInsight? replaced, string before, string after,
        RenderedVariant rendered, string activeVariant)
    {
        string? textBefore = null;
        if (replaced is not null)
        {
            textBefore = replaced.CanRevertWord ? FindTextBefore(replaced, before) : before;
            SetApplied(replaced, after, rendered.Text, activeVariant, rendered.Start);
        }
        foreach (var insight in loaded)
        {
            var isReplaced = ReferenceEquals(insight, replaced);
            // The replacement has written a word that another edited insight looks for.
            if (!isReplaced && insight.CanRevertWord && FindAll(rendered.Text, insight.Current.Trim()).Count > 0)
                insight.HadIdenticalWords = true;
            SaveState(insight, after, isReplaced ? textBefore : null);
            Refresh(insight, after);
        }
    }

    /// <summary>The translation before the word of <paramref name="insight"/> was replaced. Null when anything else has
    /// changed since then: it would be lost.</summary>
    internal static string? FindTextBefore(WordInsight insight, string output) =>
        insight.CanRevertWord ? FindState(insight, output)?.TextBefore : null;

    /// <summary>Must run after the text from <see cref="FindTextBefore"/> was put back.</summary>
    internal static void OnTextBeforeRestored(IEnumerable<WordInsight> loaded, WordInsight reverted, string output)
    {
        foreach (var insight in loaded) TryRestoreState(insight, output);
        if (reverted.CanRevertWord) Reset(reverted, output); // its state was too old to be kept
    }

    /// <summary>Gives the insights read from the history the states that only the other window remembers.</summary>
    internal static void TakeStates(IEnumerable<WordInsight> insights, IEnumerable<WordInsight> others, string output)
    {
        var rest = others.ToList();
        foreach (var insight in insights)
        {
            var same = rest.Find(o => o.Word == insight.Word && o.Current == insight.Current && o.ActiveVariant == insight.ActiveVariant);
            if (same is null) continue;
            rest.Remove(same); // an equal insight further on has its own states
            insight.States = [.. same.States];
            insight.IsCurrentSelected = same.IsCurrentSelected;
            TryRestoreState(insight, output);
        }
    }

    static InsightState? FindState(WordInsight insight, string output) => insight.States.Find(s => s.Output == output);

    /// <summary>Remembers the insight as it is now for this exact text.</summary>
    static void SaveState(WordInsight insight, string output, string? textBefore)
    {
        textBefore ??= FindState(insight, output)?.TextBefore;
        insight.States.RemoveAll(s => s.Output == output);
        insight.States.Add(new InsightState(
            output, insight.Current, insight.ActiveVariant, insight.OutputStart, insight.HadIdenticalWords, textBefore));
        if (insight.States.Count > MaxStates) insight.States.RemoveAt(0);
    }

    static bool TryRestoreState(WordInsight insight, string output)
    {
        if (FindState(insight, output) is not { } state) return false;
        insight.Current = state.Current;
        insight.ActiveVariant = state.ActiveVariant;
        insight.HadIdenticalWords = state.HadIdenticalWords;
        insight.OutputStart = state.OutputStart;
        ForgetSelectedWord(insight);
        insight.SyncActiveState();
        Refresh(insight, output);
        return true;
    }

    /// <summary>Follows undo, redo and typing: the text of a remembered state brings that state back. Otherwise recognises
    /// that the user has put the original phrase back by hand, but only when no replaced word is left: it could have been
    /// another word that was edited. Returns true when the insight has changed.</summary>
    internal static bool FollowManualEdit(WordInsight insight, string before, string after)
    {
        if (TryRestoreState(insight, after)) return true;
        if (!insight.CanRevertWord || FindPlaces(after, insight).Count > 0) return false;
        var isRestored = FindOutside(after, insight.Original, insight.Current).Count >
            FindOutside(before, insight.Original, insight.Current).Count;
        if (isRestored) Reset(insight, after);
        return isRestored;
    }

    /// <summary>Takes over the form a scan has named after the user corrected the ending of the replaced word by hand.
    /// Otherwise the edited insight would look for a word that is no longer in the text.</summary>
    internal static void FollowCorrection(WordInsight insight, string scannedForm, string output)
    {
        if (!insight.CanRevertWord || FindPlaces(output, insight).Count > 0) return;
        var isSameWord = InsightMatcher.FindInflected(scannedForm, insight.Current).Contains((0, scannedForm.Length));
        if (!isSameWord) return;

        var textBefore = FindLastTextWithWord(insight);
        var countBefore = textBefore is null ? 0 : FindAll(textBefore, scannedForm).Count;
        var isAdded = FindAll(output, scannedForm).Count > countBefore;
        if (!isAdded) return; // it stood in the text before the correction, so it is another word

        if (textBefore is null || countBefore > 0) insight.HadIdenticalWords = true;
        var variant = insight.ActiveVariant; // a new Current resets it
        insight.Current = scannedForm;
        insight.ActiveVariant = variant;
        SaveState(insight, output, textBefore: null);
    }

    /// <summary>True when the user has deleted the replaced word, not just corrected its ending: nothing is left to
    /// revert.</summary>
    internal static bool IsDeleted(WordInsight insight, string output)
    {
        var isFound = FindPlaces(output, insight).Count > 0;
        if (!insight.CanRevertWord || isFound || FindTextBefore(insight, output) is not null) return false;
        var textBefore = FindLastTextWithWord(insight);
        var isWrittenInAnotherForm = textBefore is null && insight.States.Count > 0; // the AI may inflect the variant
        if (isWrittenInAnotherForm) return false;

        // The text may have the same words elsewhere, so their number tells whether they have gone from here.
        textBefore ??= insight.Current;
        var current = insight.Current;
        return InsightMatcher.FindWords(current).TrueForAll(word =>
            CountForms(output, current[word.Start..word.End]) < CountForms(textBefore, current[word.Start..word.End]));
    }

    /// <summary>Counts a word in all its grammatical forms. Chinese and Japanese are written without spaces, there only the
    /// exact word can be found.</summary>
    static int CountForms(string text, string word) =>
        Math.Max(InsightMatcher.FindInflected(text, word).Count, FindAll(text, word).Count);

    static string? FindLastTextWithWord(WordInsight insight) =>
        insight.States.FindLast(s => FindPlaces(s.Output, insight).Count > 0)?.Output;

    /// <summary>The model sometimes does not name the current word; then it is the one the user has selected.</summary>
    internal static void TakeCurrentFromSelection(WordInsight insight, string output, int selectionStart, int selectionEnd)
    {
        if (insight.HasCurrent) return;
        var (start, end) = NormalizeSelection(output, selectionStart, selectionEnd);
        var selected = InsightMatcher.NormalizePhraseEdgePunctuation(output[start..end]);
        var isWholeWord = FindAll(output, selected).Exists(p => p >= start && p + selected.Length <= end);
        if (!isWholeWord) return;
        insight.Current = selected;
        insight.Original = selected;
        insight.IsCurrentSelected = true;
    }

    /// <summary>A word taken from the selection is remembered only while it is replaced: the user may have selected a wrong
    /// one.</summary>
    internal static void ForgetSelectedWord(WordInsight insight)
    {
        if (!insight.IsCurrentSelected || insight.CanRevertWord) return;
        insight.Current = "";
        insight.OutputStart = null;
    }

    static (int Start, int End) NormalizeSelection(string output, int selectionStart, int selectionEnd) =>
        (Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, output.Length),
         Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, output.Length));

    static int FindSelected(string output, WordInsight insight, List<int> places, int selectionStart, int selectionEnd)
    {
        var (start, end) = NormalizeSelection(output, selectionStart, selectionEnd);
        var selected = InsightMatcher.NormalizePhraseEdgePunctuation(output[start..end]);
        var current = InsightMatcher.NormalizePhraseEdgePunctuation(insight.Current);
        if (!string.Equals(selected, current, StringComparison.OrdinalIgnoreCase)) return -1;
        var index = places.FindIndex(p => Overlaps(p, insight, start, end - start));
        return index < 0 ? -1 : places[index];
    }

    static bool Overlaps(int place, WordInsight insight, int start, int length) =>
        place < start + length && place + insight.Current.Trim().Length > start;

    /// <summary>Start positions of <paramref name="phrase"/>, ignoring case, except those inside
    /// <paramref name="longerPhrase"/>.</summary>
    static List<int> FindOutside(string text, string phrase, string longerPhrase)
    {
        phrase = phrase.Trim();
        longerPhrase = longerPhrase.Trim();
        var places = FindAll(text, phrase);
        if (places.Count == 0 || longerPhrase.Length <= phrase.Length ||
            !longerPhrase.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            return places;
        var longer = FindAll(text, longerPhrase);
        places.RemoveAll(p => longer.Exists(l => p >= l && p + phrase.Length <= l + longerPhrase.Length));
        return places;
    }

    internal static List<int> FindAll(string text, string phrase)
    {
        var places = new List<int>();
        var from = 0;
        while (InsightMatcher.TryFindBounded(text, phrase, StringComparison.OrdinalIgnoreCase, out var place, from))
        {
            places.Add(place);
            from = place + phrase.Length;
        }
        return places;
    }
}
