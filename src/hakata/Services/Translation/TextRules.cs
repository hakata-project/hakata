using System;
using System.Buffers;
using System.Text;

namespace Hakata.Services;

/// <summary>The character-level rules a translation's text must pass: control characters that
/// never belong in a translation, and the scripts that ask for a romanised spelling.</summary>
public static class TextRules
{
    /// <summary>All characters dropped by <see cref="StripHidden"/>. None is special inside a regex character class.</summary>
    internal const string HiddenCharacters =
        // C0 terminal escapes, keeping the three real whitespace controls (\t, \n, \r)
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000B\u000C\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F" +
        // C1, including more bidi escapes (U+0080..U+009F)
        "\u0080\u0081\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008A\u008B\u008C\u008D\u008E\u008F" +
        "\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009A\u009B\u009C\u009D\u009E\u009F" +
        "\u200B\u200C\u200D\u200E\u200F" +                                 // zero-width marks, left-to-right marks
        "\u202A\u202B\u202C\u202D\u202E" +                                 // bidi embedding and overrides
        "\u2060\u2061\u2062\u2063\u2064" +                                 // invisible separators and plus signs
        "\u2066\u2067\u2068\u2069\u206A\u206B\u206C\u206D\u206E\u206F" +   // bidi isolates
        "\uFEFF";                                                          // BOM / zero-width no-break space

    // SIMD-accelerated lookup
    static readonly SearchValues<char> HiddenChars = SearchValues.Create(HiddenCharacters);

    /// <summary>
    /// Drops the characters a translation never needs: bidi controls display in a different order than
    /// they execute (Trojan Source), zero-width marks smuggle hidden text through copy-paste, and the
    /// rest of the control range misbehaves in terminals. Removal is per character, so a character
    /// split across streamed chunks is still caught.
    /// </summary>
    internal static string StripHidden(string text)
    {
        var span = text.AsSpan();
        var idx = span.IndexOfAny(HiddenChars);
        if (idx < 0) return text;

        var cleaned = new StringBuilder(text.Length - 1);
        while (idx >= 0)
        {
            if (idx > 0) cleaned.Append(span[..idx]);
            span = span[(idx + 1)..];
            idx = span.IndexOfAny(HiddenChars);
        }
        if (!span.IsEmpty) cleaned.Append(span);
        return cleaned.ToString();
    }

    /// <summary>True when only whitespace and characters that <see cref="StripHidden"/> drops are left: a model has
    /// nothing to answer to it.</summary>
    internal static bool HasNothingToTranslate(string text) => string.IsNullOrWhiteSpace(StripHidden(text));

    /// <summary>True for the characters of Chinese and Japanese and their full-width punctuation: no space stands next
    /// to them. Korean is written with spaces.</summary>
    internal static bool IsWrittenWithoutSpaces(Rune c) =>
        c.Value is (>= 0x3000 and <= 0x30FF) // CJK punctuation, kana
            or (>= 0x31F0 and <= 0x31FF)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFF01 and <= 0xFF9F) // full-width forms, half-width kana
            or (>= 0x20000 and <= 0x3FFFF);

    /// <summary>True when the text holds letters of a script that is normally romanised. Accented Latin is not one.</summary>
    public static bool NeedsRomanisation(string text)
    {
        foreach (var c in text)
        {
            if (c < '\u0370') continue;
            if (c is (>= '\u0370' and <= '\u1CFF') // Greek, Cyrillic, Hebrew, Arabic, Indic, Thai, Georgian, Ethiopic, etc. (excludes U+1D00..U+1EFF Phonetic & Latin Extended Additional)
                  or (>= '\u1F00' and <= '\u1FFF') // Greek Extended
                  or (>= '\u2E80' and <= '\u9FFF') // CJK, kana
                  or (>= '\uAC00' and <= '\uD7AF') // Hangul
                  or (>= '\uF900' and <= '\uFAFF')) // CJK compatibility
                return true;
        }
        return false;
    }

    /// <summary>True when most of <paramref name="source"/> cannot be in its <paramref name="translation"/>. Complete translations
    /// start at 0.36 of the source (German to Chinese), answers with missing text seen from a real model were at 0.29 and less.
    /// Short texts vary more, so they are not judged.</summary>
    internal static bool IsTooShort(string source, string translation)
    {
        const int minSourceLength = 300;
        const double minShare = 0.35;
        var sourceLength = ComparableLength(source);
        return sourceLength >= minSourceLength && ComparableLength(translation) < sourceLength * minShare;
    }

    /// <summary>The length without whitespace. A Chinese, Japanese or Korean character says about as much as two letters.</summary>
    static int ComparableLength(string text)
    {
        var length = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            length += TextDiff.IsCjkChar(c) ? 2 : 1;
        }
        return length;
    }

    /// <summary>Truncates <paramref name="text"/> to at most <paramref name="maxLength"/> UTF-16 code units
    /// without splitting a surrogate pair.</summary>
    internal static string SafePrefix(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0) return "";
        if (text.Length <= maxLength) return text;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]) && char.IsLowSurrogate(text[cut]))
            cut--;
        return text[..cut];
    }

}
