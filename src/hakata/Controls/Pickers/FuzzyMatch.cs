using System;
using System.Buffers;
using System.Globalization;
using System.Text;
using Avalonia.Controls;

namespace Hakata.Controls;

/// <summary>
/// Loose matching and tiered ranking for pickers and search: ignores case, diacritics, and
/// separators, and tolerates gaps, so "deepseek 4.1 flash" finds "deepseek-v4.1-flash",
/// "ubersetzung" finds "Übersetzung", and prefix/word-start matches outrank loose subsequences.
/// </summary>
public static class FuzzyMatch
{
    const int StackLimit = 256;

    public const int RankExact = 0;
    public const int RankPrefix = 1;
    public const int RankWordExact = 2;
    public const int RankWordPrefix = 3;
    public const int RankSubstring = 4;
    public const int RankSubsequence = 5;
    public const int NoMatch = int.MaxValue;

    [ThreadStatic] internal static bool ShowAll;
    [ThreadStatic] static string? cachedSearchRaw;
    [ThreadStatic] static string? cachedSearchNorm;

    /// <summary>The predicate as a value, so XAML can assign it: <c>ItemFilter="{x:Static infra:FuzzyMatch.Predicate}"</c>.</summary>
    public static readonly AutoCompleteFilterPredicate<object?> Predicate =
        (search, item) => ShowAll || Matches(search, item);

    /// <summary>Predicate for <c>AutoCompleteBox.ItemFilter</c>; an empty/whitespace search lists everything.</summary>
    public static bool Matches(string? search, object? item)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        return Rank(search, item?.ToString()) < NoMatch;
    }

    /// <summary>
    /// Scores how well <paramref name="rawName"/> matches <paramref name="search"/> (lower is better;
    /// <see cref="NoMatch"/> when it does not match). Punctuation-only non-whitespace queries return <see cref="NoMatch"/>.
    /// </summary>
    public static int Rank(string? search, string? rawName)
    {
        if (string.IsNullOrWhiteSpace(search)) return RankExact;

        var normQuery = GetNormalizedQuery(search);
        if (normQuery.Length == 0) return NoMatch;
        if (string.IsNullOrEmpty(rawName)) return NoMatch;

        var query = normQuery.AsSpan();
        var folded = FoldDiacriticsIfNeeded(rawName);

        char[]? namePool = null;
        bool[]? wordStartPool = null;
        try
        {
            Span<char> nameBuf = folded.Length <= StackLimit
                ? stackalloc char[StackLimit]
                : (namePool = ArrayPool<char>.Shared.Rent(folded.Length));
            Span<bool> wordStartBuf = folded.Length <= StackLimit
                ? stackalloc bool[StackLimit]
                : (wordStartPool = ArrayPool<bool>.Shared.Rent(folded.Length));

            var nameLen = NormalizeWithWordStarts(folded, nameBuf, wordStartBuf);
            if (nameLen < query.Length) return NoMatch;
            var name = nameBuf[..nameLen];
            var wordStarts = wordStartBuf[..nameLen];

            if (name.SequenceEqual(query)) return RankExact;
            if (name.StartsWith(query, StringComparison.Ordinal)) return RankPrefix;

            // Check all contiguous occurrences so we catch the strongest word-boundary match.
            var bestContiguous = NoMatch;
            var offset = 0;
            while (offset <= name.Length - query.Length)
            {
                var rel = name[offset..].IndexOf(query, StringComparison.Ordinal);
                if (rel < 0) break;
                var idx = offset + rel;
                if (wordStarts[idx])
                {
                    var end = idx + query.Length;
                    var isWordEnd = end == name.Length || wordStarts[end];
                    if (isWordEnd) return RankWordExact;
                    if (bestContiguous > RankWordPrefix) bestContiguous = RankWordPrefix;
                }
                else if (bestContiguous > RankSubstring)
                {
                    bestContiguous = RankSubstring;
                }
                offset = idx + 1;
            }
            if (bestContiguous < NoMatch) return bestContiguous;

            // Substring missed: accept the query as an in-order subsequence of the name.
            var matched = 0;
            foreach (var c in name)
                if (c == query[matched] && ++matched == query.Length) return RankSubsequence;
            return NoMatch;
        }
        finally
        {
            if (namePool is not null) ArrayPool<char>.Shared.Return(namePool);
            if (wordStartPool is not null) ArrayPool<bool>.Shared.Return(wordStartPool);
        }
    }

    /// <summary>Lower-cases and strips diacritics while keeping spaces and punctuation, for substring search.</summary>
    public static string FoldText(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var folded = FoldDiacriticsIfNeeded(value);
        var sb = new StringBuilder(folded.Length);
        foreach (var c in folded)
        {
            if (c >= 128 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(c < 128 ? (c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c) : char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    static string GetNormalizedQuery(string search)
    {
        if (cachedSearchNorm is not null &&
            (ReferenceEquals(search, cachedSearchRaw) || string.Equals(search, cachedSearchRaw, StringComparison.Ordinal)))
            return cachedSearchNorm;

        var folded = FoldDiacriticsIfNeeded(search);
        char[]? queryPool = null;
        Span<char> queryBuf = folded.Length <= StackLimit
            ? stackalloc char[StackLimit]
            : (queryPool = ArrayPool<char>.Shared.Rent(folded.Length));
        try
        {
            var len = Normalize(folded, queryBuf);
            var norm = len == 0 ? "" : new string(queryBuf[..len]);
            cachedSearchRaw = search;
            cachedSearchNorm = norm;
            return norm;
        }
        finally
        {
            if (queryPool is not null) ArrayPool<char>.Shared.Return(queryPool);
        }
    }

    static string FoldDiacriticsIfNeeded(string value)
    {
        foreach (var c in value)
        {
            if (c >= 128)
                return value.Normalize(NormalizationForm.FormD);
        }
        return value;
    }

    /// <summary>Lower-cases and drops everything that is not a letter or digit into <paramref name="dest"/>.</summary>
    static int Normalize(ReadOnlySpan<char> value, Span<char> dest)
    {
        var length = 0;
        foreach (var c in value)
        {
            if (c < 128)
            {
                if ((uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0'))
                    dest[length++] = c;
                else if ((uint)(c - 'A') <= ('Z' - 'A'))
                    dest[length++] = (char)(c + ('a' - 'A'));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
            {
                dest[length++] = char.ToLowerInvariant(c);
            }
        }
        return length;
    }

    static int NormalizeWithWordStarts(ReadOnlySpan<char> value, Span<char> dest, Span<bool> wordStarts)
    {
        var length = 0;
        var atBoundary = true;
        foreach (var c in value)
        {
            if (c < 128)
            {
                if ((uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0'))
                {
                    dest[length] = c;
                    wordStarts[length] = atBoundary;
                    length++;
                    atBoundary = false;
                }
                else if ((uint)(c - 'A') <= ('Z' - 'A'))
                {
                    dest[length] = (char)(c + ('a' - 'A'));
                    wordStarts[length] = atBoundary;
                    length++;
                    atBoundary = false;
                }
                else
                {
                    atBoundary = true;
                }
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                // Combining mark belongs to the preceding letter; keep boundary state unchanged.
            }
            else if (char.IsLetterOrDigit(c))
            {
                dest[length] = char.ToLowerInvariant(c);
                wordStarts[length] = atBoundary;
                length++;
                atBoundary = false;
            }
            else
            {
                atBoundary = true;
            }
        }
        return length;
    }
}
