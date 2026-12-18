using System;
using System.Buffers;
using Avalonia.Controls;

namespace Hakata.Controls;

/// <summary>
/// Loose matching for the pickers: ignores case and separators, and tolerates gaps, so
/// "deepseek 4.1 flash" still finds "deepseek-v4.1-flash", and the abbreviation "dsv4flash" finds it too.
/// </summary>
public static class FuzzyMatch
{
    const int StackLimit = 256;

    [ThreadStatic] internal static bool ShowAll;
    [ThreadStatic] static string? cachedSearchRaw;
    [ThreadStatic] static string? cachedSearchNorm;

    /// <summary>The predicate as a value, so XAML can assign it: <c>ItemFilter="{x:Static infra:FuzzyMatch.Predicate}"</c>.</summary>
    public static readonly AutoCompleteFilterPredicate<object?> Predicate =
        (search, item) => ShowAll || Matches(search, item);

    /// <summary>Predicate for <c>AutoCompleteBox.ItemFilter</c>; an empty search lists everything.</summary>
    public static bool Matches(string? search, object? item)
    {
        if (string.IsNullOrEmpty(search)) return true;

        var normQuery = GetNormalizedQuery(search);
        if (normQuery.Length == 0) return true;
        var query = normQuery.AsSpan();

        var rawName = item?.ToString();
        if (string.IsNullOrEmpty(rawName)) return false;

        char[]? namePool = null;
        try
        {
            Span<char> nameBuf = rawName.Length <= StackLimit
                ? stackalloc char[StackLimit]
                : (namePool = ArrayPool<char>.Shared.Rent(rawName.Length));
            var nameLen = Normalize(rawName, nameBuf);
            if (nameLen < query.Length) return false;
            var name = nameBuf[..nameLen];

            if (name.Contains(query, StringComparison.Ordinal)) return true;

            // Substring missed: accept the query as an in-order subsequence of the name.
            var matched = 0;
            foreach (var c in name)
                if (c == query[matched] && ++matched == query.Length) return true;
            return false;
        }
        finally
        {
            if (namePool is not null) ArrayPool<char>.Shared.Return(namePool);
        }
    }

    static string GetNormalizedQuery(string search)
    {
        if (cachedSearchNorm is not null &&
            (ReferenceEquals(search, cachedSearchRaw) || string.Equals(search, cachedSearchRaw, StringComparison.Ordinal)))
            return cachedSearchNorm;

        char[]? queryPool = null;
        Span<char> queryBuf = search.Length <= StackLimit
            ? stackalloc char[StackLimit]
            : (queryPool = ArrayPool<char>.Shared.Rent(search.Length));
        try
        {
            var len = Normalize(search, queryBuf);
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
            else if (char.IsLetterOrDigit(c))
            {
                dest[length++] = char.ToLowerInvariant(c);
            }
        }
        return length;
    }
}
