using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;

namespace Hakata.Services;

/// <summary>Word forms from Wikidata lexemes (CC0), written by tools/WordForms. One file per language with a line
/// "word[TAB form]*" for each word of which all forms are known, sorted ordinal.</summary>
static class WordForms
{
    // a language is unpacked on its first use and kept as text, a dictionary of all words would take far more memory
    static readonly ConcurrentDictionary<string, Lazy<string?>> Tables = new();

    /// <summary>The forms of a folded word that are not found by the word itself, or null when the word is not known.</summary>
    public static string[]? Find(string language, string word)
    {
        var table = Tables.GetOrAdd(language, l => new Lazy<string?>(() => Load(l))).Value;
        if (table is null) return null;

        // binary search over the lines; low and high are always starts of lines
        var low = 0;
        var high = table.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var start = table.AsSpan(0, middle).LastIndexOf('\n') + 1;
            var end = table.IndexOf('\n', middle);
            var line = table.AsSpan(start, end - start);
            var tab = line.IndexOf('\t');
            var order = word.AsSpan().SequenceCompareTo(tab < 0 ? line : line[..tab]);
            if (order == 0) return tab < 0 ? [] : line[(tab + 1)..].ToString().Split('\t');
            if (order < 0) high = start;
            else low = end + 1;
        }
        return null;
    }

    static string? Load(string language)
    {
        using var packed = typeof(WordForms).Assembly.GetManifestResourceStream($"hakata.Assets.WordForms.{language}.br");
        if (packed is null) return null;
        using var reader = new StreamReader(new BrotliStream(packed, CompressionMode.Decompress));
        return reader.ReadToEnd();
    }
}
