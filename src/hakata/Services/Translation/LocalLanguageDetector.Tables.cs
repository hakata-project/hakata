using System;
using System.Collections.Generic;
using System.Globalization;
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
        /// start with a cost, so that a short Russian phrase is not in doubt because of Tatar or Chuvash; a text of a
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
        static readonly HashSet<string> UnsureIsos = ["hr", "haw", "ht", "mg", "ps", "sm", "so", "xh", "yo", "zu"];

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

        static char FoldLetter(char c) => c == '\u0130' ? 'i' : char.ToLowerInvariant(c);

        static bool TryMarkSeen(Span<ulong> seen, ulong key)
        {
            const int maxProbes = 8;
            var mask = seen.Length - 1;
            var start = (int)(key & (ulong)mask);
            for (var p = 0; p < maxProbes; p++)
            {
                var slot = (start + p) & mask;
                var existing = seen[slot];
                if (existing == key)
                    return false;
                if (existing == 0)
                {
                    seen[slot] = key;
                    return true;
                }
            }
            seen[start] = key;
            return true;
        }

        /// <summary>
        /// Adds the cost of every trigram and word in <paramref name="token"/> to the per-piece and whole-text sums of each
        /// language, and counts the words that each of them lists. Returns whether one of the words is typical of some language.
        /// </summary>
        /// <remarks>
        /// Only the differences between the sums count, so a trigram adds nothing to the languages that do not list it, and
        /// takes from the others what they save.
        /// </remarks>
        public bool AddCosts(
            ReadOnlySpan<char> token,
            Span<int> pieceSums,
            Span<int> totalSums,
            Span<int> listedWords,
            Span<ulong> seenPiece,
            Span<ulong> seenTotal,
            ref int wordCount,
            out bool scoredAny)
        {
            var hasSureWord = false;
            scoredAny = false;
            var i = 0;
            while (i < token.Length)
            {
                while (i < token.Length && !char.IsLetter(token[i]))
                    i++;
                if (i >= token.Length) break;

                var wordStart = i;
                var wordKey = EmptyWordKey;
                var firstLetter = FoldLetter(token[i]);
                while (i < token.Length)
                {
                    var c = token[i];
                    if (IsNonSpacingMark(c))
                    {
                        i++;
                        continue;
                    }
                    if (!char.IsLetter(c)) break;
                    wordKey = AddToWordKey(wordKey, FoldLetter(c));
                    i++;
                }
                var wordEnd = i;
                var seenKey = wordKey == 0 ? 1UL : wordKey;
                var addToPiece = TryMarkSeen(seenPiece, seenKey);
                var addToTotal = TryMarkSeen(seenTotal, seenKey);
                if (addToPiece)
                    scoredAny = true;

                if (addToPiece || addToTotal)
                {
                    var beforePrevious = WordEdge;
                    var previous = WordEdge;
                    for (var j = wordStart; j < wordEnd; j++)
                    {
                        var c = token[j];
                        if (IsNonSpacingMark(c))
                            continue;
                        var current = FoldLetter(c);
                        if (previous != WordEdge)
                        {
                            foreach (var listed in trigrams[Key(beforePrevious, previous, current)])
                            {
                                var delta = listed.Cost - UnseenTrigramCost;
                                if (addToPiece) pieceSums[listed.Language] += delta;
                                if (addToTotal) totalSums[listed.Language] += delta;
                            }
                        }
                        beforePrevious = previous;
                        previous = current;
                    }
                    if (previous != WordEdge)
                    {
                        foreach (var listed in trigrams[Key(beforePrevious, previous, WordEdge)])
                        {
                            var delta = listed.Cost - UnseenTrigramCost;
                            if (addToPiece) pieceSums[listed.Language] += delta;
                            if (addToTotal) totalSums[listed.Language] += delta;
                        }
                    }
                }

                // names in another script do not count
                if (Classify(new Rune(firstLetter)) == script) wordCount++;
                var costs = words[wordKey];
                if ((addToPiece || addToTotal) && !costs.IsEmpty)
                {
                    for (var language = 0; language < pieceSums.Length; language++)
                    {
                        var unseen = unseenWordCosts[language];
                        if (addToPiece) pieceSums[language] += unseen;
                        if (addToTotal) totalSums[language] += unseen;
                    }
                }
                foreach (var listed in costs)
                {
                    var unseen = unseenWordCosts[listed.Language];
                    if (addToPiece || addToTotal)
                    {
                        var delta = listed.Cost - unseen;
                        if (addToPiece) pieceSums[listed.Language] += delta;
                        if (addToTotal) totalSums[listed.Language] += delta;
                        hasSureWord |= listed.Cost <= SureWordCost;
                    }
                    if (listed.Cost < unseen) listedWords[listed.Language]++;
                }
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
        Span<ulong> seenTotal = stackalloc ulong[512];
        Span<ulong> seenPiece = stackalloc ulong[256];
        var wordCount = 0;

        // of a very long text only the beginning of each piece is read, and the last piece is its very end
        var pieceCount = Math.Clamp(text.Length / PieceChars, 1, MaxPieces);
        var pieceStep = text.Length <= MaxPieces * MaxReadChars
            ? text.Length / pieceCount
            : (text.Length - MaxReadChars) / (pieceCount - 1);
        var pieceIndex = 0;
        var pieceSplitAt = -1;
        var pieceHasScore = false;
        var hasPlainWord = false;

        var pos = 0;
        var previousEnd = 0;
        while (TryNextToken(text, ref pos, out var token, out var start))
        {
            var index = pieceCount > 1 ? Math.Min(start / pieceStep, pieceCount - 1) : 0;
            var hasNewline = text[previousEnd..start].Contains('\n');
            var splitLongSingleLine = pieceHasScore && pieceSplitAt >= 0 && start >= pieceSplitAt;
            if (index != pieceIndex || hasNewline || splitLongSingleLine)
            {
                if (pieceHasScore)
                {
                    ClosePiece(table, piece, gaps, seenPiece);
                    pieceHasScore = false;
                }
                pieceIndex = index;
                pieceSplitAt = splitLongSingleLine ? int.MaxValue : -1;
            }
            previousEnd = pos;

            if (index < pieceCount - 1 && start - index * pieceStep >= MaxReadChars)
            {
                pos = (index + 1) * pieceStep;
                continue;
            }

            var endsSentence = EndsSentence(token);
            // a key, a version or a code with digits falls into letters that are short words of some language
            if (!IsIgnoredToken(token) && !HasDigit(token))
            {
                var len = Math.Min(token.Length, PieceChars);
                if (len < token.Length && len > 0 && char.IsHighSurrogate(token[len - 1]))
                    len--;
                var workToken = token[..len];
                if (NeedsFormC(workToken))
                    workToken = workToken.ToString().Normalize(NormalizationForm.FormC).AsSpan();
                var hasSureWord = table.AddCosts(workToken, piece, total, listedWords, seenPiece, seenTotal, ref wordCount, out var scoredAny);
                if (scoredAny)
                {
                    if (pieceSplitAt < 0 && !endsSentence)
                    {
                        var pieceLimit = index < pieceCount - 1
                            ? Math.Min((index + 1) * pieceStep, index * pieceStep + MaxReadChars)
                            : text.Length;
                        pieceSplitAt = FindUnpunctuatedSplitPoint(text, start, pieceLimit);
                    }
                    pieceHasScore = true;
                }
                hasPlainWord = hasPlainWord || hasSureWord || IsPlainWord(workToken);
            }

            if (endsSentence && pieceHasScore)
            {
                ClosePiece(table, piece, gaps, seenPiece);
                pieceHasScore = false;
                pieceSplitAt = -1;
            }
        }
        if (pieceHasScore)
            ClosePiece(table, piece, gaps, seenPiece);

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

    static int FindUnpunctuatedSplitPoint(ReadOnlySpan<char> text, int segmentStart, int limit)
    {
        Span<int> tokenStarts = stackalloc int[200];
        Span<int> tokenOffsets = stackalloc int[200];
        var tokenCount = 0;
        var pos = segmentStart;
        var prevEnd = segmentStart;
        var proseChars = 0;
        while (TryNextToken(text, ref pos, out var token, out var start))
        {
            if (start >= limit)
                break;
            if (start > prevEnd && text[prevEnd..start].Contains('\n'))
                break;
            prevEnd = pos;

            if (!IsIgnoredToken(token) && !HasDigit(token))
            {
                if (tokenCount < tokenStarts.Length)
                {
                    tokenStarts[tokenCount] = start;
                    tokenOffsets[tokenCount] = proseChars;
                    tokenCount++;
                }
                proseChars += (proseChars > 0 ? 1 : 0) + Math.Min(token.Length, PieceChars);
            }

            if (EndsSentence(token))
                break;
        }
        if (proseChars < 100)
            return int.MaxValue;

        var target = proseChars / 2;
        for (var i = 1; i < tokenCount; i++)
        {
            if (tokenOffsets[i] >= target)
                return tokenStarts[i];
        }
        return int.MaxValue;
    }

    static bool IsNonSpacingMark(char c) =>
        c >= '\u0300' && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    static bool NeedsFormC(ReadOnlySpan<char> token)
    {
        var hasComposableMark = false;
        for (var i = 0; i < token.Length; i++)
        {
            var c = token[i];
            if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < token.Length && char.IsLowSurrogate(token[i + 1]))
                    i++;
                else
                    return false;
                continue;
            }
            if (c is '\uFFFE' or '\uFFFF')
                return false;
            if (hasComposableMark) continue;
            // Arabic tashkeel (vowel/cantillation marks other than U+0653..U+0655 maddah/hamza) never compose in FormC.
            if (c is (>= '\u064B' and <= '\u0652') or (>= '\u0656' and <= '\u065F') or '\u0670')
                continue;
            if (IsNonSpacingMark(c))
                hasComposableMark = true;
        }
        return hasComposableMark;
    }

    static bool EndsSentence(ReadOnlySpan<char> token)
    {
        var end = token.Length - 1;
        while (end >= 0 && token[end] is '"' or '\'' or ')' or ']' or '}' or '»' or '”' or '“' or '’' or '‘')
            end--;
        return end >= 0 && token[end] is '.' or '!' or '?' or ';' or '؟' or '؛' or '۔' or '…';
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

    static void ClosePiece(LanguageTable table, Span<int> piece, Span<int> gaps, Span<ulong> seenPiece)
    {
        table.KeepGaps(piece, table.Best(piece).Language, gaps);
        piece.Clear();
        seenPiece.Clear();
    }
}
