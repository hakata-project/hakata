using System;
using System.Collections.Generic;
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

    /// <summary>Computes a balanced max chunk size for a given <paramref name="threshold"/>.</summary>
    public static int MaxChunkCharsFor(int threshold) =>
        threshold <= 0 ? DefaultMaxChunkChars : Math.Clamp((int)Math.Round(threshold * 0.6), 500, threshold);

    [GeneratedRegex(@"\r?\n(?:[ \t]*\r?\n)+")]
    private static partial Regex ParagraphBreakRegex();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineBreakRegex();

    // Sentence enders: Latin/Cyrillic punctuation followed by whitespace, or CJK enders with optional whitespace.
    [GeneratedRegex(@"(?:(?<=[.!?…])\s+|(?<=[。！？])\s*)")]
    private static partial Regex SentenceBreakRegex();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex WordBreakRegex();

    /// <summary>
    /// Splits <paramref name="text"/> into chunks of at most <paramref name="maxChunkChars"/> characters,
    /// preferring paragraph boundaries, then line breaks, sentences, words, and finally hard character splits.
    /// Concatenating <c>chunk.Text + chunk.SeparatorAfter</c> reconstructs <paramref name="text"/>.
    /// </summary>
    public static IReadOnlyList<TextChunk> Split(string text, int maxChunkChars = DefaultMaxChunkChars)
    {
        if (maxChunkChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChunkChars));
        if (string.IsNullOrEmpty(text)) return [];
        if (text.Length <= maxChunkChars) return [new TextChunk(text, "")];

        var units = new List<TextChunk>();
        CollectUnits(text, maxChunkChars, level: 0, units);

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

    static void CollectUnits(string text, int maxChunkChars, int level, List<TextChunk> output)
    {
        if (text.Length <= maxChunkChars)
        {
            output.Add(new TextChunk(text, ""));
            return;
        }

        Regex? regex = level switch
        {
            0 => ParagraphBreakRegex(),
            1 => LineBreakRegex(),
            2 => SentenceBreakRegex(),
            3 => WordBreakRegex(),
            _ => null,
        };

        if (regex is null)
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

        var segments = SplitWithSeparators(text, regex);
        if (segments.Count <= 1)
        {
            CollectUnits(text, maxChunkChars, level + 1, output);
            return;
        }

        foreach (var seg in segments)
        {
            if (seg.Text.Length <= maxChunkChars)
            {
                output.Add(seg);
                continue;
            }

            var sub = new List<TextChunk>();
            CollectUnits(seg.Text, maxChunkChars, level + 1, sub);
            if (sub.Count > 0)
            {
                for (var i = 0; i < sub.Count - 1; i++)
                    output.Add(sub[i]);
                var last = sub[^1];
                output.Add(last with { SeparatorAfter = last.SeparatorAfter + seg.SeparatorAfter });
            }
        }
    }

    static List<TextChunk> SplitWithSeparators(string text, Regex regex)
    {
        var list = new List<TextChunk>();
        var pos = 0;
        foreach (Match match in regex.Matches(text))
        {
            var seg = text[pos..match.Index];
            var sep = match.Value;
            if (seg.Length > 0 || list.Count == 0)
                list.Add(new TextChunk(seg, sep));
            else
                list[^1] = list[^1] with { SeparatorAfter = list[^1].SeparatorAfter + sep };
            pos = match.Index + match.Length;
        }

        if (pos < text.Length)
            list.Add(new TextChunk(text[pos..], ""));

        return list;
    }

    /// <summary>Appends a translated chunk onto <paramref name="target"/> using the separator that followed the previous chunk.</summary>
    public static void AppendChunk(StringBuilder target, string translatedChunk, string separatorBefore)
    {
        if (target.Length == 0)
        {
            target.Append(translatedChunk);
            return;
        }

        if (separatorBefore.Length > 0)
        {
            TrimEndWhitespace(target);
            target.Append(separatorBefore);
            target.Append(translatedChunk.TrimStart());
        }
        else
        {
            TrimEndNewlines(target);
            target.Append(translatedChunk.TrimStart('\r', '\n'));
        }
    }

    /// <summary>Joins all translated chunks using the separators from <paramref name="sourceChunks"/>.</summary>
    public static string Join(IReadOnlyList<string> translatedChunks, IReadOnlyList<TextChunk> sourceChunks)
    {
        if (translatedChunks.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < translatedChunks.Count; i++)
        {
            var sep = i > 0 && i - 1 < sourceChunks.Count ? sourceChunks[i - 1].SeparatorAfter : "";
            AppendChunk(sb, translatedChunks[i], sep);
        }
        return sb.ToString();
    }

    /// <summary>Formats the in-progress glued preview while chunk <paramref name="chunkIndex"/> is streaming.</summary>
    public static string FormatProgress(string completedPrefix, string currentChunkText, string separatorBefore)
    {
        if (completedPrefix.Length == 0) return currentChunkText;
        var sb = new StringBuilder(completedPrefix);
        AppendChunk(sb, currentChunkText, separatorBefore);
        return sb.ToString();
    }

    /// <summary>Returns up to <paramref name="maxChars"/> from the end of <paramref name="text"/>, aligned to a word boundary when possible.</summary>
    public static string Tail(string text, int maxChars = ContextTailChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        var start = text.Length - maxChars;
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
            start++;
        var limit = Math.Min(text.Length, start + maxChars / 2);
        for (var i = start; i < limit; i++)
        {
            if (char.IsWhiteSpace(text[i]))
                return text[(i + 1)..].TrimStart();
        }
        return text[start..].TrimStart();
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
