using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hakata.Services;

/// <summary>A line with a random code before every unit of a request's text, so that the one answer can be cut into
/// parts. A model counts numbers on by itself and would hide that it moved them; a random code it can only copy.
/// </summary>
sealed partial class PartMarks
{
    // no i, l, o, 0, 1: they are taken for one another
    const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    readonly IReadOnlyList<TextChunk> units;
    readonly string[] codes;
    readonly Dictionary<string, int> unitsByCode;
    /// <summary>What the text itself has in double brackets that looks like a code.</summary>
    readonly HashSet<string> codesOfText;
    readonly bool textHasBrackets;

    PartMarks(string text, IReadOnlyList<TextChunk> units, string[] codes)
    {
        this.units = units;
        this.codes = codes;
        unitsByCode = Enumerable.Range(0, codes.Length).ToDictionary(i => codes[i], StringComparer.OrdinalIgnoreCase);
        codesOfText = CodeRegex().Matches(text).Select(CodeOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        textHasBrackets = text.Contains("[[", StringComparison.Ordinal);

        var marked = new StringBuilder();
        for (var i = 0; i < units.Count; i++)
        {
            if (i > 0) marked.Append(units[i - 1].SeparatorAfter);
            marked.Append(Mark(codes[i])).Append('\n').Append(units[i].Text);
        }
        Text = marked.Append(units[^1].SeparatorAfter).ToString();
    }

    /// <summary>What the request carries: the units with a code line before each.</summary>
    public string Text { get; }

    /// <summary>The units that each code line marks.</summary>
    internal IReadOnlyList<TextChunk> Units => units;

    /// <summary>The code line the instructions show.</summary>
    public string Example => Mark(codes[0]);

    static string Mark(string code) => $"[[{code}]]";

    static string CodeOf(Match match) => match.Groups["code"].Value;

    // models add spaces inside the brackets and change the case. A mistyped code can have any letter or digit.
    // "lead" matches at the start of a line only, "trail" takes the line break behind the code
    [GeneratedRegex(@"(?<lead>(?<![^\n])[^\S\n]*)?\[\[[^\S\r\n]*(?<code>[a-z0-9]{3})[^\S\r\n]*\]\](?<trail>[^\S\n]*\n)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();

    /// <summary>Every code of three characters. The third is a checksum: (a + 2b + 3c) % 31 is 0, so that a wrong
    /// character, or two exchanged ones, never make another code.</summary>
    static IEnumerable<string> AllCodes() =>
        from a in Enumerable.Range(0, Alphabet.Length)
        from b in Enumerable.Range(0, Alphabet.Length)
        // 3 * 10 is -1 modulo 31
        select $"{Alphabet[a]}{Alphabet[b]}{Alphabet[(a + 2 * b) * 10 % Alphabet.Length]}";

    /// <summary>Null when the text cannot be more than one part. Code lines stand at line breaks only. The text is a chunk,
    /// and <paramref name="lead"/> what stands in front of it on its first line.</summary>
    public static PartMarks? For(string text, string lead = "")
    {
        if (TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars, lead).Count < 2) return null;

        var codes = AllCodes().Where(code => !text.Contains(code, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (codes.Length < 2) return null;
        Random.Shared.Shuffle(codes);

        // a unit is what has no border inside; when there are more of them than codes, short neighbours are joined
        for (var maxUnitChars = 1; ; maxUnitChars *= 2)
        {
            var units = TextChunker.SplitAtLines(text, maxUnitChars, lead);
            if (units.Count > codes.Length) continue;

            return new PartMarks(text, units, codes[..units.Count]);
        }
    }

    /// <summary>The answer so far as the user sees it: as the model wrote it, without the code lines.</summary>
    public string Show(string answer) => WithoutCodes(WithoutUnfinishedMark(answer, mayGoOn: true));

    /// <summary>Removes our codes, also from the middle of a line. An unknown one is a code the model got wrong, unless
    /// the text has brackets of its own: then it can be a translation of those, and no phrase may get lost.</summary>
    string WithoutCodes(string answer) => CodeRegex().Replace(answer, match =>
        !unitsByCode.ContainsKey(CodeOf(match)) && textHasBrackets ? match.Value
        // a code on a line of its own goes with its line break; behind text, that break separates the lines
        : match.Groups["lead"].Success ? ""
        : match.Groups["trail"].Value);

    /// <summary>The answer cut at the codes that can be trusted: the source of every part, its translation and what the
    /// answer has between it and the next one. What lies around any other code is one part.</summary>
    public List<(TextChunk Piece, string Translation, string Gap)> Cut(string answer, bool isCut = false)
    {
        answer = WithoutUnfinishedMark(answer, mayGoOn: isCut);
        var matches = CodeRegex().Matches(answer);
        var marks = matches.Where(match => unitsByCode.ContainsKey(CodeOf(match)))
            .Select(match => (Unit: unitsByCode[CodeOf(match)], Match: match)).ToList();
        var unknown = matches.Where(match => !unitsByCode.ContainsKey(CodeOf(match)) && !codesOfText.Contains(CodeOf(match)))
            .Select(match => match.Index).ToList();

        // the lowest unit of the codes from each place of the answer on
        var lowestFrom = new int[marks.Count + 1];
        lowestFrom[marks.Count] = units.Count;
        for (var i = marks.Count - 1; i >= 0; i--) lowestFrom[i] = Math.Min(lowestFrom[i + 1], marks[i].Unit);

        var linesBefore = new int[units.Count + 1];
        for (var i = 0; i < units.Count; i++)
            linesBefore[i + 1] = linesBefore[i] + LinesToTranslate(units[i].Text);
        var total = LinesToTranslate(WithoutCodes(answer));

        var cut = new List<(TextChunk Piece, string Translation, string Gap)>();
        var first = 0; // the first unit of the part
        var start = 0; // where its translation begins in the answer
        var lines = 0; // the lines to translate in front of the place "read"
        var read = 0;
        var highest = -1; // the highest unit of the codes in front
        for (var i = 0; i < marks.Count; i++)
        {
            var (unit, match) = marks[i];
            // only lower units in front and higher ones behind: the code stands once, and no unit has crossed it
            var isInOrder = highest < unit && lowestFrom[i + 1] > unit;
            highest = Math.Max(highest, unit);
            if (unit == 0 || !isInOrder || !StandsAlone(answer, match)) continue;

            lines += LinesToTranslate(WithoutCodes(answer[read..match.Index]));
            read = match.Index;
            // the model keeps the lines, so another number of them on a side means the code or a line has moved
            if (lines != linesBefore[unit] || total - lines != linesBefore[^1] - linesBefore[unit]) continue;

            // what stands between this code and its neighbours in the answer translates the units between them
            var (previous, previousEnd) = i > 0 ? (marks[i - 1].Unit, marks[i - 1].Match.Index + marks[i - 1].Match.Length) : (0, 0);
            var (next, nextStart) = i + 1 < marks.Count ? (marks[i + 1].Unit, marks[i + 1].Match.Index) : (units.Count, answer.Length);
            if (unknown.Exists(at => at >= previousEnd && at < nextStart)) continue;
            if (!IsTranslationOf(answer[previousEnd..match.Index], previous, unit) ||
                !IsTranslationOf(answer[(match.Index + match.Length)..nextStart], unit, next)) continue;

            Add(unit, match.Index);
            start = match.Index;
        }
        Add(units.Count, answer.Length);
        return cut;

        void Add(int end, int answerEnd)
        {
            var segment = WithoutCodes(answer[start..answerEnd]);
            if (cut.Count > 0)
            {
                var lead = LeadingBlankLines(segment);
                if (lead > 0)
                {
                    cut[^1] = cut[^1] with { Gap = cut[^1].Gap + segment[..lead] };
                    segment = segment[lead..];
                }
            }
            var translation = end == units.Count ? segment : segment.TrimEnd();
            cut.Add((new TextChunk(SourceOf(first, end), units[end - 1].SeparatorAfter), translation, segment[translation.Length..]));
            first = end;
        }
    }

    /// <summary>Length of any blank lines (lines containing only whitespace up to their line break) at the start of
    /// <paramref name="text"/>, keeping the indentation of the first non-blank line.</summary>
    internal static int LeadingBlankLines(string text)
    {
        var cut = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n') cut = i + 1;
            else if (!char.IsWhiteSpace(c)) break;
        }
        return cut;
    }

    string SourceOf(int first, int end)
    {
        var source = new StringBuilder(units[first].Text);
        for (var i = first + 1; i < end; i++)
            source.Append(units[i - 1].SeparatorAfter).Append(units[i].Text);
        return source.ToString();
    }

    /// <summary>Whether a segment of the answer can translate the units from <paramref name="first"/> to before
    /// <paramref name="end"/>: it has their list markers, and it is not empty while they have words.</summary>
    bool IsTranslationOf(string segment, int first, int end)
    {
        var source = SourceOf(first, end);
        var translation = WithoutCodes(segment);
        return ListMarkers(source).SequenceEqual(ListMarkers(translation)) &&
            (LinesToTranslate(source) == 0 || LinesToTranslate(translation) > 0);
    }

    static IEnumerable<string> ListMarkers(string text) => text.Split('\n')
        .Select(line => TextChunker.ListItemRegex().Match(line).Value.Trim())
        .Where(marker => marker.Length > 0);

    static int LinesToTranslate(string text) => text.Split('\n').Count(line => !TextRules.HasNothingToTranslate(line));

    static bool StandsAlone(string answer, Match mark) =>
        mark.Groups["lead"].Success &&
        (mark.Groups["trail"].Success || answer.AsSpan(mark.Index + mark.Length).IsWhiteSpace());

    /// <summary>Drops a code that is only half there at the end of the answer. Brackets alone are taken for one only
    /// while the answer can go on: a finished translation may end with them.</summary>
    string WithoutUnfinishedMark(string answer, bool mayGoOn)
    {
        var start = answer.LastIndexOf('[');
        if (start < 0) return answer;
        if (start > 0 && answer[start - 1] == '[') start--;

        var tail = string.Concat(answer[start..].Where(c => !char.IsWhiteSpace(c)));
        if ("[[".StartsWith(tail, StringComparison.Ordinal)) return mayGoOn ? answer[..start] : answer;
        if (!tail.StartsWith("[[", StringComparison.Ordinal)) return answer;

        var code = tail[2..];
        if (code.EndsWith(']')) code = code[..^1];
        if (code.Length is 0 or > 3) return answer;
        var isOurs = codes.Any(own => own.StartsWith(code, StringComparison.OrdinalIgnoreCase)) ||
            !textHasBrackets && code.All(char.IsAsciiLetterOrDigit);
        return isOurs ? answer[..start] : answer;
    }
}
