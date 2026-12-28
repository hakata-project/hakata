using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace Hakata.Services;

public enum DiffKind
{
    Unchanged,
    Added,
    Removed,
}

public sealed record DiffSegment(DiffKind Kind, string Text);

/// <summary>Word- and punctuation-level diff for comparing translations, alternatives, and back-translations.</summary>
public static class TextDiff
{
    const int MaxDpCells = 2_000_000;

    public static IReadOnlyList<DiffSegment> Compute(string? oldText, string? newText)
    {
        var a = oldText ?? "";
        var b = newText ?? "";
        if (a.Length == 0 && b.Length == 0) return [];
        if (string.Equals(a, b, StringComparison.Ordinal))
            return [new DiffSegment(DiffKind.Unchanged, a)];
        if (a.Length == 0) return [new DiffSegment(DiffKind.Added, b)];
        if (b.Length == 0) return [new DiffSegment(DiffKind.Removed, a)];

        var oldTokens = Tokenize(a);
        var newTokens = Tokenize(b);

        var prefix = 0;
        var minLen = Math.Min(oldTokens.Count, newTokens.Count);
        while (prefix < minLen && string.Equals(oldTokens[prefix], newTokens[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix &&
               string.Equals(oldTokens[oldTokens.Count - 1 - suffix], newTokens[newTokens.Count - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var raw = new List<DiffSegment>();
        for (var i = 0; i < prefix; i++)
            raw.Add(new DiffSegment(DiffKind.Unchanged, oldTokens[i]));

        var midOldCount = oldTokens.Count - prefix - suffix;
        var midNewCount = newTokens.Count - prefix - suffix;

        if (midOldCount > 0 && midNewCount > 0)
        {
            if ((long)midOldCount * midNewCount <= MaxDpCells)
            {
                AppendLcs(raw, oldTokens, prefix, midOldCount, newTokens, prefix, midNewCount);
            }
            else
            {
                raw.Add(new DiffSegment(DiffKind.Removed, JoinTokens(oldTokens, prefix, midOldCount)));
                raw.Add(new DiffSegment(DiffKind.Added, JoinTokens(newTokens, prefix, midNewCount)));
            }
        }
        else if (midOldCount > 0)
        {
            raw.Add(new DiffSegment(DiffKind.Removed, JoinTokens(oldTokens, prefix, midOldCount)));
        }
        else if (midNewCount > 0)
        {
            raw.Add(new DiffSegment(DiffKind.Added, JoinTokens(newTokens, prefix, midNewCount)));
        }

        for (var i = oldTokens.Count - suffix; i < oldTokens.Count; i++)
            raw.Add(new DiffSegment(DiffKind.Unchanged, oldTokens[i]));

        return Coalesce(raw);
    }

    public static bool HasChanges(IReadOnlyList<DiffSegment> segments)
    {
        foreach (var seg in segments)
        {
            if (seg.Kind != DiffKind.Unchanged) return true;
        }
        return false;
    }

    static void AppendLcs(List<DiffSegment> output,
        List<string> oldTokens, int oldStart, int oldLen,
        List<string> newTokens, int newStart, int newLen)
    {
        var stride = newLen + 1;
        var dpLen = (oldLen + 1) * stride;
        var dp = ArrayPool<int>.Shared.Rent(dpLen);
        try
        {
            // Only the bottom row and rightmost column are read before being written.
            dp.AsSpan(oldLen * stride, stride).Clear();
            for (var i = 0; i < oldLen; i++)
                dp[i * stride + newLen] = 0;

            for (var i = oldLen - 1; i >= 0; i--)
            {
                var oldTok = oldTokens[oldStart + i];
                var row = i * stride;
                var nextRow = (i + 1) * stride;
                for (var j = newLen - 1; j >= 0; j--)
                {
                    dp[row + j] = string.Equals(oldTok, newTokens[newStart + j], StringComparison.Ordinal)
                        ? dp[nextRow + j + 1] + 1
                        : Math.Max(dp[nextRow + j], dp[row + j + 1]);
                }
            }

            var oi = 0;
            var ni = 0;
            while (oi < oldLen && ni < newLen)
            {
                if (string.Equals(oldTokens[oldStart + oi], newTokens[newStart + ni], StringComparison.Ordinal))
                {
                    output.Add(new DiffSegment(DiffKind.Unchanged, oldTokens[oldStart + oi]));
                    oi++;
                    ni++;
                }
                else if (dp[(oi + 1) * stride + ni] >= dp[oi * stride + ni + 1])
                {
                    output.Add(new DiffSegment(DiffKind.Removed, oldTokens[oldStart + oi]));
                    oi++;
                }
                else
                {
                    output.Add(new DiffSegment(DiffKind.Added, newTokens[newStart + ni]));
                    ni++;
                }
            }

            while (oi < oldLen)
            {
                output.Add(new DiffSegment(DiffKind.Removed, oldTokens[oldStart + oi]));
                oi++;
            }
            while (ni < newLen)
            {
                output.Add(new DiffSegment(DiffKind.Added, newTokens[newStart + ni]));
                ni++;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(dp);
        }
    }

    static string JoinTokens(List<string> tokens, int start, int count)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++) sb.Append(tokens[start + i]);
        return sb.ToString();
    }

    static List<DiffSegment> Coalesce(List<DiffSegment> raw)
    {
        if (raw.Count == 0) return raw;
        var merged = new List<DiffSegment>(raw.Count);
        var kind = raw[0].Kind;
        var sb = new StringBuilder(raw[0].Text);
        for (var i = 1; i < raw.Count; i++)
        {
            var next = raw[i];
            if (next.Kind == kind)
            {
                sb.Append(next.Text);
            }
            else
            {
                if (sb.Length > 0) merged.Add(new DiffSegment(kind, sb.ToString()));
                kind = next.Kind;
                sb.Clear();
                sb.Append(next.Text);
            }
        }
        if (sb.Length > 0) merged.Add(new DiffSegment(kind, sb.ToString()));
        return merged;
    }

    static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                var start = i;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                tokens.Add(text[start..i]);
            }
            else if (IsCjkChar(ch))
            {
                tokens.Add(text[i..(i + 1)]);
                i++;
            }
            else if (IsWordChar(ch))
            {
                var start = i;
                while (i < text.Length && IsWordChar(text[i]) && !IsCjkChar(text[i])) i++;
                tokens.Add(text[start..i]);
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                tokens.Add(text[i..(i + 2)]);
                i += 2;
            }
            else
            {
                tokens.Add(text[i..(i + 1)]);
                i++;
            }
        }
        return tokens;
    }

    static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '\'' or '\u2019' or '_';

    internal static bool IsCjkChar(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF')
          or (>= '\u3400' and <= '\u4DBF')
          or (>= '\u3040' and <= '\u309F')
          or (>= '\u30A0' and <= '\u30FF')
          or (>= '\uAC00' and <= '\uD7AF');
}
