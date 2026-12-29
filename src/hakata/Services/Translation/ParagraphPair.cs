using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>The part of the source and of the translation that a request about one phrase sends: the paragraph that
/// holds the phrase and the one it pairs with. The whole texts when that pair cannot be told for sure.</summary>
/// <param name="OutputStart">Where <see cref="Output"/> begins in the full translation.</param>
internal readonly partial record struct ParagraphPair(string Source, string Output, int OutputStart)
{
    /// <summary>The source and the translation together, in characters. Asked about one line of a dialogue, a model does
    /// not know what the line is about, and in a text this short the rest costs little.</summary>
    const int MaxShortTextLength = 800;

    [GeneratedRegex(@"\r?\n(?:[ \t]*\r?\n)+")]
    private static partial Regex BlankLineRegex();

    /// <summary>A line break after a sentence. A line wrapped inside a sentence is not a border.</summary>
    [GeneratedRegex("""(?<=[.!?…。！？؟۔।]["'”“’»›)\]」』）】]?[ \t]*)\r?\n""")]
    private static partial Regex SentenceLineRegex();

    internal static ParagraphPair Whole(string source, string output) =>
        new(source, output.Trim(), output.Length - output.TrimStart().Length);

    /// <summary>For an AI rewrite of the word at <paramref name="start"/> of the translation, -1 when it is unknown.</summary>
    internal static ParagraphPair ForRewrite(string source, string output, WordInsight? insight, int start) =>
        insight is null || start < 0
            ? Whole(source, output)
            : ForOutputPhrase(source, output, [start], insight.Current.Trim().Length, insight.Word);

    /// <summary>For looking up a phrase the user has selected, at <paramref name="outputStart"/> of the translation when
    /// that is known.</summary>
    internal static ParagraphPair ForLookup(string source, string output, string phrase, bool fromOutput, int outputStart)
    {
        if (IsShort(source, output)) return Whole(source, output);
        if (!fromOutput) return ForSourcePhrase(source, output, phrase);
        var places = outputStart >= 0 ? [outputStart] : InsightTracker.FindAll(output, phrase);
        return ForOutputPhrase(source, output, places, phrase.Length, "");
    }

    /// <summary>For more variants of <paramref name="insight"/>, asked as <paramref name="options"/> say.</summary>
    internal static ParagraphPair ForMoreVariants(
        string source, string output, WordInsight insight, InsightRequestOptions options)
    {
        if (IsShort(source, output)) return Whole(source, output);
        var phrase = options.FocusPhrase?.Trim() ?? "";
        if (!options.FocusIsFromOutput) return ForSourcePhrase(source, output, phrase);
        var places = InsightTracker.TryFindTarget(output, insight, 0, 0, out var start)
            ? [start]
            : InsightTracker.FindPlaces(output, insight);
        return ForOutputPhrase(source, output, places, phrase.Length, insight.Word);
    }

    static bool IsShort(string source, string output) => source.Length + output.Length <= MaxShortTextLength;

    /// <param name="places">Where the phrase may stand in the translation, all of them have to be in one paragraph.</param>
    /// <param name="sourceWord">The word the phrase translates, empty when it is unknown.</param>
    internal static ParagraphPair ForOutputPhrase(
        string source, string output, IReadOnlyList<int> places, int length, string sourceWord) =>
        Narrow(source, output, sourcePhrase: null, places, length, sourceWord);

    /// <summary>For a phrase of the source, whose place is not known: all its occurrences have to be in one paragraph.</summary>
    internal static ParagraphPair ForSourcePhrase(string source, string output, string phrase) =>
        Narrow(source, output, phrase, places: [], phrase.Length, sourceWord: "");

    /// <summary>Takes the pair of blank-line paragraphs with the phrase, then the pair of sentence lines inside it.</summary>
    static ParagraphPair Narrow(
        string source, string output, string? sourcePhrase, IReadOnlyList<int> places, int length, string sourceWord)
    {
        var whole = Whole(source, output);
        if (Inside(whole, BlankLineRegex(), isSameLinesRequired: false) is not { } block) return whole;
        return Inside(block, SentenceLineRegex(), isSameLinesRequired: true) ?? block;

        // Null when the paragraphs of the two texts cannot be paired or the phrase is not in one of them.
        ParagraphPair? Inside(ParagraphPair pair, Regex border, bool isSameLinesRequired)
        {
            var sources = FindParagraphs(pair.Source, border);
            var outputs = FindParagraphs(pair.Output, border);
            if (sources.Count != outputs.Count) return null;
            // Wrapped text can have equally many sentences ending a line on both sides without them corresponding.
            if (isSameLinesRequired && !sources.Zip(outputs).All(p =>
                    CountBreaks(pair.Source, p.First) == CountBreaks(pair.Output, p.Second)))
                return null;

            var index = sourcePhrase is not null
                ? FindParagraphOfAll(sources, InsightTracker.FindAll(pair.Source, sourcePhrase), length)
                : FindParagraphOfAll(outputs, [.. places.Select(p => p - pair.OutputStart)], length);
            if (index < 0) return null;

            var (from, to) = (sources[index], outputs[index]);
            var narrowed = new ParagraphPair(
                pair.Source[from.Start..from.End], pair.Output[to.Start..to.End], pair.OutputStart + to.Start);
            // The word standing only outside the paragraph shows a wrong pair. A model may also name a word that is
            // nowhere in the source (another form or language), which shows nothing.
            var isPairedWrongly = sourceWord.Length > 0 &&
                InsightTracker.FindAll(narrowed.Source, sourceWord).Count == 0 &&
                InsightTracker.FindAll(pair.Source, sourceWord).Count > 0;
            return isPairedWrongly ? null : narrowed;
        }
    }

    /// <summary>The full translation with <paramref name="changed"/> in place of <see cref="Output"/>.</summary>
    internal string PutBack(string output, string changed) =>
        output[..OutputStart] + changed + output[(OutputStart + Output.Length)..];

    static int CountBreaks(string text, (int Start, int End) paragraph) =>
        text.AsSpan(paragraph.Start, paragraph.End - paragraph.Start).Count('\n');

    /// <summary>The paragraphs without the whitespace around them.</summary>
    static List<(int Start, int End)> FindParagraphs(string text, Regex border)
    {
        var paragraphs = new List<(int Start, int End)>();
        var from = 0;
        foreach (Match match in border.Matches(text))
        {
            Add(from, match.Index);
            from = match.Index + match.Length;
        }
        Add(from, text.Length);
        return paragraphs;

        void Add(int start, int end)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (start < end) paragraphs.Add((start, end));
        }
    }

    /// <summary>The paragraph that holds the phrase at every one of <paramref name="places"/>, or -1.</summary>
    static int FindParagraphOfAll(List<(int Start, int End)> paragraphs, IReadOnlyList<int> places, int length)
    {
        var found = -1;
        foreach (var place in places)
        {
            var index = paragraphs.FindIndex(p => place >= p.Start && place + length <= p.End);
            if (index < 0 || (found >= 0 && index != found)) return -1;
            found = index;
        }
        return found;
    }
}
