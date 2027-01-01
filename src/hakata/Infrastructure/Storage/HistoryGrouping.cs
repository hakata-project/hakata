using System;
using System.Collections.Generic;
using System.Text;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.Infrastructure;

/// <summary>Similarity matching, exact deduplication, and compact metadata formatting for grouped history versions.</summary>
public static class HistoryGrouping
{
    const double MinContainment = 0.70;
    const double MinDice = 0.45;
    const int MinContainmentChars = 4;
    const int SampleThreshold = 20_000;
    const int MaxContextDiffChars = 24;
    const int MaxContextTooltipChars = 48;

    /// <summary>
    /// True when <paramref name="a"/> and <paramref name="b"/> are edits or continuations of the same text.
    /// Runs in linear time across Latin, Cyrillic, CJK, RTL, emoji, and long documents.
    /// </summary>
    public static bool AreSimilar(string? a, string? b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0) return false;
        if (string.Equals(na, nb, StringComparison.Ordinal)) return true;

        var ra = ToRunes(na);
        var rb = ToRunes(nb);
        var shorterRunes = ra.Length <= rb.Length ? ra : rb;
        var longerRunes = ra.Length <= rb.Length ? rb : ra;
        var n = shorterRunes.Length < 2 ? 1 : shorterRunes.Length <= 5 ? 2 : 3;

        var (intersection, shortTotal, longTotal) = CountCharGramOverlap(shorterRunes, longerRunes, n);
        if (shortTotal > 0 && CountMeaningfulRunes(shorterRunes) >= MinContainmentChars &&
            (double)intersection / shortTotal >= MinContainment)
            return true;

        var charDice = shortTotal + longTotal > 0
            ? 2.0 * intersection / (shortTotal + longTotal)
            : 0.0;
        if (charDice >= MinDice) return true;

        if (na.Length > SampleThreshold || nb.Length > SampleThreshold)
            return false;

        var wordDice = WordDice(na, nb);
        return wordDice >= MinDice;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> duplicates <paramref name="existing"/> in source, route,
    /// output, model, preset, options, and custom context. A manually edited <paramref name="existing"/>
    /// has a different <see cref="HistoryEntry.Output"/> and therefore does not match a fresh model output.
    /// </summary>
    public static bool IsExactDuplicate(HistoryEntry existing, HistoryEntry candidate) =>
        string.Equals(existing.Source.Trim(), candidate.Source.Trim(), StringComparison.Ordinal) &&
        string.Equals(existing.From, candidate.From, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(existing.To, candidate.To, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(existing.Output, candidate.Output, StringComparison.Ordinal) &&
        string.Equals(existing.Model, candidate.Model, StringComparison.Ordinal) &&
        string.Equals(existing.PresetName, candidate.PresetName, StringComparison.Ordinal) &&
        string.Equals(existing.Formality, candidate.Formality, StringComparison.Ordinal) &&
        string.Equals(existing.Style, candidate.Style, StringComparison.Ordinal) &&
        string.Equals(existing.Complexity, candidate.Complexity, StringComparison.Ordinal) &&
        string.Equals(existing.Context, candidate.Context, StringComparison.Ordinal);

    /// <summary>
    /// Compact localized summary of how <paramref name="child"/> differs from its group's <paramref name="head"/>.
    /// Empty when route, preset, context, options, and model are all identical.
    /// </summary>
    public static string BuildChildDiffLabel(HistoryEntry child, HistoryEntry head)
    {
        var parts = new List<string>(6);

        if (!string.Equals(child.From, head.From, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(child.To, head.To, StringComparison.OrdinalIgnoreCase))
            parts.Add(child.RouteShort);

        var presetAdded = false;
        if (!string.Equals(child.PresetName, head.PresetName, StringComparison.Ordinal) &&
            child.PresetName.Length > 0)
        {
            parts.Add(child.PresetName);
            presetAdded = true;
        }

        if (!string.Equals(child.Context, head.Context, StringComparison.Ordinal) &&
            child.Context.Length > 0)
            parts.Add(ClipInline(child.Context, MaxContextDiffChars));

        if (!string.Equals(child.Formality, head.Formality, StringComparison.Ordinal))
        {
            var label = FormalityLabel(child.Formality);
            if (!presetAdded || !IsRedundantOptionWithPreset(child, label, isFormality: true))
                parts.Add(label);
        }

        if (!string.Equals(child.Style, head.Style, StringComparison.Ordinal))
        {
            var label = StyleLabel(child.Style);
            if (!presetAdded || !IsRedundantOptionWithPreset(child, label, isFormality: false))
                parts.Add(label);
        }

        if (!string.Equals(child.Complexity, head.Complexity, StringComparison.Ordinal))
        {
            var label = ComplexityLabel(child.Complexity);
            if (!presetAdded || !IsRedundantOptionWithPreset(child, label, isFormality: false))
                parts.Add(label);
        }

        if (!string.Equals(child.Model, head.Model, StringComparison.Ordinal) &&
            child.Model.Length > 0)
            parts.Add(ShortModelName(child.Model));

        if (parts.Count == 0 &&
            ((!string.Equals(child.PresetName, head.PresetName, StringComparison.Ordinal) && child.PresetName.Length == 0) ||
             (!string.Equals(child.Context, head.Context, StringComparison.Ordinal) && child.Context.Length == 0)))
        {
            parts.Add(Loc.T("Quick_Preset_Default"));
        }

        return parts.Count == 0 ? "" : string.Join(" · ", parts);
    }

    /// <summary>Compact run metadata line for tooltips: model, preset or custom context, and non-default options.</summary>
    public static string FormatMetaSummary(HistoryEntry entry)
    {
        var parts = new List<string>(5);

        if (entry.Model.Length > 0)
            parts.Add(entry.Model);

        if (entry.PresetName.Length > 0)
            parts.Add(entry.PresetName);
        else if (entry.Context.Length > 0)
            parts.Add(ClipInline(entry.Context, MaxContextTooltipChars));

        if (entry.Formality.Length > 0)
        {
            var label = FormalityLabel(entry.Formality);
            if (!IsRedundantOptionWithPreset(entry, label, isFormality: true))
                parts.Add(label);
        }

        if (entry.Style.Length > 0)
        {
            var label = StyleLabel(entry.Style);
            if (!IsRedundantOptionWithPreset(entry, label, isFormality: false))
                parts.Add(label);
        }

        if (entry.Complexity.Length > 0)
        {
            var label = ComplexityLabel(entry.Complexity);
            if (!IsRedundantOptionWithPreset(entry, label, isFormality: false))
                parts.Add(label);
        }

        return parts.Count == 0 ? "" : string.Join(" · ", parts);
    }

    static bool IsRedundantOptionWithPreset(HistoryEntry entry, string optionLabel, bool isFormality)
    {
        if (entry.PresetName.Length == 0) return false;
        if (string.Equals(optionLabel, entry.PresetName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!isFormality) return false;
        return (string.Equals(entry.Formality, "formal", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.PresetName, Loc.T("Quick_Preset_Formal"), StringComparison.OrdinalIgnoreCase)) ||
               (string.Equals(entry.Formality, "informal", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.PresetName, Loc.T("Quick_Preset_Casual"), StringComparison.OrdinalIgnoreCase));
    }

    internal static string ShortModelName(string model)
    {
        var trimmed = model.Trim();
        if (trimmed.Length == 0) return "";
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;
    }

    static string FormalityLabel(string token) => token.ToLowerInvariant() switch
    {
        "formal" => Loc.T("VM_Option_Formality_Formal"),
        "informal" => Loc.T("VM_Option_Formality_Informal"),
        "" or "default" => Loc.T("VM_Option_Formality_Default"),
        _ => token,
    };

    static string StyleLabel(string token) => token.ToLowerInvariant() switch
    {
        "literal" => Loc.T("VM_Option_Style_Literal"),
        "creative" => Loc.T("VM_Option_Style_Creative"),
        "" or "natural" => Loc.T("VM_Option_Style_Natural"),
        _ => token,
    };

    static string ComplexityLabel(string token) => token.ToLowerInvariant() switch
    {
        "simple" => Loc.T("VM_Option_Complexity_Simple"),
        "complex" => Loc.T("VM_Option_Complexity_Complex"),
        "" or "standard" => Loc.T("VM_Option_Complexity_Standard"),
        _ => token,
    };

    static string ClipInline(string text, int limit)
    {
        var cleaned = CollapseWhitespace(TextRules.StripHidden(text));
        if (cleaned.Length <= limit) return cleaned;
        return TextRules.SafePrefix(cleaned, limit).TrimEnd() + "…";
    }

    static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = NormalizeFormC(TextRules.StripHidden(text));
        var collapsed = CollapseWhitespace(cleaned);
        return collapsed.Length == 0 ? "" : collapsed.ToLowerInvariant();
    }

    static string NormalizeFormC(string text)
    {
        try { return text.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return text; }
    }

    static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var prevSpace = true;
        foreach (var ch in text)
        {
            if (ch == '\u00AD') continue; // soft hyphen
            if (ch is '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            prevSpace = false;
        }
        return sb.ToString().TrimEnd();
    }

    static uint[] ToRunes(string text)
    {
        var runes = new uint[text.Length];
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
            runes[count++] = (uint)rune.Value;
        return count == runes.Length ? runes : runes[..count];
    }

    static int CountMeaningfulRunes(uint[] runes)
    {
        var count = 0;
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = new Rune(runes[i]);
            if (Rune.IsWhiteSpace(rune) || Rune.IsPunctuation(rune)) continue;
            count++;
        }
        return count;
    }

    static (int Intersection, int ShortTotal, int LongTotal) CountCharGramOverlap(uint[] shorter, uint[] longer, int n)
    {
        if (shorter.Length <= SampleThreshold && longer.Length > SampleThreshold)
        {
            // Keep exact n-grams for the shorter text and count only matching grams in the longer text:
            // O(|longer|) with bounded memory (<= SampleThreshold keys) and zero hash-sampling variance.
            var (exactShortCounts, exactShortTotal) = BuildRuneGrams(shorter, n, mask: 0);
            var exactLongTotal = Math.Max(0, longer.Length - n + 1);
            if (exactShortTotal == 0 || exactLongTotal == 0)
                return (0, exactShortTotal, exactLongTotal);

            var remaining = new Dictionary<ulong, int>(exactShortCounts);
            var exactIntersection = 0;
            for (var i = 0; i < exactLongTotal; i++)
            {
                var gram = PackGram(longer, i, n);
                if (remaining.TryGetValue(gram, out var need) && need > 0)
                {
                    exactIntersection++;
                    if (exactIntersection == exactShortTotal) break;
                    remaining[gram] = need - 1;
                }
            }
            return (exactIntersection, exactShortTotal, exactLongTotal);
        }

        var maxLen = longer.Length;
        ulong mask = 0;
        if (maxLen > SampleThreshold)
        {
            var shift = 1;
            while ((maxLen >> shift) > SampleThreshold && shift < 20) shift++;
            mask = (1UL << shift) - 1;
        }

        var (shortCounts, shortTotal) = BuildRuneGrams(shorter, n, mask);
        var (longCounts, longTotal) = BuildRuneGrams(longer, n, mask);

        // Extreme repetition over SampleThreshold could skip nearly every gram under the hash mask; fall back to head+tail slices.
        if (mask != 0 && (shortTotal < 16 || longTotal < 16))
        {
            (shortCounts, shortTotal) = BuildRuneGrams(SampleHeadTail(shorter, SampleThreshold), n, mask: 0);
            (longCounts, longTotal) = BuildRuneGrams(SampleHeadTail(longer, SampleThreshold), n, mask: 0);
        }

        var intersection = 0;
        foreach (var (gram, count) in shortCounts)
        {
            if (longCounts.TryGetValue(gram, out var other))
                intersection += Math.Min(count, other);
        }
        return (intersection, shortTotal, longTotal);
    }

    static ulong PackGram(uint[] runes, int index, int n) => n switch
    {
        1 => runes[index],
        2 => runes[index] | ((ulong)runes[index + 1] << 21),
        _ => runes[index] | ((ulong)runes[index + 1] << 21) | ((ulong)runes[index + 2] << 42),
    };

    static (Dictionary<ulong, int> Counts, int Total) BuildRuneGrams(uint[] runes, int n, ulong mask)
    {
        var gramCount = runes.Length - n + 1;
        if (gramCount <= 0) return ([], 0);
        var capacity = mask == 0 ? Math.Min(gramCount, 4096) : Math.Min(SampleThreshold, 4096);
        var counts = new Dictionary<ulong, int>(capacity);
        var total = 0;

        for (var i = 0; i < gramCount; i++)
        {
            var gram = PackGram(runes, i, n);
            if (mask != 0 && (Mix64(gram) & mask) != 0) continue;
            counts.TryGetValue(gram, out var existing);
            counts[gram] = existing + 1;
            total++;
        }
        return (counts, total);
    }

    static uint[] SampleHeadTail(uint[] runes, int limit)
    {
        if (runes.Length <= limit) return runes;
        var half = limit / 2;
        var slice = new uint[half * 2];
        Array.Copy(runes, 0, slice, 0, half);
        Array.Copy(runes, runes.Length - half, slice, half, half);
        return slice;
    }

    static ulong Mix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    static double WordDice(string a, string b)
    {
        var wordsA = CollectWords(a);
        if (wordsA.Total < 2) return 0.0;
        var wordsB = CollectWords(b);
        if (wordsB.Total < 2) return 0.0;

        var small = wordsA.Counts.Count <= wordsB.Counts.Count ? wordsA.Counts : wordsB.Counts;
        var big = ReferenceEquals(small, wordsA.Counts) ? wordsB.Counts : wordsA.Counts;
        var intersection = 0;
        foreach (var (word, count) in small)
        {
            if (big.TryGetValue(word, out var other))
                intersection += Math.Min(count, other);
        }
        return 2.0 * intersection / (wordsA.Total + wordsB.Total);
    }

    static (Dictionary<string, int> Counts, int Total) CollectWords(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isBreak = i == text.Length || char.IsWhiteSpace(text[i]) || char.IsPunctuation(text[i]);
            if (isBreak)
            {
                if (start >= 0)
                {
                    var word = text[start..i];
                    counts.TryGetValue(word, out var existing);
                    counts[word] = existing + 1;
                    total++;
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }
        return (counts, total);
    }
}
