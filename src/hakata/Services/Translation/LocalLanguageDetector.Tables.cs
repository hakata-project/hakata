using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Hakata.Infrastructure;

public static partial class LocalLanguageDetector
{
    /// <summary>
    /// How cheap every letter trigram and frequent word is in each language of one script: the more often it stands
    /// there, the cheaper. The language that makes the whole text cheapest wins.
    /// </summary>
    /// <remarks>
    /// Assets/LanguageTables.txt has a line for a language: the script, the ISO code, then a cost and all trigrams of
    /// that cost, "_" being the edge of a word; after "words" a cost and all words of that cost. The cost is
    /// -20 * ln(share), counted over the sentences of tatoeba.org (CC BY 2.0 FR); greetings and thanks are free in their
    /// own languages. Bosnian, Croatian and Latin Serbian are too close and share the line "hr".
    /// </remarks>
    sealed class LanguageTable
    {
        const byte UnseenTrigramCost = 240;
        /// <summary>How much more than its rarest listed word a word costs a language that does not list it.</summary>
        const int UnseenWordExtraCost = 60;
        /// <summary>Only greetings and the few most frequent words of a language are this cheap: "the", "der", "и".</summary>
        const int SureWordCost = 60;
        const char WordEdge = '_';

        /// <summary>
        /// Languages that most texts are in, and Macedonian, which would else be taken for Bulgarian or Serbian. The others
        /// start with a cost, so that a short Russian phrase is not in doubt because of Tatar or Udmurt; a text of a
        /// sentence or two outweighs it.
        /// </summary>
        static readonly HashSet<string> CommonIsos =
        [
            "en", "de", "fr", "es", "pt", "it", "nl", "pl", "cs", "sk", "tr", "ro", "hu", "fi", "sv", "da", "no", "id", "vi",
            "ru", "uk", "be", "bg", "sr", "ar", "fa", "ur", "mk",
        ];
        const int RareLanguageCost = 100;

        /// <summary>
        /// Never certain. "hr" can as well be Bosnian or Latin Serbian. The tables of the others come from some hundreds
        /// of sentences: enough to keep such a text from its neighbour, but not to recognise the language.
        /// </summary>
        static readonly HashSet<string> UnsureIsos = ["hr", "haw", "ht", "ltg", "mg", "ps", "sm", "so", "xh", "yo", "zu"];

        // read on first use: a text in a script of its own needs none of them
        static readonly Lazy<LanguageTable> LatinTable = new(() => Load(ScriptFamily.Latin));
        static readonly Lazy<LanguageTable> CyrillicTable = new(() => Load(ScriptFamily.Cyrillic));
        static readonly Lazy<LanguageTable> ArabicTable = new(() => Load(ScriptFamily.Arabic));

        readonly ScriptFamily script;
        readonly CostStore trigrams = new();
        readonly CostStore words = new();
        readonly int[] startCosts;
        readonly byte[] unseenWordCosts;

        public static LanguageTable Latin => LatinTable.Value;
        public static LanguageTable Cyrillic => CyrillicTable.Value;
        public static LanguageTable Arabic => ArabicTable.Value;

        public bool IsUnsure(int language) => UnsureIsos.Contains(Isos[language]);

        /// <summary>A language can stand here twice: "no" has a line for Bokmål and one for Nynorsk.</summary>
        public string[] Isos { get; }

        LanguageTable(ScriptFamily script, List<string> lines)
        {
            this.script = script;
            Isos = new string[lines.Count];
            startCosts = new int[lines.Count];
            unseenWordCosts = new byte[lines.Count];
            for (var i = 0; i < lines.Count; i++)
                AddLanguage(i, lines[i]);
            trigrams.Pack();
            words.Pack();
        }

        void AddLanguage(int language, ReadOnlySpan<char> line)
        {
            var index = 0;
            byte cost = 0;
            byte rarestWordCost = 0;
            var isWord = false;
            foreach (var range in line.Split(' '))
            {
                var part = line[range];
                if (index == 1)
                    Isos[language] = part.ToString();
                if (index++ < 2) continue;

                if (part is "words" && !isWord) isWord = true;
                else if (char.IsAsciiDigit(part[0])) cost = byte.Parse(part);
                else if (isWord)
                {
                    words.Set(WordKey(part), language, cost);
                    rarestWordCost = Math.Max(rarestWordCost, cost);
                }
                else
                {
                    for (var i = 0; i < part.Length; i += 3)
                        trigrams.Set(Key(part[i], part[i + 1], part[i + 2]), language, cost);
                }
            }
            startCosts[language] = CommonIsos.Contains(Isos[language]) ? 0 : RareLanguageCost;
            unseenWordCosts[language] = (byte)Math.Min(byte.MaxValue, rarestWordCost + UnseenWordExtraCost);
        }

        static LanguageTable Load(ScriptFamily script)
        {
            using var stream = typeof(LanguageTable).Assembly.GetManifestResourceStream("hakata.Assets.LanguageTables.txt")!;
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith(script.ToString(), StringComparison.Ordinal))
                    lines.Add(line);
            }
            return new LanguageTable(script, lines);
        }

        static ulong Key(char a, char b, char c) => (ulong)a << 32 | (ulong)b << 16 | c;

        // FNV-1a: a word can be hashed while it is read, and the same word gives the same key in every run
        const ulong EmptyWordKey = 14695981039346656037;
        static ulong AddToWordKey(ulong key, char c) => (key ^ c) * 1099511628211;

        static ulong WordKey(ReadOnlySpan<char> word)
        {
            var key = EmptyWordKey;
            foreach (var c in word)
                key = AddToWordKey(key, c);
            return key;
        }

        /// <summary>
        /// Adds the cost of every trigram and word in <paramref name="token"/> to the sum of each language, and counts the
        /// words that each of them lists. Returns whether one of the words is typical of some language.
        /// </summary>
        /// <remarks>
        /// Only the differences between the sums count, so a trigram adds nothing to the languages that do not list it, and
        /// takes from the others what they save.
        /// </remarks>
        public bool AddCosts(ReadOnlySpan<char> token, Span<int> sums, Span<int> listedWords, ref int wordCount)
        {
            var wordKey = EmptyWordKey;
            var firstLetter = WordEdge;
            var hasSureWord = false;
            var beforePrevious = WordEdge;
            var previous = WordEdge;
            for (var i = 0; i <= token.Length; i++)
            {
                var current = i < token.Length && char.IsLetter(token[i]) ? char.ToLowerInvariant(token[i]) : WordEdge;
                if (previous != WordEdge)
                {
                    foreach (var listed in trigrams[Key(beforePrevious, previous, current)])
                        sums[listed.Language] += listed.Cost - UnseenTrigramCost;
                }

                if (current != WordEdge)
                {
                    if (firstLetter == WordEdge) firstLetter = current;
                    wordKey = AddToWordKey(wordKey, current);
                }
                else if (firstLetter != WordEdge)
                {
                    // names in another script do not count
                    if (Classify(new Rune(firstLetter)) == script) wordCount++;
                    var costs = words[wordKey];
                    if (!costs.IsEmpty)
                    {
                        for (var language = 0; language < sums.Length; language++)
                            sums[language] += unseenWordCosts[language];
                    }
                    foreach (var listed in costs)
                    {
                        var unseen = unseenWordCosts[listed.Language];
                        sums[listed.Language] += listed.Cost - unseen;
                        if (listed.Cost < unseen) listedWords[listed.Language]++;
                        hasSureWord |= listed.Cost <= SureWordCost;
                    }
                    wordKey = EmptyWordKey;
                    firstLetter = WordEdge;
                }
                beforePrevious = previous;
                previous = current;
            }
            return hasSureWord;
        }

        /// <summary>The cheapest language, and by how much it beats the next one: by 0 when nothing in the text was known.</summary>
        public (int Language, int Lead) Best(ReadOnlySpan<int> sums)
        {
            var best = 0;
            for (var i = 1; i < sums.Length; i++)
            {
                if (sums[i] + startCosts[i] < sums[best] + startCosts[best]) best = i;
            }
            return (best, Lead(sums, best, ownLanguages: null));
        }

        /// <summary>
        /// By how much <paramref name="best"/> beats every other language. When the user works with it, a language that
        /// the user does not work with counts as <see cref="OwnLanguageLead"/> further behind.
        /// </summary>
        public int Lead(ReadOnlySpan<int> sums, int best, IReadOnlySet<string>? ownLanguages)
        {
            var isOwn = ownLanguages?.Contains(Isos[best]) == true;
            var next = int.MaxValue;
            for (var i = 0; i < sums.Length; i++)
            {
                if (Isos[i] == Isos[best]) continue;
                var bonus = isOwn && !ownLanguages!.Contains(Isos[i]) ? OwnLanguageLead : 0;
                next = Math.Min(next, sums[i] + startCosts[i] + bonus);
            }
            return next - sums[best] - startCosts[best];
        }

        /// <summary>The first line of the language: where <see cref="KeepGaps"/> keeps its gap.</summary>
        public int FirstLine(int language) => Array.IndexOf(Isos, Isos[language]);

        /// <summary>
        /// Keeps for every language the most it was ever behind <paramref name="best"/>. A language with two lines, which
        /// stand next to each other, is as good as the better one.
        /// </summary>
        public void KeepGaps(ReadOnlySpan<int> sums, int best, Span<int> gaps)
        {
            for (var first = 0; first < sums.Length;)
            {
                var gap = int.MaxValue;
                var next = first;
                for (; next < sums.Length && Isos[next] == Isos[first]; next++)
                    gap = Math.Min(gap, sums[next] + startCosts[next] - sums[best] - startCosts[best]);
                gaps[first] = Math.Max(gaps[first], gap);
                first = next;
            }
        }
    }

    /// <summary>
    /// The costs of a key in the languages that list it. Most keys are in few languages, so a cost for every language
    /// would take many times the memory.
    /// </summary>
    sealed class CostStore
    {
        public readonly record struct Listed(byte Language, byte Cost);

        // while the tables are read, the costs of one key are a chain: they come language by language
        List<(Listed Listed, int Next)>? chains = [];
        /// <summary>The newest link of the chain of each key; after <see cref="Pack"/> start * 256 + count.</summary>
        readonly Dictionary<ulong, int> index = [];
        Listed[] packed = [];

        public ReadOnlySpan<Listed> this[ulong key] =>
            index.TryGetValue(key, out var range) ? packed.AsSpan(range >> 8, range & byte.MaxValue) : default;

        /// <summary>All keys of one language have to be set before those of the next.</summary>
        public void Set(ulong key, int language, byte cost)
        {
            var next = index.GetValueOrDefault(key, -1);
            var listed = new Listed((byte)language, cost);
            if (next >= 0 && chains![next].Listed.Language == language)
            {
                chains[next] = (listed, chains[next].Next);
                return;
            }
            index[key] = chains!.Count;
            chains.Add((listed, next));
        }

        /// <summary>Puts the costs of each key side by side: that is smaller, and much faster to read than a chain.</summary>
        public void Pack()
        {
            packed = new Listed[chains!.Count];
            var start = 0;
            foreach (var (key, newest) in index)
            {
                var end = start;
                for (var link = newest; link >= 0; link = chains[link].Next)
                    packed[end++] = chains[link].Listed;
                index[key] = start << 8 | (end - start);
                start = end;
            }
            chains = null;
            index.TrimExcess();
        }
    }

    /// <summary>
    /// The lead that makes a language certain enough for the callers (0.80). On interface texts of two programs in the
    /// common languages at most 0.4% of all texts get a confident wrong answer, without the languages of the user.
    /// </summary>
    const int ConfidentLead = 200;
    /// <summary>Below it the best language is hardly more than a guess: "ok", "bank".</summary>
    const int MinLead = 40;
    /// <summary>A text with only names needs more: names say little about the language around them, and can lead by 400.</summary>
    const int NamesOnlyLead = 500;
    /// <summary>What a language of the user gains over the others: a rival the user never works with is less likely.</summary>
    const int OwnLanguageLead = 80;
    /// <summary>
    /// A piece makes the text mixed when the language of the whole text is this much worse there than the best language of
    /// the piece. A short line with loan words, "Account geïnitialiseerd", is not that far from the language it is written
    /// in; a real message in another language is, even when that one is close to a relative and hardly leads.
    /// </summary>
    const int ForeignPieceGap = 500;

    const int PieceChars = 200;
    const int MaxPieces = 20;
    const int MaxReadChars = 400;
    const int MinListedWordsPercent = 25;

    /// <summary>
    /// Tells the languages of one script apart. Every line that is read is also judged on its own, a long one in pieces:
    /// when the language of the whole text is far behind the best one in one of them, the text is a message among code,
    /// logs or quotes, and the model decides.
    /// </summary>
    static bool ScoreByTable(
        ReadOnlySpan<char> text,
        LanguageTable table,
        bool isMixed,
        IReadOnlySet<string>? ownLanguages,
        out string iso,
        out double confidence)
    {
        Span<int> total = stackalloc int[table.Isos.Length];
        Span<int> piece = stackalloc int[table.Isos.Length];
        Span<int> listedWords = stackalloc int[table.Isos.Length];
        Span<int> gaps = stackalloc int[table.Isos.Length];
        var wordCount = 0;

        // of a very long text only the beginning of each piece is read, and the last piece is its very end
        var pieceCount = Math.Clamp(text.Length / PieceChars, 1, MaxPieces);
        var pieceStep = text.Length <= MaxPieces * MaxReadChars
            ? text.Length / pieceCount
            : (text.Length - MaxReadChars) / (pieceCount - 1);
        var pieceIndex = 0;
        var hasPlainWord = false;

        var pos = 0;
        var previousEnd = 0;
        while (TryNextToken(text, ref pos, out var token))
        {
            var start = pos - token.Length;
            var index = Math.Min(start / pieceStep, pieceCount - 1);
            if (index != pieceIndex || text[previousEnd..start].Contains('\n'))
            {
                ClosePiece(table, piece, total, gaps);
                pieceIndex = index;
            }
            previousEnd = pos;

            if (index < pieceCount - 1 && start - index * pieceStep >= MaxReadChars)
            {
                pos = (index + 1) * pieceStep;
                continue;
            }
            // a key, a version or a code with digits falls into letters that are short words of some language
            if (IsUrlOrEmail(token) || HasDigit(token)) continue;
            var hasSureWord = table.AddCosts(token[..Math.Min(token.Length, PieceChars)], piece, listedWords, ref wordCount);
            hasPlainWord = hasPlainWord || hasSureWord || IsPlainWord(token);
        }
        ClosePiece(table, piece, total, gaps);

        var (language, lead) = table.Best(total);
        iso = string.Empty;
        confidence = 0;
        // "iPhone 17 Pro Max": names say little about the language around them
        if (lead < (hasPlainWord ? MinLead : NamesOnlyLead)) return false;

        lead = table.Lead(total, language, ownLanguages);
        iso = table.Isos[language];
        confidence = 1 / (1 + Math.Pow(4, -(double)lead / ConfidentLead)); // 0.80 at ConfidentLead
        // a language without a table looks like the nearest one that has it, but shares few words with it
        var isUnknown = listedWords[language] * 100 < wordCount * MinListedWordsPercent;
        isMixed |= gaps[table.FirstLine(language)] >= ForeignPieceGap;
        if (isMixed || isUnknown || table.IsUnsure(language)) confidence = Math.Min(confidence, UnsureConfidence);
        return true;
    }

    static bool HasDigit(ReadOnlySpan<char> token)
    {
        foreach (var c in token)
        {
            if (char.IsAsciiDigit(c)) return true;
        }
        return false;
    }

    /// <summary>No capital letters, so hardly a name.</summary>
    static bool IsPlainWord(ReadOnlySpan<char> token)
    {
        var hasLetter = false;
        foreach (var c in token)
        {
            if (char.IsUpper(c)) return false;
            hasLetter |= char.IsLetter(c);
        }
        return hasLetter;
    }

    static void ClosePiece(LanguageTable table, Span<int> piece, Span<int> total, Span<int> gaps)
    {
        table.KeepGaps(piece, table.Best(piece).Language, gaps);
        for (var i = 0; i < piece.Length; i++)
            total[i] += piece[i];
        piece.Clear();
    }
}
