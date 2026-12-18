using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Result of applying a word-insight variant locally to the output text.</summary>
internal readonly record struct ReplacementResult(string UpdatedText, int NewCaret, string StatusMessage);

/// <summary>Pure text-matching and local replacement logic for word-insight variants.</summary>
internal static class InsightMatcher
{
    /// <summary>Replaces either the active selection or the best-matching phrase from
    /// <paramref name="insight"/> in <paramref name="current"/> with <paramref name="text"/>.</summary>
    internal static bool TryApplyVariant(
        string current,
        WordInsight? insight,
        string text,
        int selectionStart,
        int selectionEnd,
        out ReplacementResult result)
    {
        if (string.IsNullOrEmpty(text))
        {
            result = default;
            return false;
        }

        current ??= "";
        var start = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, current.Length);

        if (end > start)
        {
            var updated = string.Concat(current.AsSpan(0, start), text, current.AsSpan(end));
            result = new ReplacementResult(updated, start + text.Length, Loc.T("Services_Insight_ReplacedSelection"));
            return true;
        }

        if (insight is not null && TryFindMatch(current, insight, text, out var matchStart, out var matchLength))
        {
            var updated = string.Concat(current.AsSpan(0, matchStart), text, current.AsSpan(matchStart + matchLength));
            result = new ReplacementResult(updated, matchStart + text.Length, Loc.T("Services_Insight_ReplacedVariant"));
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Finds the longest bounded match among the insight's current phrase and alternatives,
    /// preferring exact case before falling back to case-insensitive matching.</summary>
    internal static bool TryFindMatch(
        string output,
        WordInsight insight,
        string replacement,
        out int matchStart,
        out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        if (output.Length == 0) return false;

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(insight.Current) && !string.Equals(insight.Current, replacement, StringComparison.Ordinal))
            candidates.Add(insight.Current);
        foreach (var alt in insight.Alternatives)
        {
            if (!string.IsNullOrEmpty(alt.Text) && !string.Equals(alt.Text, replacement, StringComparison.Ordinal))
                candidates.Add(alt.Text);
        }

        var ordered = candidates
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(t => t.Length);

        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            foreach (var candidate in ordered)
            {
                if (TryFindBounded(output, candidate, comparison, out matchStart))
                {
                    matchLength = candidate.Length;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Finds the first occurrence of <paramref name="candidate"/> in <paramref name="text"/>
    /// whose alphanumeric edges sit on word boundaries (unspaced scripts such as CJK and Thai do not
    /// require whitespace boundaries).</summary>
    internal static bool TryFindBounded(string text, string candidate, StringComparison comparison, out int index)
    {
        var pos = 0;
        while (pos <= text.Length - candidate.Length)
        {
            var hit = text.IndexOf(candidate, pos, comparison);
            if (hit < 0) break;
            var leftOk = hit == 0 || !char.IsLetterOrDigit(candidate[0]) || IsUnspacedScriptChar(candidate[0])
                || !char.IsLetterOrDigit(text[hit - 1]) || IsUnspacedScriptChar(text[hit - 1]);
            var end = hit + candidate.Length;
            var rightOk = end == text.Length || !char.IsLetterOrDigit(candidate[^1]) || IsUnspacedScriptChar(candidate[^1])
                || !char.IsLetterOrDigit(text[end]) || IsUnspacedScriptChar(text[end]);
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
