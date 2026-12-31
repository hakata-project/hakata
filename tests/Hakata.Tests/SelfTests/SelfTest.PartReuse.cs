using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>A later translation takes parts of an earlier one only when their borders are certain.</summary>
public partial class SelfTest
{
    // puts the code line of this paragraph in front of another one
    static string MoveMark(string answer, int number, int paragraph)
    {
        var mark = MarkLine(answer, number);
        return answer.Replace(mark + "\n", "").Replace($"de Paragraph {paragraph}.", $"{mark}\nde Paragraph {paragraph}.");
    }

    // every paragraph of ManyParagraphs is a unit with a code line of its own
    static string MarkLine(string answer, int paragraph) => CodeLine(answer, paragraph - 1);

    // ManyParagraphs(50) is kept in parts of 7 paragraphs: one begins at paragraph 15
    static string Misplaced(string answer, string fault) => fault switch
    {
        "forward" => MoveMark(answer, 15, 16),
        "backward" => MoveMark(answer, 15, 14),
        "two neighbours" => MoveMark(MoveMark(answer, 15, 16), 22, 23),
        "middle of a line" => answer.Replace(MarkLine(answer, 15) + "\n", "")
            .Replace("de Paragraph 15. ", $"de Paragraph 15. {MarkLine(answer, 15)} "),
        "merged lines" => answer.Replace($"\n\n{MarkLine(answer, 17)}\nde Paragraph 17.", " de Paragraph 17."),
        "dropped line" => Regex.Replace(answer, @"de Paragraph 17\..*\n\n", ""),
        "added line" => answer.Replace("de Paragraph 17.", "de A note of the model.\n\nde Paragraph 17."),
        "lost marker" => answer.Replace(MarkLine(answer, 15) + "\n", ""),
        _ => answer.Replace(MarkLine(answer, 15), MarkLine(answer, 15) + "\n" + MarkLine(answer, 15)),
    };

    [Theory]
    [InlineData("forward", 15)]
    [InlineData("backward", 15)]
    [InlineData("two neighbours", 22)]
    [InlineData("middle of a line", 15)]
    [InlineData("merged lines", 10)]
    [InlineData("dropped line", 10)]
    [InlineData("added line", 10)]
    [InlineData("lost marker", 10)]
    [InlineData("repeated marker", 10)]
    public Task Costs_Marks_AFaultOfTheModelIsNotKeptByALaterEdit(string fault, int editedParagraph)
    {
        var sent = 0;
        return WithMarks(Echo(answer =>
            {
                if (++sent > 1) return answer;
                var spoiled = Misplaced(answer, fault);
                Assert.NotEqual(answer, spoiled);
                return spoiled;
            }),
            async (vm, _, _, _) =>
            {
                var text = ManyParagraphs(50);
                await Translate(vm, text);
                var edited = text.Replace($"Paragraph {editedParagraph}. Some", $"Paragraph {editedParagraph}. Other");

                await Translate(vm, edited);

                Assert.Equal(Translated(edited), vm.OutputText);
            });
    }

    // the parts of an answer and what stands between them are the answer as it is shown
    [Fact]
    public void Costs_Marks_ThePartsOfAnyAnswerMakeUpWhatIsShown()
    {
        var marks = PartMarks.For(ManyParagraphs(60))!;
        var random = new Random(1);
        for (var run = 0; run < 500; run++)
        {
            var lines = marks.Text.Split('\n').ToList();
            for (var i = random.Next(8); i >= 0; i--)
            {
                var at = random.Next(lines.Count);
                var markAt = lines.FindIndex(at, line => line.StartsWith("[[", StringComparison.Ordinal));
                var mark = lines[Math.Max(markAt, 0)];
                switch (random.Next(6))
                {
                    case 0: lines.RemoveAt(at); break;
                    case 1: lines.Insert(at, mark); break;
                    case 2: lines[at] += " " + mark; break;
                    case 3: lines.Insert(at, "  " + mark + "  "); break;
                    case 4: lines[at] = mark + lines[at]; break;
                    default: lines.Insert(at, ""); break;
                }
            }
            var answer = string.Join(random.Next(2) == 0 ? "\n" : "\r\n", lines);

            var cut = marks.Cut(answer);

            Assert.NotNull(cut);
            Assert.Equal(marks.Show(answer), string.Concat(cut.Select(part => part.Translation + part.Gap)));
            Assert.Equal(ManyParagraphs(60), string.Join("", cut.Select((part, i) => part.Piece.Text + (i < cut.Count - 1 ? part.Piece.SeparatorAfter : ""))));
        }
    }

    // ---- no marker inside a sentence ---------------------

    // Where a sentence of the text ends: punctuation, a blank line, or between two items of a list
    static bool EndsSentenceThere(string before, string between) =>
        between.IndexOfAny(['.', '!', '?']) >= 0 || Regex.IsMatch(between, @"\n\s*\n") ||
        between.Contains('\n') && Regex.IsMatch(before + between, @"(?:^|\n) *- [^\n]*\n\s*- \z");

    // The words of every sentence, in the order they stand in the text. Marker lines have none.
    static List<List<Match>> SentencesOf(string text)
    {
        var words = Regex.Matches(text, @"(?<!\[\[\w*)\w+(?!\w*\]\])").ToList();
        var sentences = new List<List<Match>>();
        text = Regex.Replace(text, "[\u200B\uFEFF]", " "); // a line of them is blank, the places stay
        for (var i = 0; i < words.Count; i++)
        {
            var from = i > 0 ? words[i - 1].Index + words[i - 1].Length : 0;
            var between = text[from..words[i].Index];
            var lineStart = from == 0 ? 0 : text.LastIndexOf('\n', from - 1) + 1;
            if (sentences.Count == 0 || EndsSentenceThere(text[lineStart..from], Regex.Replace(between, @"\[\[\w{3}\]\]\n", "")))
                sentences.Add([]);
            sentences[^1].Add(words[i]);
        }
        return sentences;
    }

    // puts other words into the places of the words of every sentence; the lines and the punctuation stay
    static string Reordered(string text, Func<List<string>, List<string>> order)
    {
        var result = new StringBuilder();
        var copied = 0;
        foreach (var sentence in SentencesOf(text))
            foreach (var (place, word) in sentence.Zip(order(sentence.ConvertAll(word => word.Value))))
            {
                result.Append(text, copied, place.Index - copied).Append(word);
                copied = place.Index + place.Length;
            }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    // a model orders the words of a sentence in its own way, keeping the lines and the markers where they are
    static string Scrambled(string source) => Reordered(source, words => words.Select(word => "z" + word).Reverse().ToList());

    // sentences that cross the ends of their lines, every word told from all others
    static string HardWrapped()
    {
        var words = string.Join(" ", Enumerable.Range(1, 90).SelectMany(sentence =>
            Enumerable.Range(1, 9).Select(word => (word == 1 ? "W" : "w") + $"{sentence}x{word}" + (word == 9 ? "end." : "")))).Split(' ');
        return string.Join('\n', words.Chunk(7).Select(line => string.Join(' ', line)));
    }

    static Func<string, CancellationToken, Task<HttpResponseMessage>> ScrambledHandler() =>
        (body, _) =>
        {
            if (IsEditSecondRequest(body)) return Task.FromResult(TextAnswer("NONE"));
            if (IsEditFirstRequest(body))
            {
                var user = ContentOf(body, "user");
                var nonce = NonceOfRequest(body);
                var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                var missing = MissingCodesOf(user);
                return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code => $"[[{code}]]\n" + Scrambled(srcUnits[code])))));
            }
            return Task.FromResult(TextAnswer(Scrambled(SourceOf(body))));
        };

    [Theory]
    [InlineData("w3x4")]
    [InlineData("w45x4")]
    [InlineData("w88x4")]
    public Task Costs_Marks_ASentenceAcrossLinesStaysInOnePart(string edited) => WithMarks(
        ScrambledHandler(),
        async (vm, http, _, _) =>
        {
            var text = HardWrapped();
            Assert.InRange(text.Length, 4_500, 6_000);
            await Translate(vm, text);
            var changed = Regex.Replace(text, edited + @"\b", edited + "y");

            await Translate(vm, changed);

            Assert.Equal(Scrambled(changed), vm.OutputText);
            Assert.InRange(MissingTextOf(http.Bodies[^2]).Length, 1, 1_800);
        });

    // like HardWrapped, but no line ends where a sentence does
    static string WrappedOffTheSentences()
    {
        var words = HardWrapped().Split(' ', '\n');
        return string.Join(' ', words[..8]) + "\n" + string.Join('\n', words[8..].Chunk(9).Select(line => string.Join(' ', line)));
    }

    // a second page is pasted on the next line behind a first one that ends inside a sentence
    [Theory]
    [InlineData(false, 20_000)] // parts of one marked request
    [InlineData(true, 2_000)] // no line of the block ends a sentence, and it is longer than one request
    public Task Costs_Marks_APageAddedInsideASentenceIsTranslatedWithIt(bool isUnbroken, int threshold) => WithMarks(
        ScrambledHandler(),
        async (vm, _, _, _) =>
        {
            var lines = (isUnbroken ? WrappedOffTheSentences() : HardWrapped()).Split('\n');
            await Translate(vm, string.Join('\n', lines[..40]));

            await Translate(vm, string.Join('\n', lines));

            Assert.Equal(Scrambled(string.Join('\n', lines)), vm.OutputText);
        }, s => s.ChunkThreshold = threshold);

    // a page break left a blank line inside a sentence, and it is deleted
    [Fact]
    public Task Costs_Marks_ABlankLineDeletedInsideASentenceJoinsItAgain() => WithMarks(
        (body, _) => Task.FromResult(TextAnswer(Scrambled(SourceOf(body)))),
        async (vm, _, _, _) =>
        {
            var lines = HardWrapped().Split('\n');
            // a blank line that a border between two parts falls on
            var broken = Enumerable.Range(10, 40)
                .Where(cut => cut % 9 != 0) // a line that ends inside a sentence
                .Select(cut => string.Join('\n', lines[..cut]) + "\n\n" + string.Join('\n', lines[cut..]))
                .First(text => TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars).Any(piece => piece.SeparatorAfter == "\n\n"));
            await Translate(vm, broken);

            await Translate(vm, HardWrapped());

            Assert.Equal(Scrambled(HardWrapped()), vm.OutputText);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // no line ends a sentence
    public Task Costs_Marks_AWrappedTextOverTheLimitIsCutBetweenSentences(bool isUnbroken) => WithMarks(
        (body, _) => Task.FromResult(TextAnswer(Scrambled(SourceOf(body)))),
        async (vm, http, _, _) =>
        {
            var text = isUnbroken ? WrappedOffTheSentences() : HardWrapped();

            await Translate(vm, text);

            Assert.True(http.Bodies.Count > 1);
            Assert.Equal(Scrambled(text), vm.OutputText);
        }, s => s.ChunkThreshold = 2_000);

    // words that are told from all others, so that no chunk's text stands twice
    static readonly string[] NumberedWords = ["one{0}", "Two{0}", "three{0}", "Dr{0}.", "a{0}.", "1{0}.", "x{0}?", "yes{0}!", "{0}。", "字{0}。", "ไทย{0}", new string('y', 45) + "{0}", "- item{0}", "\"{0}"];
    static readonly string[] Betweens = [" ", " ", " ", " ", "", "\n", "\n", "\n\n", "\r\n", "  ", " \n", "  \n\n"];

    static string Some(Random random, IReadOnlyList<string> words, int count, int from = 0) => string.Concat(Enumerable.Range(from, count)
        .Select(i => string.Format(words[random.Next(words.Count)], i) + Betweens[random.Next(Betweens.Length)]));

    // what LongRun.Reuse leaves to be sent
    static List<string> Unfilled(IReadOnlyList<TextChunk> chunks, List<string> reusable)
    {
        var left = reusable.ToList();
        return chunks.Select(chunk => chunk.Text).Where(text => !left.Remove(text)).ToList();
    }

    // whatever a run got before it stopped, the next one finds it and cuts the rest the same way,
    // also when sentences are longer than a chunk
    [Fact]
    public void SplitAround_GoesOnAfterAnyChunkAsSplitDoes()
    {
        var random = new Random(3);
        for (var run = 0; run < 3_000; run++)
        {
            var text = Some(random, NumberedWords, random.Next(2, 60)).Trim();
            var max = random.Next(40, 120);
            var chunks = TextChunker.Split(text, max);

            for (var done = 0; done <= chunks.Count; done++)
            {
                var again = TextChunker.SplitAround(text, max, chunks.Take(done).Select(chunk => chunk.Text).ToList());

                Assert.True(chunks.SequenceEqual(again), $"run {run}, {done} done, max {max}: {text}");
            }
        }
    }

    // a chunk that was sent with markers left one part for every piece of it; its sentences are shorter than a chunk
    [Fact]
    public void SplitAround_GoesOnAfterAnyChunkThatLeftItsPieces()
    {
        var random = new Random(3);
        string[] words = ["one{0}", "Two{0}", "字{0}", "- item{0}", "Dr{0}.", "\"{0}"];
        for (var run = 0; run < 3_000; run++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 20))
                .Select(i => Some(random, words, random.Next(1, 6), from: i * 10).TrimEnd() + "." + Betweens[random.Next(Betweens.Length)])).Trim();
            var max = random.Next(100, 200);
            var chunks = TextChunker.Split(text, max);

            for (var done = 0; done <= chunks.Count; done++)
            {
                var parts = Enumerable.Range(0, done)
                    .SelectMany(i => TextChunker.SplitAtLines(chunks[i].Text, max / 4, TextChunker.LeadOf(chunks, i)))
                    .Select(part => part.Text)
                    .ToList();

                var sent = Unfilled(TextChunker.SplitAround(text, max, parts), parts);

                Assert.True(chunks.Skip(done).Select(chunk => chunk.Text).SequenceEqual(sent), $"run {run}, {done} done, max {max}: {text}");
            }
        }
    }

    [Theory]
    [InlineData("\n\n    AAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("First one.\n\n    AAAAAAAAAAAAAAAAAAAAAAAAA\n\nLast.")]
    [InlineData("    indented words that are longer than a chunk\n\tand more of them")]
    [InlineData("First.\n   \u200Band a line that is longer than one chunk. ")]
    [InlineData("  \n  \n  ")]
    public void Split_LeadingWhitespaceStaysWithItsUnit(string text)
    {
        var pieces = TextChunker.SplitAtLines(text, 10);
        foreach (var chunks in new[] { TextChunker.Split(text, 10), pieces, TextChunker.SplitAround(text, 10, pieces.Select(p => p.Text).ToList()) })
        {
            Assert.All(chunks, chunk => Assert.NotEqual("", chunk.Text));
            Assert.Equal(text, Reconstruct(chunks));
        }
    }

    [Fact]
    public Task Costs_AnIndentedLongLine_KeepsItsParagraphAndIndentation() => WithCosts(
        (body, _) => Task.FromResult(TextAnswer(SourceOf(body))),
        async (_, _, _, _, coordinator) =>
        {
            coordinator.MaxChunkChars = 20;
            var text = "First one.\n\n    " + new string('A', 50);

            var outcome = await coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(text, outcome.Entry.Output);
            var places = outcome.Entry.Parts!.Places;
            Assert.All(places, place => Assert.Equal(text.Substring(place.SourceStart, place.SourceLength),
                outcome.Entry.Output.Substring(place.OutputStart, place.OutputLength)));
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_AModelChangedDuringARunLeavesItOnOneModel()
    {
        AppSettings? running = null;
        return WithCosts((_, _) =>
            {
                running!.Providers[0].Model = "dear";
                return Task.FromResult(TextAnswer("Satz."));
            },
            async (_, http, _, settings, coordinator) =>
            {
                running = settings;

                await coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });

                Assert.Equal(3, http.Bodies.Count);
                Assert.All(http.Bodies, body => Assert.Contains("\"model\":\"cheap\"", body));
            }, LongTranslations, isMidnight: true);
    }

    [Fact]
    public Task Costs_AnotherTemperature_SendsEveryPartAgain() => WithCosts(Numbered(),
        async (vm, http, _, settings, _) =>
        {
            settings.Temperature = 0.1;
            await Translate(vm, LongText);
            settings.Temperature = 1.0;

            await Translate(vm, EditedSecondPart);

            Assert.Equal(6, http.Bodies.Count);
        }, LongTranslations, isMidnight: true);

    [Theory]
    [InlineData("他说。”", "“好。”", "他说。”“好。”")]
    [InlineData("他说。\"", "好。", "他说。\"好。")]
    [InlineData("（见 A）", "好。", "（见 A）好。")]
    [InlineData("He said.\u201D", "Then.", "He said.\u201D Then.")]
    public void Join_LooksAtTheCharacterBeforeAClosingMark(string first, string second, string expected)
    {
        var source = new List<TextChunk> { new("他说。”", ""), new("“好。”", "") };

        Assert.Equal(expected, TextChunker.Join([first, second], source));
    }

    static string Lines(int count, Func<int, string> line) => string.Join('\n', Enumerable.Range(1, count).Select(line));

    [Theory]
    [InlineData("- item {0} of a list without any punctuation")]
    [InlineData("    * item {0} of a list without any punctuation")]
    [InlineData("{0}. item of a numbered list without any punctuation")]
    [InlineData("{0}) item of a numbered list without any punctuation")]
    [InlineData("\u2022 item {0} of a list without any punctuation")]
    [InlineData("This line number {0} ends with a full stop.")]
    [InlineData("\"The number {0} is quoted here.\"")]
    [InlineData("**This bold sentence number {0} ends in front of the stars.**")]
    [InlineData("السطر رقم {0} ينتهي بعلامة استفهام؟")]
    [InlineData("یہ سطر نمبر {0} یہاں ختم ہوتی ہے۔")]
    [InlineData("पंक्ति संख्या {0} यहाँ समाप्त होती है।")]
    public void PartMarks_LinesThatEndASentenceOrAnItemAreCut(string line)
    {
        var pieces = TextChunker.SplitAtLines(Lines(100, i => string.Format(line, i)), TextChunker.MarkedPieceChars);

        Assert.All(pieces, piece => Assert.InRange(piece.Text.Length, 1, TextChunker.MarkedPieceChars));
    }

    [Theory]
    [InlineData("    var value{0} = Compute(first, second);")]
    [InlineData("a line number {0} that goes on in the next one,")]
    [InlineData("a heading number {0} without any punctuation:")]
    [InlineData("the year of line number {0} is 2024\nand more")]
    [InlineData("-{0} is a number and no item of a list")]
    // a dot behind a digit, as in a date
    [InlineData("Number {0} was due on the 12.\nMay of that year,")]
    // the next line goes on in lowercase
    [InlineData("Number {0} names some fruit, e.g.\napples and pears,")]
    [InlineData("Номер {0} появился в 2020 г.\nбыл и пропал,")]
    [InlineData("Number {0} has fruit, nuts etc.\n  (\"**and** so on\"),")]
    public void PartMarks_LinesThatMayBeInsideASentenceStayTogether(string line)
    {
        var text = Lines(100, i => string.Format(line, i));

        Assert.Equal(text, Assert.Single(TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars)).Text);
    }

    // a model can put the speaker first, so a quote and its speech tag are one sentence
    [Theory]
    [InlineData("\"Where are you going, number {0}?\"\nJohn asked.")]
    [InlineData("'Where to, number {0}?'\nJohn asked.")]
    [InlineData("「どこへ行くの、{0}？」\nと彼女は聞いた。")]
    [InlineData("“你去哪儿，{0}？”\n约翰问道。")]
    [InlineData("\"어디 가니 {0}?\"\n존이 물었다.")]
    [InlineData("«إلى أين {0}؟»\nسأل جون.")]
    [InlineData("„Wohin gehst du, Nummer {0}?“\nJohn fragte.")]
    public void PartMarks_AQuoteAndItsSpeechTagStayTogether(string lines)
    {
        var pieces = TextChunker.SplitAtLines(Lines(100, i => string.Format(lines, i)), TextChunker.MarkedPieceChars);

        Assert.True(pieces.Count > 1);
        Assert.All(pieces, piece => Assert.EndsWith(lines.Split('\n')[1], piece.Text));
    }

    [Fact]
    public void Split_KeepsQuoteAndSpeechTagTogetherWhenFallingBackToSentences()
    {
        // A lowercase continuation after the speech tag keeps the quote+tag glued into an oversized level-1 unit,
        // forcing CollectUnits into level 2 (SentenceBreakRegex). The lead sentence leaves room in chunk 1 for the
        // quote line alone, but not for the quote+tag pair together.
        const string enPair = "\"Where are you going?\"\nJohn asked.";
        var enLead = "A short lead sentence ends here."; // 32 chars; 32 + 1 + 22 = 55 <= 65, 32 + 1 + 34 = 67 > 65
        var enText = enLead + "\n" + enPair + "\n" + string.Join('\n', Enumerable.Range(1, 3).Select(i =>
            $"wrapped lowercase continuation {i} with extra words here."));
        var enChunks = TextChunker.Split(enText, maxChunkChars: 65);
        Assert.True(enChunks.Count > 1);
        Assert.Equal(enText, Reconstruct(enChunks));
        Assert.Contains(enChunks, c => c.Text.Contains(enPair, StringComparison.Ordinal));

        const string jaPair = "「どこへ行くの？」\nと彼女は聞いた。";
        var jaLead = new string('あ', 43) + "。"; // 44 chars; 44 + 9 = 53 <= 56, 44 + 18 = 62 > 56
        var jaText = jaLead + jaPair + "\nさらに続く長い説明文の行がここにもあり、まだ続いていきます。さらに続く長い説明文の行です。";
        var jaChunks = TextChunker.Split(jaText, maxChunkChars: 56);
        Assert.True(jaChunks.Count > 1);
        Assert.Equal(jaText, Reconstruct(jaChunks));
        Assert.Contains(jaChunks, c => c.Text.Contains(jaPair, StringComparison.Ordinal));

        // Consecutive quotes inside an oversized block may still split between the two quotes.
        var quoteLead = "A short preceding sentence that ends right here."; // 48 chars; 48 + 1 + 8 = 57 <= 58, 48 + 1 + 18 = 67 > 58
        var consecutive = quoteLead + "\n\"First?\"\n\"Second.\"\nlowercase follow up line right after the quotes and even more words.";
        var quoteChunks = TextChunker.Split(consecutive, maxChunkChars: 58);
        Assert.True(quoteChunks.Count > 1);
        Assert.Equal(consecutive, Reconstruct(quoteChunks));
        Assert.EndsWith("\"First?\"", quoteChunks[0].Text);
        Assert.StartsWith("\"Second.\"", quoteChunks[1].Text);

        // On the same line (no line break), a closing quote followed by narration still splits at the sentence end.
        var sameLine = "\"Short quote.\" Then he walked slowly down the corridor past closed doors."; // 14 + 1 + 58 = 73 > 60
        var sameLineChunks = TextChunker.Split(sameLine, maxChunkChars: 60);
        Assert.True(sameLineChunks.Count > 1);
        Assert.Equal(sameLine, Reconstruct(sameLineChunks));
        Assert.Equal("\"Short quote.\"", sameLineChunks[0].Text);
        Assert.Equal("Then he walked slowly down the corridor past closed doors.", sameLineChunks[1].Text);
    }

    [Fact]
    public void SplitAtLinesAtMost_BoundsUnitCountAndReconstructs()
    {
        var text = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"Sentence {i} ends here."));
        Assert.True(TextChunker.SplitAtLines(text, 1).Count > 5);

        var units = TextChunker.SplitAtLinesAtMost(text, maxUnits: 5);

        Assert.InRange(units.Count, 1, 5);
        Assert.Equal(text, Reconstruct(units));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextChunker.SplitAtLinesAtMost(text, maxUnits: 0));
    }

    // a play or a chat in German, where “ closes a quote
    [Theory]
    [InlineData("„Wo bist du, Nummer {0}?“")]
    [InlineData("„Nummer {0} ist hier.“")]
    public void PartMarks_GermanQuotesOnLinesOfTheirOwnAreSeparate(string line)
    {
        var text = Lines(100, i => string.Format(line, i));

        var pieces = TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars);

        Assert.True(pieces.Count > 1);
        Assert.Equal(text, Reconstruct(pieces));
    }

    // a finished text that the text holds inside a sentence is no part of it
    [Theory]
    [InlineData("Results", "the words go on and on Results and on ")]
    [InlineData("ขอบคุณครับ", "สวัสดีครับ ขอบคุณครับ สบายดีไหม ")]
    public void SplitAround_TakesNoTextFromTheMiddleOfASentence(string finished, string words)
    {
        var text = string.Concat(Enumerable.Repeat(words, 20)).Trim();
        foreach (var max in new[] { finished.Length, 20, 100 })
            Assert.Equal(TextChunker.Split(text, max), TextChunker.SplitAround(text, max, [finished]));
    }

    // the edited text was stopped after any chunk: the next run sends chunks that are missing and no other
    [Fact]
    public void SplitAround_AnEditedTextGoesOnAfterAnyChunk()
    {
        var random = new Random(5);
        string[] withoutEnds = ["one{0}", "Two{0}", "three{0}", "ไทย{0}", "字{0}", new string('y', 45) + "{0}", "item{0}"];
        var runs = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_PART_REUSE_SEEDS"), out var wanted) ? wanted * 3 : 1_000;
        for (var run = 0; run < runs; run++)
        {
            var words = run % 2 == 0 ? NumberedWords : withoutEnds;
            var earlier = Some(random, words, random.Next(2, 60)).Trim();
            var at = random.Next(earlier.Length + 1);
            var text = (random.Next(4) == 0 ? earlier : earlier[..at] + Some(random, words, random.Next(1, 5), from: 100) + earlier[at..]).Trim();
            var max = random.Next(40, 120);
            var kept = TextChunker.Split(earlier, max).Select(chunk => chunk.Text).ToList();
            var chunks = TextChunker.SplitAround(text, max, kept);
            Assert.Equal(text, Reconstruct(chunks));

            for (var done = 0; done <= chunks.Count; done++)
            {
                var reusable = chunks.Take(done).Select(chunk => chunk.Text).Concat(kept).ToList();

                var missing = Unfilled(chunks.Skip(done).ToList(), kept);
                var sent = Unfilled(TextChunker.SplitAround(text, max, reusable), reusable);

                // a text that the edit made stand twice can be taken for both places, so fewer can be sent
                var left = missing.ToList();
                Assert.True(sent.All(left.Remove),
                    $"run {run}, {done} of {chunks.Count} done, max {max}\n--- earlier\n{earlier}\n--- text\n{text}\n--- missing\n{string.Join("|", missing)}\n--- sent\n{string.Join("|", sent)}");
            }
        }
    }

    [Theory]
    [InlineData("First sentence here. \n\nSecond sentence here.", " \n\n")]
    [InlineData("First sentence here.  \nSecond sentence here.", "  \n")]
    [InlineData("a first line without end \t\r\n\r\nSecond sentence here.", " \t\r\n\r\n")]
    [InlineData("First sentence here.\u00A0\n  \nSecond sentence here.", "\u00A0\n  \n")]
    public void Split_SpacesAtTheEndOfALineAreSeparator(string text, string separator)
    {
        foreach (var chunks in new[] { TextChunker.Split(text, 30), TextChunker.SplitAtLines(text, 30) })
        {
            Assert.Equal(separator, chunks[0].SeparatorAfter);
            Assert.Equal(text, Reconstruct(chunks));
            // also the two spaces of a line break in Markdown stay at a join
            Assert.Equal(text, TextChunker.Join(chunks.Select(chunk => chunk.Text).ToList(), chunks));
        }
    }

    [Theory]
    [InlineData("정해진다.", "「민법」", " ")]
    [InlineData("It is in the", "漢字 form.", " ")]
    [InlineData("He left.", "王明 stayed.", " ")]
    [InlineData("他走了……", "然后呢。", "")]
    [InlineData("真的吗?", "是的。", "")]
    [InlineData("他说——", "然后呢。", "")]
    [InlineData("他说：", "iPhone很好。", "")]
    [InlineData("我喜欢 iPhone", "很好。", " ")]
    [InlineData("これはAI。", "そうです。", "")]
    [InlineData("The word for tea is 茶.", "It is read cha.", " ")]
    [InlineData("Чай по-китайски 茶,", "а читается «ча».", " ")]
    [InlineData("Tea is 茶!", "\"Cha\" is how it sounds.", " ")]
    [InlineData("他走了……", "“然后呢？”", "")]
    [InlineData("他走了……", "……然后呢。", "")]
    [InlineData("他说。”", "Then he left.", "")]
    public void Join_TheCharacterInFrontDecidesAboutTheSpace(string first, string second, string between)
    {
        var source = new List<TextChunk> { new("One.", " "), new("Two.", "") };

        Assert.Equal(first + between + second, TextChunker.Join([first, second], source));
    }

    // the rest of a line that a chunk begins with is no list item, however it looks
    [Fact]
    public Task Costs_Marks_TheRestOfACutLineIsNoListItem() => WithMarks(
        // the words of one number are one sentence, however its lines look
        (body, _) => Task.FromResult(TextAnswer(RandomEdits.Translation(SourceOf(body), 'y'))),
        async (vm, _, _, _) =>
        {
            var word = 0;
            string Sentence(int number, int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => $"w{++word}s{number}z")) + ".";
            var first = string.Join(' ', Enumerable.Range(100, 20).Select(number => Sentence(number, 9))) + " " + Sentence(150, 7);
            const string item = "- a1s7z a2s7z a3s7z";
            var text = $"{first} {item}\n- b1s7z b2s7z. " + string.Join(' ', Enumerable.Range(200, 17).Select(number => Sentence(number, 9)));
            await Translate(vm, text);

            await Translate(vm, text + "\n\n" + item);

            Assert.Equal("- ya3s7z ya2s7z ya1s7z", vm.OutputText.Split('\n')[^1]);
        }, s => s.ChunkThreshold = 3_000);

    // a line break at the end of a text is a separator, also behind a block that has no border
    [Fact]
    public void SplitAround_FindsAPieceInFrontOfALineBreakAtTheEnd()
    {
        var text = Lines(100, i => $"a line number {i} that goes on in the next one,") + "\n";
        var pieces = TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars);

        var found = TextChunker.SplitAround(text, 1_000, pieces.Select(piece => piece.Text).ToList());

        Assert.Equal("\n", Assert.Single(pieces).SeparatorAfter);
        Assert.Equal(pieces, found);
    }

    // a later run looks for every piece of an earlier one, whole lines or not
    [Fact]
    public void SplitAround_FindsThePiecesOfTextsKeptTogether()
    {
        var text = HardWrapped() + "\n\n" + HardWrapped().Replace("w", "v").Replace("W", "V") + "\n\n" + Lines(100, i => $"- item {i} of a list");
        var pieces = TextChunker.SplitAtLines(text, TextChunker.MarkedPieceChars);

        var found = TextChunker.SplitAround(text, text.Length, pieces.Select(piece => piece.Text).ToList());

        Assert.Equal(pieces, found);
    }

    [Theory]
    [InlineData("一二三四五六七八九十。”", "一二三四五六七八九十。”")]
    [InlineData("一二三四五六七八九十？！）", "一二三四五六七八九十？！）")]
    [InlineData("He said of it: \"yes.\"", "Then he went away.")]
    [InlineData("(It is all in brackets.)", "Then it went on.")]
    public void Split_AClosingMarkStaysWithItsSentence(string first, string second)
    {
        var space = first[0] < 128 ? " " : "";

        var chunks = TextChunker.Split(first + space + second, Math.Max(first.Length, second.Length) + 1);

        Assert.Equal([first, second], chunks.Select(chunk => chunk.Text));
    }

    // a form or a rule of thousands of the marks that may close a sentence
    [Fact]
    public void Split_ReadsALongRunOfClosingMarksOnce()
    {
        var text = "Sign here: " + new string('_', 100_000) + " " + new string('*', 100_000) + ". Thank you.";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        TextChunker.Split(text, 1_000);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
    }

    // ---- a line with nothing to translate is not sent ---------------------

    static readonly string Hidden = new('\u200B', 10);
    static readonly string Spaces = new(' ', 10);

    static HttpResponseMessage Translation(string body)
    {
        var source = SourceOf(body);
        Assert.False(string.IsNullOrWhiteSpace(TextRules.StripHidden(source)), "a request with nothing to translate");
        return TextAnswer(Translated(source));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // a line of spaces
    [InlineData(false, true, false)]
    public Task Costs_ALineWithNothingToTranslate_IsNotSent(bool atStart, bool atEnd, bool isHidden) => WithCosts(
        (body, _) => Task.FromResult(Translation(body)),
        async (_, http, history, _, coordinator) =>
        {
            var line = isHidden ? Hidden : Spaces;
            var before = atStart ? line + "\n\n" : "";
            var after = atEnd ? "\n\n" + line : "";

            // the window trims whitespace off the text, the coordinator takes it as it is
            var outcome = await coordinator.TranslateAsync(before + LongText + after, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(3, http.Bodies.Count);
            Assert.Equal((atStart ? "\n\n" : "") + Translated(LongText) + (atEnd ? "\n\n" + (isHidden ? "" : line) : ""), outcome.Entry.Output);
            Assert.Single(history.Entries);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_AFailureBehindALineWithNothingToTranslate_KeepsWhatIsPaid()
    {
        var sent = 0;
        return WithCosts((body, _) => Task.FromResult(++sent == 2
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : Translation(body)),
            async (vm, http, history, _, _) =>
            {
                await Translate(vm, Hidden + "\n\n" + LongText);
                Assert.True(vm.IsError);
                Assert.Equal("\n\nde First sentence of the text here.", Assert.Single(history.Entries).Output);

                await vm.TranslateAsync(); // what the Retry button runs

                Assert.Equal(4, http.Bodies.Count);
                Assert.Equal("\n\n" + Translated(LongText), vm.OutputText);
            }, LongTranslations, isMidnight: true);
    }

    [Fact]
    public Task Costs_AFailureOfTheFirstRequestBehindAHiddenLine_AddsNoEntryAndKeepsThePaidParts()
    {
        var sent = 0;
        return WithCosts((body, _) => Task.FromResult(++sent == 4
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : Translation(body)),
            async (vm, http, history, _, coordinator) =>
            {
                var text = Hidden + "\n\n" + LongText;
                await Translate(vm, text);

                // another version of the same text
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, _ => { }));
                Assert.Single(history.Entries);

                await Translate(vm, text.Replace("Second", "Another"));

                Assert.Equal(5, http.Bodies.Count);
                Assert.Equal("\n\n" + Translated(LongText.Replace("Second", "Another")), vm.OutputText);
            }, LongTranslations, isMidnight: true);
    }

    // ---- two answers joined inside a line ---------------------

    static Task JoinedAnswers(string source, int maxChunkChars, string answer, string expected) => WithCosts(
        (_, _) => Task.FromResult(TextAnswer(answer)),
        async (_, _, history, _, coordinator) =>
        {
            coordinator.MaxChunkChars = maxChunkChars;
            var shown = "";

            var outcome = await coordinator.TranslateAsync(source, "en", "de", QualityTier.Standard, soFar => shown = soFar);

            Assert.Equal(expected, outcome.Entry.Output);
            Assert.Equal(expected, shown);
            var places = outcome.Entry.Parts!.Places;
            Assert.All(places, place => Assert.Equal(answer, outcome.Entry.OriginalOutput.Substring(place.OutputStart, place.OutputLength)));
        }, s => { s.Transliteration = false; s.ChunkThreshold = 20; });

    const string ChineseSentences = "一二三四五六七八九十。一二三四五六七八九十。一二三四五六七八九十。";
    const string EnglishSentences = "Here is one sentence. Here is one sentence. Here is one sentence.";

    [Theory]
    [InlineData(ChineseSentences, "The end.", "The end. The end. The end.")] // to English
    [InlineData(ChineseSentences, "문장.", "문장. 문장. 문장.")] // to Korean
    [InlineData(ChineseSentences, "句子。", "句子。句子。句子。")]
    [InlineData(EnglishSentences, "句子。", "句子。句子。句子。")] // to Chinese
    [InlineData(EnglishSentences, "ぶんです", "ぶんですぶんですぶんです")]
    [InlineData(EnglishSentences, "Ein Satz.", "Ein Satz. Ein Satz. Ein Satz.")]
    public Task Costs_AnswersJoinedAtASentence_AreSpacedByTheLanguageOfTheTranslation(string source, string answer, string expected) =>
        JoinedAnswers(source, source == ChineseSentences ? 15 : 25, answer, expected);

    [Theory]
    [InlineData("seventeen eighteen nineteen", "字", "字字字")] // cut between words
    [InlineData("seventeen eighteen nineteen", "ab", "ab ab ab")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123", "ab", "ababab")] // cut inside a word
    // Chinese and Japanese have no spaces: a cut there is not inside a word
    [InlineData("一二三四五六七八九十一二三四五六七八九十一二三四五六七八九十", "went home", "went home went home went home")]
    [InlineData("ひらがなのぶんしょうはつづくよどこまでもひらがなのぶんしょう", "went home", "went home went home went home")]
    [InlineData("abcdefghij字字字字字字字字字字klmnopqrst", "ab", "ab ab ab")]
    public Task Costs_AnswersJoinedInsideALine(string source, string answer, string expected) =>
        JoinedAnswers(source, 10, answer, expected);

    // hidden characters on a blank line between two chunks are not written into the translation
    [Fact]
    public Task Costs_AnswersJoinedOverAHiddenLineHaveNoHiddenCharacter() =>
        JoinedAnswers("Here is one sentence.\n\u200B\u202E\u001B\nHere is one sentence.", 25, "Ein Satz.", "Ein Satz.\n\nEin Satz.");

    [Fact]
    public Task Costs_PartsJoinedWithAnotherSpacing_AreReadRightAfterARestart()
    {
        var sent = 0;
        return WithRestarts((_, _) => Task.FromResult(TextAnswer($"Satz{++sent}.")),
            async (start, http, _) =>
            {
                const string first = "甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌亥天地玄黄。";
                const string second = "宇宙洪荒日月盈昃辰宿列张寒来暑往秋收冬藏闰余成岁律吕。";
                const string third = "云腾致雨露结为霜金生丽水玉出昆冈剑号巨阙珠称夜光果。";
                await Translate(start().Vm, first + second + third);
                var vm = start().Vm;

                await Translate(vm, first + second.Replace("宇宙", "世界") + third);

                Assert.Equal(4, http.Bodies.Count);
                Assert.Equal("Satz1. Satz4. Satz3.", vm.OutputText);
                await Translate(start().Vm, first + third);
                Assert.Equal(4, http.Bodies.Count);
            });
    }

    // ---- random edits of long texts ---------------------

    // Many edits, layouts, restarts, failures and faults of the model, the same for the same seed.
    // HAKATA_PART_REUSE_SEEDS raises the number of seeds, HAKATA_PART_REUSE_START moves the first one.
    [Fact]
    public async Task Costs_Marks_AfterRandomEditsEveryLineIsTranslatedOnce()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_PART_REUSE_SEEDS"), out var wanted) ? wanted : 25;
        var first = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_PART_REUSE_START"), out var from) ? from : 0;
        for (var seed = first; seed < first + seeds; seed++)
            await new RandomEdits(seed).Run();
    }

    /// <summary>
    /// Every word of a text carries the number of its sentence, as in <c>w12s3z</c>. The model puts the words of a
    /// sentence in reverse order over their places, across the lines: a sentence that is sent in two requests comes out
    /// different from one sent in one. A sentence ends where its number does, at its punctuation or at a blank line.
    ///
    /// What may be wrong after a translation: only what the model itself dropped, merged or added. Such a fault changes the
    /// number of lines, so no marker of that answer is trusted and the answer is one part. That part is right to reuse, or
    /// to show, only while the text holds its whole source; the fault is then still there. Every faulty answer carries a
    /// tag, so that the test can tell it from a sound one. Faults of markers alone change no line and excuse nothing.
    /// One answer never drops and adds a line at once: the number of lines would not show that.
    /// </summary>
    sealed class RandomEdits(int seed)
    {
        const string Tag = @" ?~f(\d+)";

        sealed class Document(List<string> lines)
        {
            public List<string> Lines = lines;
            public List<string> Cut = []; // the pages that are not pasted yet
            public string NewLine = "\n";
            public readonly List<List<string>> Versions = [];
        }

        readonly Random random = new(seed);
        readonly List<(string Source, string Translation, string Right)> faults = [];
        readonly List<string> log = [];
        int numbers;
        int requestsUntilTrouble = -1;
        bool isStop;
        bool isTroubled;
        bool stepIsLocal;
        bool stepReuseEdited;

        public Task Run()
        {
            var isMidnight = random.Next(4) != 0;
            return WithRestarts(Answer, async (start, http, settings) =>
            {
                var isLocal = random.Next(4) == 0;
                settings.ChunkThreshold = Pick(2_000, 3_000, 20_000);
                settings.TranslateOnlyChangedCloud = random.Next(2) == 0;
                settings.TranslateOnlyChangedLocal = random.Next(2) == 0;
                if (isLocal)
                {
                    settings.Providers[0].BaseUrl = LocalUrl;
                    settings.LocalChunkThreshold = Pick(900, 1_500, 2_500);
                }
                log.Add(isMidnight ? "midnight" : "stable");
                var documents = new[] { new Document(NewDocument(isLocal)), new Document(NewDocument(isLocal)) };
                using var secondHttp = new HttpClient(http, disposeHandler: false);
                var api = new OpenAiCompatibleProvider(secondHttp, settings);
                TranslationCoordinator? second = null;
                var launch = Started();
                try
                {
                    for (var step = 0; step < 10; step++)
                    {
                        var document = documents[random.Next(4) == 0 ? 1 : 0];
                        for (var edits = random.Next(3); edits > 0; edits--) Edit(document, settings, isLocal);
                        if (random.Next(5) == 0)
                        {
                            if (isLocal) settings.TranslateOnlyChangedLocal = !settings.TranslateOnlyChangedLocal;
                            else settings.TranslateOnlyChangedCloud = !settings.TranslateOnlyChangedCloud;
                            log.Add($"onlyChanged={(isLocal ? settings.TranslateOnlyChangedLocal : settings.TranslateOnlyChangedCloud)}");
                        }
                        if (random.Next(5) == 0)
                        {
                            launch = Started();
                            log.Add("restart");
                        }

                        var text = string.Join(document.NewLine, document.Lines).Trim();
                        if (TextRules.HasNothingToTranslate(text)) continue;
                        stepIsLocal = isLocal;
                        stepReuseEdited = isMidnight && (isLocal ? settings.TranslateOnlyChangedLocal : settings.TranslateOnlyChangedCloud);
                        var trouble = random.Next(5);
                        requestsUntilTrouble = trouble < 2 ? random.Next(3) : -1;
                        isStop = trouble == 0;
                        isTroubled = false;
                        // another window on the same history; only the first one has a Stop button
                        var isSecond = !isStop && random.Next(4) == 0;
                        log.Add($"translate {(document == documents[0] ? 'A' : 'B')} ({text.Length}){(isSecond ? " in the second window" : "")}");
                        var where = $"seed {seed}, step {step}: {string.Join(", ", log)}";

                        string output;
                        if (isSecond)
                        {
                            second ??= new TranslationCoordinator(api, settings, launch.History) { IsMidnight = isMidnight };
                            var shown = "";
                            try
                            {
                                output = (await second.TranslateAsync(text, "en", "de", QualityTier.Standard, soFar => shown = soFar)).Entry.Output;
                            }
                            catch (Exception) when (isTroubled)
                            {
                                output = shown;
                            }
                        }
                        else
                        {
                            launch.Vm.InputText = text;
                            var run = launch.Vm.TranslateAsync();
                            if (isStop)
                            {
                                await UntilTrue(() => isTroubled || run.IsCompleted);
                                if (isTroubled) launch.Vm.StopCommand.Execute(null);
                            }
                            await run;
                            await launch.Vm.WhenIdleAsync();
                            if (!isTroubled) Assert.False(launch.Vm.IsError, $"{where}: {launch.Vm.Status}");
                            output = launch.Vm.OutputText;
                        }

                        log.Add(isTroubled ? isStop ? "stopped" : "failed" : "done");
                        Check(output, text, Prefix(settings.Temperature), isTroubled, where);
                        CheckPlaces(launch.History, where);
                        document.Versions.Add([.. document.Lines]);
                    }
                }
                finally
                {
                    second?.Dispose();
                }

                Launch Started()
                {
                    second?.Dispose();
                    second = null;
                    var started = start();
                    started.Coordinator.MaxChunkChars = null;
                    return started;
                }
            }, isMidnight: isMidnight);
        }

        // what is shown after a stop or a failure is the beginning of the translation
        void Check(string output, string text, char prefix, bool isPartial, string where)
        {
            output = output.Replace("\r", "");
            text = text.Replace("\r", "");
            foreach (var group in Regex.Matches(output, Tag).GroupBy(tag => int.Parse(tag.Groups[1].Value)))
            {
                var (source, translation, right) = faults[group.Key];
                var held = Regex.Matches(text, Regex.Escape(source.Trim())).Count;
                Assert.True(group.Count() <= held, $"{where}: a faulty answer is shown that the text does not hold:\n{translation}\n---\n{output}");

                for (var i = 0; i < group.Count(); i++)
                {
                    var at = output.IndexOf(translation.Trim(), StringComparison.Ordinal);
                    // a stop can leave the beginning of a faulty answer on the screen
                    if (isPartial && at < 0) return;
                    Assert.True(at >= 0, $"{where}: a part of a faulty answer is shown:\n{translation}\n---\n{output}");
                    var replacement = right.TrimEnd();
                    // what stands in front of the first word belongs to the answer too: its indentation, never a space
                    // inside a line, and the blank lines it begins with, as after a dropped first line. A join takes
                    // those away, so they are there only when the answer begins the output.
                    var lead = translation[..translation.IndexOf(translation.Trim(), StringComparison.Ordinal)];
                    var from = at;
                    if (lead.Contains('\n') && output[..at] == lead) from = 0;
                    else
                    {
                        replacement = replacement.TrimStart('\n');
                        while (from > 0 && output[from - 1] is ' ') from--;
                        if (from > 0 && output[from - 1] != '\n') from = at;
                    }
                    var after = at + translation.Trim().Length;
                    // behind a non-Chinese ending of a faulty answer (the tag, a note, or a Latin line exposed by dropping the last Chinese line),
                    // a join writes a space that the sound answer would not get
                    if (Regex.IsMatch(translation.TrimEnd(), @"[\x20-\x7E]$") && Regex.IsMatch(replacement.TrimEnd(), "[。？！”]$") &&
                        after < output.Length && output[after] == ' ') after++;
                    output = output[..from] + replacement + output[after..];
                }
            }
            var (expected, actual) = (Lines(Translation(text, prefix, splitListItems: true)), Lines(output));
            if (isPartial)
            {
                if (expected.StartsWith(actual.TrimEnd(), StringComparison.Ordinal)) return;
            }
            // Line breaks behind the last word of an answer are shown as the model wrote them, a marker it moved to the
            // end of its answer leaves one. So the output may end with more of them than the text, never with fewer.
            else if (actual.StartsWith(expected, StringComparison.Ordinal) && actual[expected.Length..].All(c => c == '\n')) return;

            var (wanted, got) = (expected.Split('\n'), actual.Split('\n'));
            var first = 0;
            while (first < wanted.Length && first < got.Length && wanted[first] == got[first]) first++;
            string Around(string[] lines) => string.Join('\n', lines.Skip(first - 2).Take(6));
            Assert.Fail($"{where}: wrong from line {first + 1}\n--- expected\n{Around(wanted)}\n--- actual\n{Around(got)}");
        }

        // the history cuts source and translation into pairs that belong together
        void CheckPlaces(History history, string where)
        {
            foreach (var entry in history.SnapshotEntries())
            {
                if (entry.Parts is not { } parts) continue;
                foreach (var place in parts.Places)
                {
                    var source = entry.Source.Substring(place.SourceStart, place.SourceLength);
                    var output = entry.OriginalOutput.Substring(place.OutputStart, place.OutputLength);
                    if (output.Contains("~f")) continue;
                    var prefix = Regex.IsMatch(output, @"\by\w") ? 'y' : 'z';
                    Assert.True(Lines(Translation(source, prefix, splitListItems: true)).Trim() == Lines(output).Trim(),
                        $"{where}: a stored pair does not match\n--- source\n{source}\n--- translation\n{output}");
                }
            }
        }

        static string Lines(string text) =>
            string.Join('\n', TextRules.StripHidden(text).Replace("\r", "").Split('\n').Select(line => line.TrimEnd()));

        static char Prefix(double temperature) => temperature > 0.5 ? 'y' : 'z';

        internal static string Translation(string source, char prefix, bool splitListItems = false)
        {
            var words = Regex.Matches(source, @"(?<!\[\[\w*)\w+(?!\w*\]\])").ToList();
            var plain = Regex.Replace(source, "[\u200B\uFEFF]", " "); // a line of them is blank, the places stay
            var result = new StringBuilder();
            var copied = 0;
            var sentence = new List<Match>();
            var number = "";
            var end = 0;
            foreach (var word in words)
            {
                var between = Regex.Replace(plain[end..word.Index], @"\[\[\w{3}\]\]\r?\n", "");
                var its = Regex.Match(word.Value, @"s(\d+)z?$").Groups[1].Value;
                // a quote and the speech tag on its next line are one sentence
                var isEnded = between.IndexOfAny(['.', '!', '?', '。', '？']) >= 0 && !Regex.IsMatch(between, @"^\?""\r?\n *$");
                var isNextListItem = splitListItems && sentence.Count > 0 && between.Contains('\n')
                    && LineStartsListItem(plain, end - 1) && LineStartsListItem(plain, word.Index);
                if (its != number || isEnded || isNextListItem || Regex.IsMatch(between, @"\n\s*\n"))
                    Flush();
                sentence.Add(word);
                number = its;
                end = word.Index + word.Length;
            }
            Flush();
            return TextRules.StripHidden(result.Append(source, copied, source.Length - copied).ToString());

            static bool LineStartsListItem(string text, int at)
            {
                var lineStart = text.LastIndexOf('\n', at) + 1;
                var lineEnd = text.IndexOf('\n', at);
                var line = lineEnd < 0 ? text[lineStart..] : text[lineStart..lineEnd];
                return TextChunker.ListItemRegex().IsMatch(line);
            }

            void Flush()
            {
                for (var i = 0; i < sentence.Count; i++)
                {
                    result.Append(source, copied, sentence[i].Index - copied).Append(prefix).Append(sentence[^(i + 1)].Value);
                    copied = sentence[i].Index + sentence[i].Length;
                }
                sentence.Clear();
            }
        }

        Task<HttpResponseMessage> Answer(string body, CancellationToken ct)
        {
            var isFirstEdit = IsEditFirstRequest(body);
            var isSecondEdit = IsEditSecondRequest(body);
            if (stepIsLocal || !stepReuseEdited)
            {
                Assert.False(isFirstEdit, "unexpected B1 edit request when edit reuse is off or local");
                Assert.False(isSecondEdit, "unexpected R4 edit request when edit reuse is off or local");
            }
            var prefix = Prefix(JsonDocument.Parse(body).RootElement.GetProperty("temperature").GetDouble());

            if (isSecondEdit)
            {
                if (requestsUntilTrouble >= 0 && requestsUntilTrouble-- == 0)
                {
                    isTroubled = true;
                    return Task.FromResult(isStop
                        ? HangingSse(Delta("NO"))
                        : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                }
                return Task.FromResult(random.Next(10) switch
                {
                    0 => TextAnswer("GARBAGE"),
                    1 => TextAnswer("[[zzz]]\nUnknown."),
                    2 => TextAnswer("NONE."),
                    _ => TextAnswer("NONE"),
                });
            }

            if (isFirstEdit)
            {
                var user = ContentOf(body, "user");
                var nonce = NonceOfRequest(body);
                var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                var missing = MissingCodesOf(user);
                var b1Answer = string.Join("\n\n", missing.Select(code => $"[[{code}]]\n" + Translation(srcUnits[code], prefix, splitListItems: true)));
                if (requestsUntilTrouble >= 0 && requestsUntilTrouble-- == 0)
                {
                    isTroubled = true;
                    return Task.FromResult(isStop
                        ? HangingSse(Delta(b1Answer[..random.Next(Math.Max(1, b1Answer.Length))]))
                        : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                }
                if (missing.Count > 0 && random.Next(8) == 0) b1Answer = "NONE"; // exercise B1 validation fallback
                return Task.FromResult(TextAnswer(b1Answer));
            }

            var sent = SourceOf(body);
            Assert.False(TextRules.HasNothingToTranslate(sent), "a request with nothing to translate");
            if (stepIsLocal || !stepReuseEdited)
                Assert.False(sent.Split('\n').Any(line => IsMarkLine(line.TrimEnd('\r'))), "unexpected part mark when edit reuse is off or local");
            var answer = Translation(sent, prefix, splitListItems: true);
            if (requestsUntilTrouble >= 0 && requestsUntilTrouble-- == 0)
            {
                isTroubled = true;
                return Task.FromResult(isStop
                    ? HangingSse(Delta(answer[..random.Next(answer.Length)]))
                    : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }
            if (sent.Split('\n').Any(line => IsMarkLine(line.TrimEnd('\r'))) && random.Next(2) == 0) answer = Spoiled(sent, answer, prefix);
            return Task.FromResult(TextAnswer(answer));
        }

        string Spoiled(string sent, string answer, char prefix)
        {
            var lines = answer.Replace("\r", "").Split('\n').ToList();
            var isFaulty = random.Next(3) == 0;
            if (isFaulty) SpoilLines(lines);
            if (!isFaulty || random.Next(2) == 0)
                for (var i = random.Next(3); i >= 0; i--) SpoilMarkers(lines);

            var spoiled = string.Join('\n', lines);
            if (isFaulty)
            {
                var source = Regex.Replace(sent.Replace("\r", ""), @"\[\[\w{3}\]\]\n", "");
                faults.Add((source, Regex.Replace(spoiled, @"\[\[\w{3}\]\](\n|$)?", ""), Translation(source, prefix, splitListItems: true)));
            }
            return spoiled;
        }

        void SpoilLines(List<string> lines)
        {
            var words = Indexes(lines, line => !IsMarkLine(line) && !TextRules.HasNothingToTranslate(line));
            var at = words[random.Next(words.Count)];
            var next = words.FirstOrDefault(i => i > at);
            var fault = random.Next(3);
            if (fault == 0 && words.Count > 1) lines.RemoveAt(at);
            else if (fault == 1 && next > 0 && !lines.Skip(at).Take(next - at).Any(IsMarkLine))
            {
                lines[at] += " " + lines[next].TrimStart();
                lines.RemoveRange(at + 1, next - at);
            }
            else lines.Insert(at, $"zA znote {faults.Count} zof zthe zmodel.");

            words = Indexes(lines, line => !IsMarkLine(line) && !TextRules.HasNothingToTranslate(line));
            lines[words[random.Next(words.Count)]] += $" ~f{faults.Count}";
        }

        void SpoilMarkers(List<string> lines)
        {
            var marks = Indexes(lines, IsMarkLine);
            if (marks.Count == 0) return;
            var at = marks[random.Next(marks.Count)];
            var mark = lines[at];
            switch (random.Next(8))
            {
                case 0: lines.RemoveAt(at); break;
                case 6: lines[at] = "[[" + mark[2] + mark[3] + (mark[4] == 'a' ? "b" : "a") + "]]"; break; // mistyped
                case 7: lines.Insert(random.Next(lines.Count), "[[qqq]]"); break; // made up
                case 1: lines.Insert(random.Next(lines.Count), mark); break;
                case 2:
                    var other = marks[random.Next(marks.Count)];
                    (lines[at], lines[other]) = (lines[other], mark);
                    break;
                case 3:
                    lines.RemoveAt(at);
                    lines.Insert(Math.Clamp(at + Pick(-3, -2, -1, 1, 2, 3), 0, lines.Count), mark);
                    break;
                case 4: // all of them by the same number of lines
                    var offset = Pick(-2, -1, 1, 2);
                    foreach (var i in offset < 0 ? marks : marks.AsEnumerable().Reverse())
                    {
                        var moved = lines[i];
                        lines.RemoveAt(i);
                        lines.Insert(Math.Clamp(i + offset, 0, lines.Count), moved);
                    }
                    break;
                default:
                    var spaced = Indexes(lines, line => !IsMarkLine(line) && line.Trim().Contains(' '));
                    if (spaced.Count == 0) return;
                    lines.RemoveAt(at);
                    var line = spaced[random.Next(spaced.Count)];
                    if (line > at) line--;
                    var space = lines[line].TrimEnd().LastIndexOf(' ');
                    lines[line] = lines[line].Insert(space, mark);
                    break;
            }
        }

        static List<int> Indexes(List<string> lines, Func<string, bool> wanted) =>
            Enumerable.Range(0, lines.Count).Where(i => wanted(lines[i])).ToList();

        T Pick<T>(params T[] values) => values[random.Next(values.Length)];

        string NewLine(string start = "", int words = 0)
        {
            var sentence = ++numbers;
            var filler = Enumerable.Range(0, words > 0 ? words : random.Next(4, 30))
                .Select(_ => Pick("some", "words", "of", "the", "text", "here") + $"s{sentence}z");
            return $"{start}Lines{sentence}z {string.Join(' ', filler)}{(random.Next(5) == 0 ? "" : ".")}";
        }

        // paragraphs wrapped at a fixed width, as in a PDF: sentences go over the ends of the lines
        List<string> WrappedSentences()
        {
            var lines = new List<string>();
            var isEnded = true;
            for (var paragraphs = random.Next(1, 4); paragraphs > 0; paragraphs--)
            {
                var words = Enumerable.Range(0, random.Next(10, 50)).SelectMany(_ =>
                {
                    var number = ++numbers;
                    var sentence = Enumerable.Range(0, random.Next(3, 15)).Select(_ => $"w{++numbers}s{number}z").ToArray();
                    // a few begin in lowercase or end in a digit, after which no new sentence is certain
                    if (random.Next(5) > 0) sentence[0] = "W" + sentence[0][1..];
                    if (random.Next(8) == 0) sentence[^1] = sentence[^1].TrimEnd('z');
                    // never two in a row without an end: together they can be longer than a chunk, which cuts inside one
                    isEnded = !isEnded || random.Next(8) > 0;
                    if (isEnded) sentence[^1] += Pick(".", ".", "?", "!");
                    return sentence;
                });
                lines.AddRange(words.Chunk(random.Next(5, 12)).Select(line => string.Join(' ', line)));
                lines.Add("");
            }
            return lines;
        }

        // Chinese without spaces between the sentences, wrapped behind a comma or a full stop
        List<string> ChineseSentences()
        {
            var lines = new List<string>();
            for (var paragraphs = random.Next(1, 4); paragraphs > 0; paragraphs--)
            {
                var words = Enumerable.Range(0, random.Next(10, 50)).SelectMany(_ =>
                {
                    var number = ++numbers;
                    var sentence = Enumerable.Range(0, random.Next(3, 15)).Select(_ => $"字{++numbers}s{number}z，").ToArray();
                    sentence[^1] = sentence[^1].TrimEnd('，') + Pick("。", "。", "？", "。”");
                    return sentence;
                });
                lines.AddRange(words.Chunk(random.Next(3, 10)).Select(line => string.Concat(line)));
                lines.Add("");
            }
            return lines;
        }

        string LongLine() => string.Join(' ', Enumerable.Range(0, random.Next(30, 50)).Select(_ => NewLine(words: 8)));

        // short phrases that come back in one text
        List<string> NewDocument(bool isLocal)
        {
            var lines = Layout();
            for (var i = random.Next(8); i > 0; i--)
                lines.Insert(random.Next(lines.Count + 1), Pick("Thankss0z yous0z.", "Resultss0z", "Yess0z."));
            if (isLocal) KeepSentencesWithinChunks(lines);
            return lines;
        }

        // Keeps multi-line sentences (quote + speech tag, wrapped lines) separated from neighboring unended lines so
        // ordinary chunking does not have to cut inside a sentence when local chunk thresholds are small.
        static void KeepSentencesWithinChunks(List<string> lines)
        {
            static bool EndsSentence(string line)
            {
                var t = line.TrimEnd();
                return t.Length > 0 && ".!?。？".Contains(t[^1]) && !(t.Length >= 2 && t[^1] == '.' && char.IsDigit(t[^2]));
            }

            static bool IsWrapped(string line) => Regex.IsMatch(line, @"\b[wW]\d+s\d+z?\b");

            static string SentenceAt(string line, bool last)
            {
                var matches = Regex.Matches(line, @"s(\d+)z?");
                if (matches.Count == 0) return "";
                return (last ? matches[^1] : matches[0]).Groups[1].Value;
            }

            // 1. Keep quote + "John asked." pairs separated from an unended line before or a lowercase line after
            for (var i = 0; i + 1 < lines.Count; i++)
            {
                if (!lines[i].TrimEnd().EndsWith("?\"", StringComparison.Ordinal)) continue;
                if (!Regex.IsMatch(lines[i + 1].Trim(), @"^Johns(\d+)z askeds\1z\.$")) continue;

                if (i > 0 && !TextRules.HasNothingToTranslate(lines[i - 1]) && !EndsSentence(lines[i - 1]))
                {
                    lines.Insert(i, "");
                    i++;
                }
                if (i + 2 < lines.Count && !TextRules.HasNothingToTranslate(lines[i + 2]))
                {
                    var first = lines[i + 2].EnumerateRunes().FirstOrDefault(Rune.IsLetterOrDigit);
                    if (Rune.IsLower(first))
                        lines.Insert(i + 2, "");
                }
            }

            // 2. Break before a new sentence when the previous unended run switches wrapped/unwrapped style or gets long
            var unendedChars = 0;
            var prevLastSentence = "";
            var prevWrapped = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (TextRules.HasNothingToTranslate(lines[i]))
                {
                    unendedChars = 0;
                    prevLastSentence = "";
                    continue;
                }
                var curFirst = SentenceAt(lines[i], last: false);
                var curWrapped = IsWrapped(lines[i]);
                if (unendedChars > 0 && prevLastSentence.Length > 0 && curFirst.Length > 0 && prevLastSentence != curFirst &&
                    (curWrapped != prevWrapped || unendedChars + lines[i].Length > 350))
                {
                    lines.Insert(i, "");
                    unendedChars = 0;
                    prevLastSentence = "";
                    continue;
                }
                var endAt = lines[i].LastIndexOfAny(['.', '!', '?', '。', '？']);
                if (endAt >= 0 && !(lines[i][endAt] == '.' && endAt > 0 && char.IsDigit(lines[i][endAt - 1])))
                    unendedChars = lines[i].Length - 1 - endAt;
                else
                    unendedChars += lines[i].Length + 1;
                prevLastSentence = SentenceAt(lines[i], last: true);
                prevWrapped = curWrapped;
            }

            // 3. Inside a single long line (e.g. LongLine), ensure no run without sentence-ending punctuation exceeds local chunk size
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Length <= 300) continue;
                var words = Regex.Matches(line, @"\w+");
                if (words.Count < 2) continue;
                var sb = new StringBuilder(line.Length + 16);
                var copied = 0;
                var lastEnd = 0;
                var prevSentence = "";
                var prevEnd = 0;
                var changed = false;
                foreach (Match w in words)
                {
                    var m = Regex.Match(w.Value, @"s(\d+)z?$");
                    var curSentence = m.Success ? m.Groups[1].Value : "";
                    var between = line[prevEnd..w.Index];
                    var endIdx = between.LastIndexOfAny(['.', '!', '?', '。', '？']);
                    if (endIdx >= 0 && !(between[endIdx] == '.' && prevEnd + endIdx > 0 && char.IsDigit(line[prevEnd + endIdx - 1])))
                        lastEnd = prevEnd + endIdx + 1;
                    else if (prevSentence.Length > 0 && curSentence.Length > 0 && prevSentence != curSentence && w.Index - lastEnd > 300)
                    {
                        sb.Append(line, copied, prevEnd - copied).Append('.');
                        copied = prevEnd;
                        lastEnd = prevEnd;
                        changed = true;
                    }
                    prevSentence = curSentence;
                    prevEnd = w.Index + w.Length;
                }
                if (changed)
                {
                    sb.Append(line, copied, line.Length - copied);
                    lines[i] = sb.ToString();
                }
            }
        }

        // lines of one text: blank ones are empty, so that edits can move them like the others
        List<string> Layout()
        {
            var layout = random.Next(9);
            if (layout == 8) return ChineseSentences();
            if (layout > 5) return WrappedSentences();
            var lines = new List<string>();
            var size = random.Next(8, 30);
            for (var i = 0; i < size; i++)
                switch (layout)
                {
                    case 0: lines.AddRange([NewLine(), ""]); break; // paragraphs
                    case 1: lines.Add(NewLine()); break; // no blank lines
                    case 2: lines.AddRange([NewLine("- "), NewLine("    - ")]); break; // an indented list
                    case 3: // paragraphs wrapped by hand
                        for (var j = random.Next(2, 6); j > 0; j--) lines.Add(NewLine());
                        lines.Add("");
                        break;
                    case 4: lines.AddRange([i % 9 == 4 ? LongLine() : NewLine(), ""]); break; // lines over 1,500 characters
                    default: // lines with nothing to translate
                        lines.AddRange([NewLine(), "", Pick("\u200B", "\uFEFF", "", "   "), ""]);
                        break;
                }
            if (layout == 5 || random.Next(5) == 0) lines.InsertRange(0, [Pick("\u200B\u200B\u200B", "\uFEFF"), ""]);
            if (layout == 5 || random.Next(5) == 0) lines.AddRange(["", new string('\u200B', random.Next(1, 40))]);
            // quotes with their speech tags, behind a line that ends a sentence: each pair is one short unit
            for (var i = random.Next(8); i > 0; i--)
            {
                var sentence = ++numbers;
                lines.InsertRange(random.Next(lines.Count + 1), ["Thankss0z yous0z.",
                    $"\"Wheres{sentence}z ares{sentence}z yous{sentence}z goings{sentence}z?\"", $"Johns{sentence}z askeds{sentence}z."]);
            }
            return lines;
        }

        void Edit(Document document, AppSettings settings, bool isLocal)
        {
            var lines = document.Lines;
            var at = random.Next(lines.Count);
            var kind = Pick("edit", "edit", "insert", "delete", "move", "duplicate", "blank line", "join paragraphs",
                "indent", "cut pages", "paste a page", "paste a page", "put in front", "line ends", "spaces at the end", "temperature", "older version");
            log.Add($"{kind} {at}");
            switch (kind)
            {
                case "edit":
                    // behind a word, which is then one more word of its sentence
                    var places = Regex.Matches(lines[at], @"(?<=s(\d+)z?)[ ，]");
                    if (places.Count == 0) lines[at] = NewLine();
                    else
                    {
                        var place = places[random.Next(places.Count)];
                        lines[at] = lines[at].Insert(place.Index, $"{place.Value}changed{++numbers}s{place.Groups[1].Value}z");
                    }
                    break;
                case "insert": lines.InsertRange(at, random.Next(2) == 0 ? [NewLine()] : [NewLine(), ""]); break;
                case "delete" when lines.Count > 3: lines.RemoveAt(at); break;
                case "move":
                    var line = lines[at];
                    lines.RemoveAt(at);
                    lines.Insert(random.Next(lines.Count + 1), line);
                    break;
                case "duplicate": lines.Insert(random.Next(lines.Count + 1), lines[at]); break;
                case "blank line": lines.Insert(at, ""); break;
                case "join paragraphs":
                    var blank = Indexes(lines, each => each.Length == 0);
                    if (blank.Count > 0 && lines.Count > 3) lines.RemoveAt(blank[random.Next(blank.Count)]);
                    break;
                case "indent":
                    var longest = Enumerable.Range(0, lines.Count).MaxBy(i => lines[i].Length);
                    var indented = random.Next(2) == 0 ? longest : at;
                    lines[indented] = "    " + lines[indented];
                    break;
                case "cut pages" when lines.Count > 4:
                    var rest = random.Next(2, lines.Count - 1);
                    document.Cut = [.. lines.Skip(rest), .. document.Cut];
                    lines.RemoveRange(rest, lines.Count - rest);
                    break;
                case "paste a page":
                    if (document.Cut.Count == 0) lines.AddRange(random.Next(2) == 0 ? [NewLine()] : WrappedSentences());
                    else
                    {
                        var page = random.Next(1, document.Cut.Count + 1);
                        lines.AddRange(document.Cut.Take(page));
                        document.Cut.RemoveRange(0, page);
                    }
                    break;
                case "put in front": lines.InsertRange(0, random.Next(2) == 0 ? [NewLine()] : [NewLine(), ""]); break;
                case "line ends": document.NewLine = document.NewLine == "\n" ? "\r\n" : "\n"; break;
                case "spaces at the end": lines[at] += Pick(" ", "  "); break;
                case "temperature": settings.Temperature = settings.Temperature > 0.5 ? 0.2 : 1.0; break;
                case "older version" when document.Versions.Count > 0:
                    document.Lines = [.. document.Versions[random.Next(document.Versions.Count)]];
                    break;
            }
            if (isLocal) KeepSentencesWithinChunks(document.Lines);
        }
    }
}
