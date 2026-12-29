using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Controls;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Tells for one text whether a glossary term may occur in it. A rule that is not sent is lost without a trace,
/// so the answer is no only when it is proven. tools/WordForms uses the same comparison to choose the forms to store.</summary>
public sealed class GlossaryTermSearch
{
    readonly string language;
    readonly string textLetters;
    readonly string[] textWords; // distinct and sorted
    string? textVariant; // the letters as ja and vi compare them, made on first use

    public GlossaryTermSearch(string language, string text)
    {
        this.language = Languages.BaseIso(language);
        var folded = FuzzyMatch.FoldText(text);
        // texts without umlauts write "ue" for "ü" and "aa" for "å"; a second copy, because "Kameraeinstellung" has
        // "Einstellung" and no umlaut
        if (this.language is "de" or "da" or "no" or "sv")
        {
            var plain = folded.Replace("ae", "a").Replace("oe", "o").Replace("ue", "u").Replace("aa", "a");
            if (plain != folded) folded += " " + plain;
        }
        textLetters = LettersAndDigits(folded);
        textWords = [.. WordsOf(folded).Distinct().Order(StringComparer.Ordinal)];
    }

    public static List<string> WordsOf(string text) =>
        InsightMatcher.FindWords(text).ConvertAll(w => text[w.Start..w.End]);

    public bool MayOccur(string term)
    {
        var folded = FuzzyMatch.FoldText(term);
        var letters = LettersAndDigits(folded);
        // ignores spaces and hyphens ("e-mail" - "email") and finds terms inside unspaced text and compounds
        if (textLetters.Contains(letters, StringComparison.Ordinal)) return true;

        // zh, th and ja add no endings to their words, but do to foreign ones ("policy" - "policies")
        var isForeign = letters.Any(char.IsAsciiLetter);
        if (language is "zh" or "th") return isForeign;
        if (language == "vi")
        {
            // "i" and "y" are both written ("bác sĩ" - "bác sỹ")
            textVariant ??= textLetters.Replace('y', 'i');
            return textVariant.Contains(letters.Replace('y', 'i'), StringComparison.Ordinal);
        }
        if (language == "ja")
        {
            // conjugation changes only hiragana (書く - 書いた), and okurigana and ー are not always written
            var stem = WithoutHiragana(letters);
            textVariant ??= WithoutHiragana(textLetters);
            return isForeign || stem.Length == 0 || textVariant.Contains(stem, StringComparison.Ordinal);
        }

        // one word of the term that is proven absent is enough
        foreach (var word in WordsOf(folded))
            if (WordForms.Find(language, word) is { } forms && !Contains(word) && !forms.Any(Contains))
                return false;
        return true;
    }

    /// <summary>True when the text has this folded word, inside its letters or as a word with the same stem.</summary>
    public bool Contains(string word)
    {
        if (textLetters.Contains(LettersAndDigits(word), StringComparison.Ordinal)) return true;

        // words with the same stem share at least these first letters, so only that range of the sorted words is compared
        var start = word[..Math.Min(3, word.Length)];
        var i = Array.BinarySearch(textWords, start, StringComparer.Ordinal);
        if (i < 0) i = ~i;
        for (; i < textWords.Length && textWords[i].StartsWith(start, StringComparison.Ordinal); i++)
            if (InsightMatcher.HasSameStem(textWords[i], word))
                return true;
        return false;
    }

    static string LettersAndDigits(string text) => string.Concat(text.Where(char.IsLetterOrDigit));

    static string WithoutHiragana(string text) =>
        string.Concat(text.Where(c => c is not ((>= '\u3041' and <= '\u309F') or 'ー')));
}
