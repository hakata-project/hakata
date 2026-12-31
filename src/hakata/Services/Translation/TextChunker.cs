using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hakata.Services;

/// <summary>One piece of a split source text paired with the exact separator that followed it.</summary>
public sealed record TextChunk(string Text, string SeparatorAfter);

/// <summary>Preceding-chunk context passed to the provider when translating a multi-chunk document.</summary>
public sealed record ChunkContext(int Index, int Total, string? PreviousSourceTail, string? PreviousTranslationTail);

/// <summary>
/// Splits long inputs along paragraph, line, sentence, or word boundaries so each request stays within
/// provider limits, and glues translated chunks back together using the original separators.
/// </summary>
public static partial class TextChunker
{
    public const int LongInputThreshold = 20_000;
    /// <summary>Ollama gives a model 4096 tokens by default on a GPU with less than 24 GB, and /v1 requests cannot ask for more.
    /// The instructions, the text and its translation share them; what does not fit is dropped without an error.
    /// Chinese takes the most tokens per character: 2400 characters fit, 3900 do not.</summary>
    public const int LocalLongInputThreshold = 2_500;
    public const int DefaultMaxChunkChars = 12_000;
    public const int ContextTailChars = 400;
    /// <summary>Size of the parts the translation of a longer request is kept in, so that an edit can send one of them.</summary>
    public const int MarkedPieceChars = 1_500;

    /// <summary>Computes a balanced max chunk size for a given <paramref name="threshold"/>.</summary>
    public static int MaxChunkCharsFor(int threshold) =>
        threshold <= 0 ? DefaultMaxChunkChars : Math.Clamp((int)Math.Round(threshold * 0.6), Math.Min(500, threshold), threshold);

    /// <summary>Computes a balanced max chunk size for <paramref name="threshold"/>, scaling predominantly CJK text
    /// proportionally on local endpoints (800 at the default 2500 threshold) so multi-chunk context plus output fits
    /// inside the model's context window while still scaling up when the user raises <c>LocalChunkThreshold</c>.</summary>
    public static int MaxChunkCharsFor(int threshold, string text, bool isLocal)
    {
        var max = MaxChunkCharsFor(threshold);
        if (!isLocal || threshold <= 0 || !IsPredominantlyCjk(text)) return max;
        return Math.Clamp((int)Math.Round(threshold * 0.32), Math.Min(500, max), max);
    }

    /// <summary>True when at least half of non-whitespace characters are CJK ideographs, kana, or Hangul.</summary>
    internal static bool IsPredominantlyCjk(string text)
    {
        var cjk = 0;
        var total = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            total++;
            if (TextDiff.IsCjkChar(c)) cjk++;
        }
        return total > 0 && cjk * 2 >= total;
    }

    // one class, not an alternation: some characters are both whitespace and hidden, and backtracking would explode
    const string BlankLineCharacter = @"[\s" + TextRules.HiddenCharacters + @"-[\r\n]]";

    /// <summary>A line is blank when nothing of it is left to translate: it holds only whitespace (pasted texts have
    /// non-breaking spaces) and characters that are stripped from every translation.</summary>
    [GeneratedRegex(@"\r?\n(?:" + BlankLineCharacter + @"*\r?\n)+")]
    internal static partial Regex ParagraphBreakRegex();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineBreakRegex();


    // A sentence ends with one of these, followed by any marks that close a quote, a bracket or bold text.
    const string CjkSentenceEnders = "。！？";
    internal const string SentenceEnders = ".!?…؟۔।" + CjkSentenceEnders;
    // ']' is apart: inside a regex class it needs a backslash
    const string ClosingMarks = "”’»)」』）】";
    // these also open a quote or bold text, which Chinese writes right behind the previous sentence
    const string AmbiguousMarks = "\"'*_";
    // closing marks and punctuation that Latin and Chinese text share: they say nothing about the script
    const string SharedPunctuation = ".,:;!?…\u2014";
    const string SharedMarks = "”’»)]" + SharedPunctuation + AmbiguousMarks;
    // “ closes a German quote; the closing quotes are only looked for at the end of a line
    const string ClosingQuotes = "“”’»」』\"'";
    const string OpeningQuotes = "“‘«„「『\"'";

    // Latin/Cyrillic sentences are followed by whitespace. Chinese ones need none, but with an ambiguous mark behind
    // them it is not known where the next sentence begins, so there is no border then.
    // What follows is tested first: looking back at every place of a long run of marks would take quadratic time.
    [GeneratedRegex(@"(?=\s)(?<=[" + SentenceEnders + @"][" + ClosingMarks + @"\]" + AmbiguousMarks + @"]*)\s+|" +
        "(?![" + SentenceEnders + ClosingMarks + @"\]" + AmbiguousMarks + "])(?<=[" + CjkSentenceEnders + "][" + ClosingMarks + @"\]]*)")]
    private static partial Regex SentenceBreakRegex();

    // a hyphen, a bullet or a number with its dot or bracket
    [GeneratedRegex(@"^\s*(?:[-*+•‣◦▪●]|\d{1,3}[.)])[ \t]")]
    internal static partial Regex ListItemRegex();

    // list/dialogue markers accepted across target scripts: ASCII dash, typographic dialogue dashes (–, —, ―),
    // bullets, or numbers with . / ) / 、 / ． / ） and any horizontal whitespace (including NBSP and ideographic space);
    // negative lookahead after [、．] avoids matching CJK decimals (3．5キロ) or ranges (3、4日) at line start
    [GeneratedRegex(@"^\s*(?:(?<dash>-)[^\S\r\n]|(?<dialogue>[–—―])[^\S\r\n]|(?<bullet>[*+•‣◦▪●])[^\S\r\n]|(?<num>\d{1,3})(?:[.)][^\S\r\n]|[、．](?!\d)[^\S\r\n]?|）[^\S\r\n]?))")]
    private static partial Regex CanonicalMarkerRegex();

    static string CanonicalizeDigits(string digits)
    {
        Span<char> buf = stackalloc char[digits.Length + 1];
        for (var i = 0; i < digits.Length; i++)
        {
            var d = CharUnicodeInfo.GetDigitValue(digits[i]);
            buf[i] = d >= 0 ? (char)('0' + d) : digits[i];
        }
        buf[digits.Length] = '.';
        return new string(buf);
    }

    /// <summary>Extracts canonicalized list and dialogue markers at line starts. Typographic dialogue dashes
    /// (<c>–</c>, <c>—</c>, <c>―</c>) are tagged optional on both sides so translating between quotation-mark dialogue
    /// and em-dash dialogue is accepted in either direction while ASCII dashes, bullets, and numbered lists stay strict.</summary>
    static List<(string Token, bool Optional)> ExtractMarkers(string text)
    {
        var markers = new List<(string Token, bool Optional)>();
        foreach (var line in text.Split('\n'))
        {
            var m = CanonicalMarkerRegex().Match(line);
            if (!m.Success) continue;
            if (m.Groups["dash"].Success) markers.Add(("-", false));
            else if (m.Groups["dialogue"].Success) markers.Add(("-", true));
            else if (m.Groups["bullet"].Success) markers.Add((m.Groups["bullet"].Value, false));
            else markers.Add((CanonicalizeDigits(m.Groups["num"].Value), false));
        }
        return markers;
    }

    /// <summary>True when <paramref name="translation"/> preserves every required list/ASCII-dash marker of
    /// <paramref name="source"/> in order without inventing extra required markers; typographic dialogue dashes
    /// (<c>–</c>, <c>—</c>, <c>―</c>) are optional on both source and translation sides.</summary>
    internal static bool MarkersMatch(string source, string translation)
    {
        var src = ExtractMarkers(source);
        var dst = ExtractMarkers(translation);

        static void PropagateOptionalDst(bool[] row, List<(string Token, bool Optional)> dstMarkers)
        {
            for (var j = 0; j < dstMarkers.Count; j++)
                if (row[j] && dstMarkers[j].Optional) row[j + 1] = true;
        }

        // dp[j] = whether src[..i] can match dst[..j]
        var dp = new bool[dst.Count + 1];
        dp[0] = true;
        PropagateOptionalDst(dp, dst);
        for (var i = 0; i < src.Count; i++)
        {
            var (token, optional) = src[i];
            var next = new bool[dst.Count + 1];
            for (var j = 0; j <= dst.Count; j++)
            {
                if (!dp[j]) continue;
                if (optional) next[j] = true;
                if (j < dst.Count && dst[j].Token == token) next[j + 1] = true;
            }
            PropagateOptionalDst(next, dst);
            dp = next;
        }
        return dp[dst.Count];
    }

    /// <summary>Splits <paramref name="text"/> at every line break while preserving exact separators.</summary>
    internal static List<TextChunk> SplitLines(string text) => SplitWithSeparators(text, LineBreakRegex());

    static bool EndsWithOneOf(string text, string enders, string marks)
    {
        var rest = text.AsSpan().TrimEnd().TrimEnd(marks);
        return rest.Length > 0 && enders.Contains(rest[^1]);
    }

    static bool IsQuoteBeforeSpeechTag(ReadOnlySpan<char> before, ReadOnlySpan<char> after)
    {
        // at the end of a line “ can only close, elsewhere it also opens a quote
        const string marks = ClosingMarks + "“]" + AmbiguousMarks;
        var trimmed = before.TrimEnd();
        var ended = trimmed.TrimEnd(marks);
        var closing = trimmed[ended.Length..];
        if (!closing.ContainsAny(ClosingQuotes)) return false;
        var next = after.TrimStart();
        return !next.IsEmpty && !OpeningQuotes.Contains(next[0]);
    }

    /// <summary>Whether a new sentence begins on <paramref name="nextLine"/>: <paramref name="line"/> ends one, not with
    /// a dot behind a digit, as dates have, unless a list item follows, and the first letter or digit that follows is no
    /// lowercase letter. A quote can go on in its speech tag, which a model may put in front of it: behind one, only
    /// another quote begins anew.</summary>
    static bool BeginsNewSentence(string line, string nextLine)
    {
        // at the end of a line “ can only close, elsewhere it also opens a quote
        const string marks = ClosingMarks + "“]" + AmbiguousMarks;
        if (!EndsWithOneOf(line, SentenceEnders, marks)) return false;

        var ended = line.AsSpan().TrimEnd().TrimEnd(marks);
        if (ended is [.., var digit, '.'] && char.IsDigit(digit) && !ListItemRegex().IsMatch(nextLine)) return false;
        if (IsQuoteBeforeSpeechTag(line, nextLine)) return false;
        return !Rune.IsLower(nextLine.EnumerateRunes().FirstOrDefault(Rune.IsLetterOrDigit));
    }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex WordBreakRegex();

    /// <summary>
    /// Splits <paramref name="text"/> into chunks of at most <paramref name="maxChunkChars"/> characters,
    /// preferring paragraph boundaries, then lines that begin a sentence or a list item, sentences, any line break,
    /// words, and finally hard character splits.
    /// Concatenating <c>chunk.Text + chunk.SeparatorAfter</c> reconstructs <paramref name="text"/>.
    /// </summary>
    public static IReadOnlyList<TextChunk> Split(string text, int maxChunkChars = DefaultMaxChunkChars) =>
        Split(text, maxChunkChars, lead: "");

    /// <param name="lead">What stands in front of <paramref name="text"/> on its first line: the text can be the rest of
    /// one that was cut inside a line, and whether a line is a list item or ends a sentence is read from all of it.
    /// </param>
    static IReadOnlyList<TextChunk> Split(string text, int maxChunkChars, string lead)
    {
        if (maxChunkChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChunkChars));
        if (string.IsNullOrEmpty(text)) return [];
        if (text.Length <= maxChunkChars) return [new TextChunk(text, "")];

        var units = new List<TextChunk>();
        CollectUnits(text, lead, maxChunkChars, maxChunkChars, maxChunkChars, level: 0, units);
        return Pack(units, maxChunkChars);
    }

    /// <summary>Like <see cref="Split"/>, but cuts only at a blank line or at a line break that begins a sentence or a
    /// list item. What has no such place stays together, also when it is longer than <paramref name="maxChunkChars"/>.
    /// </summary>
    public static IReadOnlyList<TextChunk> SplitAtLines(string text, int maxChunkChars, string lead = "")
    {
        var units = new List<TextChunk>();
        CollectUnits(text, lead, maxChunkChars, maxSentenceChars: int.MaxValue, maxChars: int.MaxValue, level: 0, units);
        return Pack(units, maxChunkChars);
    }

    /// <summary>Like <see cref="SplitAtLines"/>, doubling the unit budget until at most <paramref name="maxUnits"/>
    /// units remain by joining short neighbours.</summary>
    public static IReadOnlyList<TextChunk> SplitAtLinesAtMost(string text, int maxUnits, string lead = "")
    {
        if (maxUnits < 1) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        for (var maxUnitChars = 1; ; maxUnitChars = maxUnitChars > text.Length / 2 ? text.Length : maxUnitChars * 2)
        {
            var units = SplitAtLines(text, maxUnitChars, lead);
            if (units.Count <= maxUnits || maxUnitChars >= text.Length) return units;
        }
    }

    /// <summary>What stands in front of the chunk <paramref name="index"/> on its first line.</summary>
    public static string LeadOf(IReadOnlyList<TextChunk> chunks, int index)
    {
        var lead = "";
        for (var i = index - 1; i >= 0; i--)
        {
            var before = chunks[i].Text + chunks[i].SeparatorAfter;
            var lineStart = before.LastIndexOf('\n') + 1;
            lead = before[lineStart..] + lead;
            if (lineStart > 0) break;
        }
        return lead;
    }

    /// <summary>A model orders the words of a sentence in its own way across the lines it is wrapped on, so a line break
    /// inside a sentence is no border: what stands on its two sides is one unit.</summary>
    static List<TextChunk> SplitBetweenSentences(string text, string lead)
    {
        var units = SplitWithSeparators(text, LineBreakRegex());
        var result = new List<TextChunk>();
        var start = 0;
        var position = 0;
        for (var i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            var line = i == 0 ? lead + unit.Text : unit.Text;
            var end = position + unit.Text.Length;
            position = end + unit.SeparatorAfter.Length;
            var isBorder = i == units.Count - 1
                || unit.SeparatorAfter.AsSpan().Count('\n') > 1 // a blank line
                || BeginsNewSentence(line, units[i + 1].Text)
                || ListItemRegex().IsMatch(line) && ListItemRegex().IsMatch(units[i + 1].Text);
            if (!isBorder) continue;

            result.Add(new TextChunk(text[start..end], unit.SeparatorAfter));
            start = position;
        }
        return result;
    }

    static List<TextChunk> Pack(List<TextChunk> units, int maxChunkChars)
    {
        var result = new List<TextChunk>();
        var current = new StringBuilder();
        var pendingSep = "";
        var hasCurrent = false;

        foreach (var unit in units)
        {
            if (!hasCurrent)
            {
                current.Append(unit.Text);
                pendingSep = unit.SeparatorAfter;
                hasCurrent = true;
            }
            else if (current.Length + pendingSep.Length + unit.Text.Length <= maxChunkChars)
            {
                current.Append(pendingSep);
                current.Append(unit.Text);
                pendingSep = unit.SeparatorAfter;
            }
            else
            {
                result.Add(new TextChunk(current.ToString(), pendingSep));
                current.Clear();
                current.Append(unit.Text);
                pendingSep = unit.SeparatorAfter;
            }
        }

        if (hasCurrent)
            result.Add(new TextChunk(current.ToString(), pendingSep));

        return result;
    }

    /// <summary>
    /// Splits around <paramref name="finishedTexts"/>, the sources of already translated parts. Each one the text still
    /// holds between two ends of sentences or lines stays a chunk of its own, used once. What lies between them is split
    /// as usual: a chunk that was cut inside a sentence is not looked for, the same split makes it again.
    /// </summary>
    public static IReadOnlyList<TextChunk> SplitAround(string text, int maxChunkChars, IReadOnlyList<string> finishedTexts)
    {
        var units = new List<TextChunk>();
        // no border inside a sentence: the same few words there are not the same part
        CollectUnits(text, lead: "", maxBlockChars: 0, maxSentenceChars: maxChunkChars, maxChars: int.MaxValue,
            level: 0, units);
        var unusedTexts = finishedTexts.Where(finished => finished.Length > 0).ToList();

        var result = new List<TextChunk>();
        var unitStart = 0;
        var gapStart = 0;
        var gapEnd = 0; // behind the last unit of the gap, before its separator
        for (var i = 0; i < units.Count; i++)
        {
            if (TakeFinishedText(text, unitStart, units, i, unusedTexts, out var lastCovered) is { } finishedText)
            {
                AddGap(separator: text[gapEnd..unitStart]);
                var separator = units[lastCovered].SeparatorAfter;
                result.Add(new TextChunk(finishedText, separator));
                unitStart += finishedText.Length + separator.Length;
                gapStart = gapEnd = unitStart;
                i = lastCovered;
                continue;
            }

            gapEnd = unitStart + units[i].Text.Length;
            unitStart = gapEnd + units[i].SeparatorAfter.Length;
        }
        AddGap(separator: text[gapEnd..]);
        return result;

        void AddGap(string separator)
        {
            if (gapEnd == gapStart) return;
            var lineStart = gapStart == 0 ? 0 : text.LastIndexOf('\n', gapStart - 1) + 1;
            result.AddRange(Split(text[gapStart..gapEnd], maxChunkChars, lead: text[lineStart..gapStart]));
            result[^1] = result[^1] with { SeparatorAfter = result[^1].SeparatorAfter + separator };
        }
    }

    /// <summary>Collects the atomic match units for <see cref="SplitAroundInOrder"/> and <see cref="MatchedCharsInOrder"/>:
    /// paragraphs, sentence/list lines, sentences, and (when a block still exceeds <paramref name="maxChunkChars"/>)
    /// line/word/character units matching <see cref="Split"/>.</summary>
    internal static List<TextChunk> CollectMatchUnits(string text, int maxChunkChars)
    {
        if (maxChunkChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChunkChars));
        var units = new List<TextChunk>();
        if (string.IsNullOrEmpty(text)) return units;
        CollectUnits(text, lead: "", maxBlockChars: 0, maxSentenceChars: maxChunkChars, maxChars: maxChunkChars,
            level: 0, units);
        return units;
    }

    /// <summary>Packs adjacent <paramref name="units"/> with their original separators until at most <paramref name="maxUnits"/>
    /// remain, preserving unit boundaries for span matching.</summary>
    internal static List<TextChunk> PackUnitsAtMost(List<TextChunk> units, int maxUnits)
    {
        if (maxUnits < 1) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        if (units.Count <= maxUnits) return units;
        var totalChars = 0;
        foreach (var u in units) totalChars += u.Text.Length + u.SeparatorAfter.Length;
        var startBudget = Math.Max(1, totalChars / maxUnits);
        for (var budget = startBudget; ; budget = budget > totalChars / 2 ? totalChars : budget * 2)
        {
            var packed = Pack(units, budget);
            if (packed.Count <= maxUnits || budget >= totalChars) return packed;
        }
    }

    /// <summary>Matches <paramref name="previousParts"/> in strictly increasing order to non-overlapping unit spans of
    /// <paramref name="text"/>, maximizing total matched source characters, and splits the unmatched gaps with
    /// <see cref="Split"/>. Empty and blank parts are ignored.</summary>
    /// <returns>The resulting chunks and, for each chunk, the matched index into <paramref name="previousParts"/> or null.</returns>
    public static (IReadOnlyList<TextChunk> Chunks, int?[] MatchedParts) SplitAroundInOrder(
        string text, int maxChunkChars, IReadOnlyList<string> previousParts)
    {
        var units = CollectMatchUnits(text, maxChunkChars);

        var activeOld = new List<(int OldIndex, string Text)>(previousParts.Count);
        for (var i = 0; i < previousParts.Count; i++)
        {
            if (previousParts[i].Length > 0 && !TextRules.HasNothingToTranslate(previousParts[i]))
                activeOld.Add((i, previousParts[i]));
        }

        var matches = MatchSpansInOrder(text, units, activeOld);
        var chunks = new List<TextChunk>();
        var matchedParts = new List<int?>();

        var unitStarts = new int[units.Count];
        var pos = 0;
        for (var i = 0; i < units.Count; i++)
        {
            unitStarts[i] = pos;
            pos += units[i].Text.Length + units[i].SeparatorAfter.Length;
        }

        var gapStart = 0;
        var gapEnd = 0;
        var nextUnit = 0;
        foreach (var (oldIndex, startUnit, endUnit) in matches)
        {
            while (nextUnit < startUnit)
            {
                gapEnd = unitStarts[nextUnit] + units[nextUnit].Text.Length;
                nextUnit++;
            }
            var spanStart = unitStarts[startUnit];
            AddGap(separator: text[gapEnd..spanStart]);
            chunks.Add(new TextChunk(previousParts[oldIndex], units[endUnit].SeparatorAfter));
            matchedParts.Add(oldIndex);
            gapStart = gapEnd = spanStart + previousParts[oldIndex].Length + units[endUnit].SeparatorAfter.Length;
            nextUnit = endUnit + 1;
        }
        while (nextUnit < units.Count)
        {
            gapEnd = unitStarts[nextUnit] + units[nextUnit].Text.Length;
            nextUnit++;
        }
        AddGap(separator: text[gapEnd..]);

        return (chunks, [.. matchedParts]);

        void AddGap(string separator)
        {
            if (gapEnd == gapStart) return;
            var lineStart = gapStart == 0 ? 0 : text.LastIndexOf('\n', gapStart - 1) + 1;
            var gapChunks = Split(text[gapStart..gapEnd], maxChunkChars, lead: text[lineStart..gapStart]);
            foreach (var gapChunk in gapChunks)
            {
                chunks.Add(gapChunk);
                matchedParts.Add(null);
            }
            chunks[^1] = chunks[^1] with { SeparatorAfter = chunks[^1].SeparatorAfter + separator };
        }
    }

    /// <summary>Total non-blank source characters of <paramref name="previousParts"/> matched in order inside
    /// <paramref name="text"/>.</summary>
    public static int MatchedCharsInOrder(string text, int maxChunkChars, IReadOnlyList<string> previousParts) =>
        MatchedCharsInOrder(text, CollectMatchUnits(text, maxChunkChars), previousParts);

    /// <summary>Total non-blank source characters of <paramref name="previousParts"/> matched in order against
    /// pre-collected <paramref name="units"/> of <paramref name="text"/> without splitting unmatched gaps.</summary>
    internal static int MatchedCharsInOrder(string text, List<TextChunk> units, IReadOnlyList<string> previousParts)
    {
        if (units.Count == 0 || previousParts.Count == 0) return 0;
        var activeOld = new List<(int OldIndex, string Text)>(previousParts.Count);
        for (var i = 0; i < previousParts.Count; i++)
        {
            if (previousParts[i].Length > 0 && !TextRules.HasNothingToTranslate(previousParts[i]))
                activeOld.Add((i, previousParts[i]));
        }
        var matches = MatchSpansInOrder(text, units, activeOld);
        var total = 0;
        foreach (var (oldIndex, _, _) in matches)
            total += previousParts[oldIndex].Length;
        return total;
    }

    /// <summary>Optimal strictly-increasing assignment of <paramref name="activeOld"/> items to non-overlapping unit spans
    /// of <paramref name="units"/>, maximizing total matched character length.</summary>
    static List<(int OldIndex, int StartUnit, int EndUnit)> MatchSpansInOrder(
        string text, List<TextChunk> units, List<(int OldIndex, string Text)> activeOld)
    {
        if (units.Count == 0 || activeOld.Count == 0) return [];

        var unitStarts = new int[units.Count];
        var unitEnds = new int[units.Count];
        var pos = 0;
        for (var i = 0; i < units.Count; i++)
        {
            unitStarts[i] = pos;
            unitEnds[i] = pos + units[i].Text.Length;
            pos = unitEnds[i] + units[i].SeparatorAfter.Length;
        }

        // fast path only when the entire sequence matches 1-to-1 (greedy prefix/suffix trimming could block a longer multi-unit span)
        if (activeOld.Count == units.Count)
        {
            var allEqual = true;
            for (var i = 0; i < units.Count; i++)
            {
                if (activeOld[i].Text != units[i].Text)
                {
                    allEqual = false;
                    break;
                }
            }
            if (allEqual)
                return [.. Enumerable.Range(0, units.Count).Select(i => (activeOld[i].OldIndex, i, i))];
        }

        var unitByStart = new Dictionary<int, int>(units.Count);
        var unitByEnd = new Dictionary<int, int>(units.Count);
        for (var u = 0; u < units.Count; u++)
        {
            unitByStart[unitStarts[u]] = u;
            unitByEnd[unitEnds[u]] = u;
        }

        // prefix-max arrays storing the best (Weight, NodeIndex) ending strictly before unit index [0..units.Count]
        var prefixWeight = new int[units.Count + 1];
        var prefixNode = new int[units.Count + 1];
        Array.Fill(prefixNode, -1);

        var nodes = new List<(int OldIndex, int StartUnit, int EndUnit, int PrevNode)>();
        var bestWeight = 0;
        var bestNode = -1;

        const int MaxSpansPerPart = 64;
        var candidateSpans = new List<(int StartUnit, int EndUnit)>();
        var pendingUpdates = new List<(int EndIndex, int Weight, int NodeIndex)>();

        for (var k = 0; k < activeOld.Count; k++)
        {
            var (oldIndex, partText) = activeOld[k];
            if (partText.Length > unitEnds[^1] - unitStarts[0]) continue;

            candidateSpans.Clear();
            var searchFrom = unitStarts[0];
            var maxSearchLen = unitEnds[^1] - searchFrom;
            while (maxSearchLen >= partText.Length)
            {
                var at = text.IndexOf(partText, searchFrom, maxSearchLen, StringComparison.Ordinal);
                if (at < 0) break;
                if (unitByStart.TryGetValue(at, out var s) &&
                    unitByEnd.TryGetValue(at + partText.Length, out var e) &&
                    s <= e)
                {
                    candidateSpans.Add((s, e));
                }
                searchFrom = at + 1;
                maxSearchLen = unitEnds[^1] - searchFrom;
            }
            if (candidateSpans.Count == 0) continue;

            if (candidateSpans.Count > MaxSpansPerPart)
            {
                var target = (int)((long)k * units.Count / Math.Max(1, activeOld.Count));
                candidateSpans.Sort((a, b) => Math.Abs(a.StartUnit - target).CompareTo(Math.Abs(b.StartUnit - target)));
                candidateSpans.RemoveRange(MaxSpansPerPart, candidateSpans.Count - MaxSpansPerPart);
            }

            // query all spans before updating the arrays so one old part can match at most once
            pendingUpdates.Clear();
            foreach (var (s, e) in candidateSpans)
            {
                var weight = prefixWeight[s] + partText.Length;
                var nodeIndex = nodes.Count;
                nodes.Add((oldIndex, s, e, prefixNode[s]));
                pendingUpdates.Add((e + 1, weight, nodeIndex));
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    bestNode = nodeIndex;
                }
            }

            foreach (var (endIndex, weight, nodeIndex) in pendingUpdates)
            {
                for (var idx = endIndex; idx <= units.Count && weight > prefixWeight[idx]; idx++)
                {
                    prefixWeight[idx] = weight;
                    prefixNode[idx] = nodeIndex;
                }
            }
        }

        var result = new List<(int OldIndex, int StartUnit, int EndUnit)>();
        for (var cur = bestNode; cur >= 0; cur = nodes[cur].PrevNode)
        {
            var n = nodes[cur];
            result.Add((n.OldIndex, n.StartUnit, n.EndUnit));
        }
        result.Reverse();

        return result;
    }

    /// <summary>
    /// Finds the first of <paramref name="unusedTexts"/> that starts with the unit <paramref name="firstUnit"/>
    /// and ends where that or a later unit ends. The found text is removed from the list.
    /// </summary>
    static string? TakeFinishedText(string text, int unitStart, List<TextChunk> units, int firstUnit,
        List<string> unusedTexts, out int lastUnit)
    {
        for (var candidate = 0; candidate < unusedTexts.Count; candidate++)
        {
            var finished = unusedTexts[candidate];
            if (string.CompareOrdinal(text, unitStart, finished, 0, finished.Length) != 0) continue;

            var finishedEnd = unitStart + finished.Length;
            var position = unitStart;
            for (lastUnit = firstUnit; lastUnit < units.Count; lastUnit++)
            {
                var unitEnd = position + units[lastUnit].Text.Length;
                if (unitEnd > finishedEnd) break;
                if (unitEnd == finishedEnd)
                {
                    unusedTexts.RemoveAt(candidate);
                    return finished;
                }
                position = unitEnd + units[lastUnit].SeparatorAfter.Length;
            }
        }

        lastUnit = firstUnit;
        return null;
    }

    /// <summary>Cuts into paragraphs and then at the lines that begin a sentence or a list item while longer than
    /// <paramref name="maxBlockChars"/>, at the ends of sentences while longer than <paramref name="maxSentenceChars"/>,
    /// and further only while longer than <paramref name="maxChars"/>.</summary>
    static void CollectUnits(string text, string lead, int maxBlockChars, int maxSentenceChars, int maxChars, int level,
        List<TextChunk> output)
    {
        var maxChunkChars = level < 2 ? maxBlockChars : level == 2 ? maxSentenceChars : maxChars;
        if (text.Length <= maxChunkChars)
        {
            output.Add(new TextChunk(text, ""));
            return;
        }

        if (level > 4)
        {
            // Hard split when a single unbroken token exceeds maxChunkChars, never splitting a surrogate pair.
            for (var i = 0; i < text.Length;)
            {
                var len = Math.Min(maxChunkChars, text.Length - i);
                if (len > 1 && i + len < text.Length &&
                    char.IsHighSurrogate(text[i + len - 1]) && char.IsLowSurrogate(text[i + len]))
                    len--;
                output.Add(new TextChunk(text.Substring(i, len), ""));
                i += len;
            }
            return;
        }

        var segments = level switch
        {
            0 => SplitWithSeparators(text, ParagraphBreakRegex()),
            1 => SplitBetweenSentences(text, lead),
            2 => SplitWithSeparators(text, SentenceBreakRegex(),
                static (s, m) => !m.Value.Contains('\n') || !IsQuoteBeforeSpeechTag(s.AsSpan(0, m.Index), s.AsSpan(m.Index + m.Length))),
            3 => SplitWithSeparators(text, LineBreakRegex()),
            _ => SplitWithSeparators(text, WordBreakRegex()),
        };
        // a single segment with a separator behind it has been cut: the line break at the end of a text
        if (segments is [] or [{ SeparatorAfter: "" }])
        {
            CollectUnits(text, lead, maxBlockChars, maxSentenceChars, maxChars, level + 1, output);
            return;
        }

        for (var index = 0; index < segments.Count; index++)
        {
            var seg = segments[index];
            if (seg.Text.Length <= maxChunkChars)
            {
                output.Add(seg);
                continue;
            }

            var sub = new List<TextChunk>();
            // only the first segment begins where the text does, behind the same lead
            CollectUnits(seg.Text, index == 0 ? lead : "", maxBlockChars, maxSentenceChars, maxChars, level + 1, sub);
            if (sub.Count > 0)
            {
                for (var i = 0; i < sub.Count - 1; i++)
                    output.Add(sub[i]);
                var last = sub[^1];
                output.Add(last with { SeparatorAfter = last.SeparatorAfter + seg.SeparatorAfter });
            }
        }
    }

    static List<TextChunk> SplitWithSeparators(string text, Regex regex, Func<string, Match, bool>? isBorder = null)
    {
        var list = new List<TextChunk>();
        var pos = 0;
        foreach (Match match in regex.Matches(text))
        {
            // whitespace in front of the first unit stays in its text: a unit without text is lost when parts are joined
            if (match.Index == 0) continue;
            if (isBorder is not null && !isBorder(text, match)) continue;
            var seg = text[pos..match.Index];
            // spaces at the end of a line belong to the separator, so that a part has the same text at any border
            var words = seg.TrimEnd();
            if (words.Length > 0 || list.Count > 0) seg = words;
            var sep = text[(pos + seg.Length)..(match.Index + match.Length)];
            if (seg.Length > 0)
                list.Add(new TextChunk(seg, sep));
            else
                list[^1] = list[^1] with { SeparatorAfter = list[^1].SeparatorAfter + sep };
            pos = match.Index + match.Length;
        }

        if (pos < text.Length)
            list.Add(new TextChunk(text[pos..], ""));

        return list;
    }

    /// <summary>Appends a translated chunk onto <paramref name="target"/> using the separator that followed the previous chunk.
    /// Returns where the chunk begins in <paramref name="target"/> and how long the separator written before it is.
    /// Whitespace a model puts around an answer is dropped, but a chunk whose <paramref name="source"/> is indented keeps
    /// the indentation of its translation.</summary>
    public static (int Start, int SeparatorLength) AppendChunk(StringBuilder target, string translatedChunk,
        string separatorBefore, string sourceBefore, string source)
    {
        // an empty target can still be followed by a separator: a blank line before the first translated chunk
        if (target.Length == 0 && separatorBefore.Length == 0)
        {
            target.Append(translatedChunk);
            return (0, 0);
        }

        var separator = TargetSeparator(target, translatedChunk, separatorBefore, sourceBefore, source);
        // a blank line of the source can hold hidden characters, which no translation may have
        if (separator is not null) separator = TextRules.StripHidden(separator);
        string appended;
        if (separator is not null)
        {
            TrimEndWhitespace(target);
            target.Append(separator);
            var leading = translatedChunk.Length - translatedChunk.AsSpan().TrimStart().Length;
            appended = source.Length > 0 && char.IsWhiteSpace(source[0])
                ? translatedChunk[(translatedChunk.AsSpan(0, leading).LastIndexOf('\n') + 1)..] // only blank lines go
                : translatedChunk[leading..];
        }
        else
        {
            TrimEndNewlines(target);
            appended = translatedChunk.TrimStart('\r', '\n');
        }
        target.Append(appended);
        return (target.Length - appended.Length, separator?.Length ?? 0);
    }

    /// <summary>The source's separator, except inside a line: there the translation's language decides about the space,
    /// as Chinese and Japanese put none behind their sentences or words. Null when the cut is inside a word, which nothing
    /// may separate.</summary>
    static string? TargetSeparator(StringBuilder target, string translatedChunk, string separatorBefore,
        string sourceBefore, string source)
    {
        if (separatorBefore.AsSpan().ContainsAny('\r', '\n')) return separatorBefore;
        // without a separator the line was cut in Chinese or Japanese text or in the middle of a word
        // (a cut inside a word can follow a Latin full stop, as in an address)
        Rune.DecodeLastFromUtf16(sourceBefore.AsSpan().TrimEnd(SharedMarks), out var ended, out _);
        Rune.DecodeFromUtf16(source, out var begun, out _);
        if (separatorBefore.Length == 0 &&
            !TextRules.IsWrittenWithoutSpaces(ended) && !TextRules.IsWrittenWithoutSpaces(begun)) return null;

        var end = target.Length;
        var isAfterSharedPunctuation = false;
        while (end > 0 && (char.IsWhiteSpace(target[end - 1]) || SharedMarks.Contains(target[end - 1])))
            isAfterSharedPunctuation |= SharedPunctuation.Contains(target[--end]);
        var next = translatedChunk.AsSpan().TrimStart();
        if (end == 0 || next.IsEmpty) return separatorBefore;

        // two characters, so that a surrogate pair is read whole
        Span<char> last = stackalloc char[Math.Min(2, end)];
        for (var i = 0; i < last.Length; i++) last[i] = target[end - last.Length + i];
        Rune.DecodeLastFromUtf16(last, out var before, out _);

        // Chinese can put a Latin mark behind its sentence, but Latin text can also end one behind a Chinese word:
        // there the next word tells which of the two goes on
        Rune.DecodeFromUtf16(next.TrimStart(SharedMarks + "“‘«„(["), out var following, out _);
        if (TextRules.IsWrittenWithoutSpaces(before) &&
            (!isAfterSharedPunctuation || TextRules.IsWrittenWithoutSpaces(following))) return "";
        return separatorBefore.Length > 0 ? separatorBefore : " ";
    }

    /// <summary>Joins all translated chunks using the separators from <paramref name="sourceChunks"/>.</summary>
    public static string Join(IReadOnlyList<string> translatedChunks, IReadOnlyList<TextChunk> sourceChunks)
    {
        if (translatedChunks.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < translatedChunks.Count; i++)
        {
            var sep = i > 0 && i - 1 < sourceChunks.Count ? sourceChunks[i - 1].SeparatorAfter : "";
            var before = i > 0 && i - 1 < sourceChunks.Count ? sourceChunks[i - 1].Text : "";
            AppendChunk(sb, translatedChunks[i], sep, before, i < sourceChunks.Count ? sourceChunks[i].Text : "");
        }
        return sb.ToString();
    }

    /// <summary>Formats the in-progress glued preview while chunk <paramref name="chunkIndex"/> is streaming.</summary>
    public static string FormatProgress(string completedPrefix, string currentChunkText, string separatorBefore,
        string sourceBefore, string source)
    {
        var sb = new StringBuilder(completedPrefix);
        AppendChunk(sb, currentChunkText, separatorBefore, sourceBefore, source);
        return sb.ToString();
    }

    /// <summary>Returns up to <paramref name="maxChars"/> from the end of <paramref name="text"/>, aligned to a word boundary when possible.</summary>
    public static string Tail(string text, int maxChars = ContextTailChars)
    {
        var cut = TailStart(text, maxChars);
        return cut == 0 ? text : text[cut..];
    }

    /// <summary>Returns the character offset in <paramref name="text"/> where <see cref="Tail"/> begins.</summary>
    internal static int TailStart(string text, int maxChars = ContextTailChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return 0;
        var start = text.Length - maxChars;
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
            start++;
        var limit = Math.Min(text.Length, start + maxChars / 2);
        var cut = start;
        for (var i = start; i < limit; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                cut = i + 1;
                break;
            }
        }
        while (cut < text.Length && char.IsWhiteSpace(text[cut]))
            cut++;
        return cut;
    }

    static void TrimEndWhitespace(StringBuilder sb)
    {
        while (sb.Length > 0 && char.IsWhiteSpace(sb[^1]))
            sb.Length--;
    }

    static void TrimEndNewlines(StringBuilder sb)
    {
        while (sb.Length > 0 && (sb[^1] == '\r' || sb[^1] == '\n'))
            sb.Length--;
    }
}
