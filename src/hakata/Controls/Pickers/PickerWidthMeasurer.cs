using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Media;

namespace Hakata.Controls;

/// <summary>
/// Estimates and measures the widest item label in a picker catalog using heuristic pre-filtering
/// plus <see cref="FormattedText"/> so large catalogs keep a stable dropdown width without
/// measuring every item.
/// </summary>
internal static class PickerWidthMeasurer
{
    public static double MeasureLongestWidth(
        IEnumerable? items,
        Typeface typeface,
        IBrush? foreground,
        double rowFontSize = 12.5,
        double rowChromeWidth = 73)
    {
        if (items is null) return 0;
        const int maxCandidates = 16;
        var candidates = new List<(string Text, double Score)>(maxCandidates + 1);
        string? longestByChars = null;
        foreach (var item in items)
        {
            var text = item?.ToString();
            if (string.IsNullOrEmpty(text)) continue;
            if (longestByChars is null || text.Length > longestByChars.Length)
                longestByChars = text;
            var score = EstimateWidthScore(text);
            if (candidates.Count < maxCandidates || score > candidates[^1].Score)
                InsertTopCandidate(candidates, text, score, maxCandidates);
        }
        if (longestByChars is null) return 0;
        if (!candidates.Any(c => string.Equals(c.Text, longestByChars, StringComparison.Ordinal)))
            candidates.Add((longestByChars, 0));

        var brush = foreground ?? Brushes.Black;
        double widest = 0;
        foreach (var (text, _) in candidates)
        {
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                rowFontSize,
                brush);
            if (formatted.Width > widest) widest = formatted.Width;
        }
        return Math.Ceiling(widest) + rowChromeWidth;
    }

    static void InsertTopCandidate(List<(string Text, double Score)> candidates, string text, double score, int limit)
    {
        var idx = candidates.FindIndex(c => score > c.Score);
        if (idx < 0) candidates.Add((text, score));
        else candidates.Insert(idx, (text, score));
        if (candidates.Count > limit) candidates.RemoveAt(limit);
    }

    static double EstimateWidthScore(string text)
    {
        double score = 0;
        foreach (var ch in text)
        {
            score += ch switch
            {
                'i' or 'l' or 'I' or '1' or '|' or '.' or ',' or ':' or ';' or '\'' or '-' or '/' => 0.55,
                'w' or 'm' or 'W' or 'M' or '@' or '%' or '#' => 1.45,
                >= 'A' and <= 'Z' => 1.2,
                >= '\u1100' => 1.8,
                _ => 1.0,
            };
        }
        return score;
    }
}
