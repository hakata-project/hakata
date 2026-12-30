using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hakata.Services;

/// <summary>Marker lines between the pieces of a request's text, so that the one answer can be cut into the same pieces.</summary>
sealed class PartMarks
{
    readonly IReadOnlyList<TextChunk> pieces;
    readonly string nonce;
    readonly Regex markRegex;

    PartMarks(IReadOnlyList<TextChunk> pieces, string nonce)
    {
        this.pieces = pieces;
        this.nonce = nonce;
        // models add spaces inside the brackets. A removed marker takes its line break along only when it starts its line:
        // behind text, that line break is what separates the paragraphs.
        markRegex = new Regex(@"\[\[\s*" + nonce + @"\s*:\s*(\d+)\s*\]\](?:(?<=(?:^|\n)\[\[[^\[\n]*\]\])\r?\n)?");

        var marked = new StringBuilder(pieces[0].Text);
        for (var i = 1; i < pieces.Count; i++)
            marked.Append(pieces[i - 1].SeparatorAfter).Append(Mark(i + 1)).Append('\n').Append(pieces[i].Text);
        Text = marked.ToString();
    }

    /// <summary>What the request carries: the pieces with a marker line before every one but the first.</summary>
    public string Text { get; }

    /// <summary>The marker the instructions show.</summary>
    public string Example => Mark(2);

    string Mark(int piece) => $"[[{nonce}:{piece}]]";

    /// <summary>Null when the text cannot be more than one piece. Markers stand at line breaks only. The text is a chunk,
    /// and <paramref name="lead"/> what stands in front of it on its first line.</summary>
    public static PartMarks? For(string text, string lead = "")
    {
        var pieces = TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars, lead);
        if (pieces.Count < 2) return null;

        string nonce;
        do nonce = Guid.NewGuid().ToString("n")[..5];
        while (text.Contains(nonce, StringComparison.OrdinalIgnoreCase));
        return new PartMarks(pieces, nonce);
    }

    /// <summary>The answer so far as the user sees it: as the model wrote it, without the markers.</summary>
    public string Show(string answer) => markRegex.Replace(WithoutUnfinishedMark(answer, mayGoOn: true), "");

    /// <summary>The answer cut at the markers that can be trusted: the source of every part, its translation and what the
    /// answer has between it and the next one. The pieces around any other marker are one part.</summary>
    public List<(TextChunk Piece, string Translation, string Gap)> Cut(string answer, bool isCut = false)
    {
        answer = WithoutUnfinishedMark(answer, mayGoOn: isCut);
        var marks = markRegex.Matches(answer);
        var linesBefore = new int[pieces.Count + 1];
        for (var i = 0; i < pieces.Count; i++)
            linesBefore[i + 1] = linesBefore[i] + LinesToTranslate(pieces[i].Text);

        // the same count in the answer, for every marker alone on its line: each stretch between two of them is read once
        var answerLinesBefore = new Dictionary<int, int>();
        var lines = 0;
        var read = 0;
        foreach (Match mark in marks)
        {
            if (!StandsAlone(answer, mark)) continue;
            lines += LinesToTranslate(markRegex.Replace(answer[read..mark.Index], ""));
            answerLinesBefore[mark.Index] = lines;
            read = mark.Index + mark.Length;
        }
        var answerLines = lines + LinesToTranslate(markRegex.Replace(answer[read..], ""));

        var marksByNumber = marks.ToLookup(mark => mark.Groups[1].Value);
        var cut = new List<(TextChunk, string, string)>();
        var first = 0; // the first piece of the part
        var start = 0; // where its translation begins in the answer
        for (var next = 1; next < pieces.Count; next++)
        {
            var found = marksByNumber[(next + 1).ToString()].ToList();
            if (found is not [var mark] || mark.Index < start || !answerLinesBefore.TryGetValue(mark.Index, out var before)) continue;
            // the model keeps the lines, so another number of them on a side means the marker or a line has moved
            if (before != linesBefore[next] || answerLines - before != linesBefore[^1] - linesBefore[next]) continue;

            Add(next, mark.Index);
            start = mark.Index + mark.Length;
        }
        Add(pieces.Count, answer.Length);
        return cut;

        void Add(int end, int answerEnd)
        {
            var source = new StringBuilder(pieces[first].Text);
            for (var i = first + 1; i < end; i++)
                source.Append(pieces[i - 1].SeparatorAfter).Append(pieces[i].Text);

            var segment = markRegex.Replace(answer[start..answerEnd], "");
            var translation = end == pieces.Count ? segment : segment.TrimEnd();
            cut.Add((new TextChunk(source.ToString(), pieces[end - 1].SeparatorAfter), translation, segment[translation.Length..]));
            first = end;
        }
    }

    static int LinesToTranslate(string text) => text.Split('\n').Count(line => !TextRules.HasNothingToTranslate(line));

    static bool StandsAlone(string answer, Match mark)
    {
        var lineStart = answer.LastIndexOf('\n', mark.Index) + 1;
        var end = answer.IndexOf("]]", mark.Index, StringComparison.Ordinal) + 2;
        var lineEnd = answer.IndexOf('\n', end);
        return answer.AsSpan(lineStart, mark.Index - lineStart).IsWhiteSpace() &&
            answer.AsSpan(end, (lineEnd < 0 ? answer.Length : lineEnd) - end).IsWhiteSpace();
    }

    /// <summary>Drops a marker that is only half there at the end of the answer. Brackets alone are taken for one only
    /// while the answer can go on: a finished translation may end with them.</summary>
    string WithoutUnfinishedMark(string answer, bool mayGoOn)
    {
        var start = answer.LastIndexOf('[');
        if (start < 0) return answer;
        if (start > 0 && answer[start - 1] == '[') start--;

        var tail = string.Concat(answer[start..].Where(c => !char.IsWhiteSpace(c)));
        var opening = $"[[{nonce}:";
        if (opening.StartsWith(tail, StringComparison.Ordinal)) return mayGoOn || tail.Length > 2 ? answer[..start] : answer;
        if (!tail.StartsWith(opening, StringComparison.Ordinal)) return answer;

        var number = tail[opening.Length..];
        if (number.EndsWith(']')) number = number[..^1];
        return number.All(char.IsAsciiDigit) ? answer[..start] : answer;
    }
}
