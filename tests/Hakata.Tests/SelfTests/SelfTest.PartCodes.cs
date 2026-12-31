using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>A random code line before every unit of a marked request says where the answer can be cut.</summary>
public partial class SelfTest
{
    static List<string> CodesIn(string marked) => marked.Split('\n').Where(IsMarkLine).Select(line => line[2..5]).ToList();

    // the code line in front of the unit, counted from 0, of the answer
    static string CodeLine(string answer, int unit) => answer.Split('\n').Where(IsMarkLine).ElementAt(unit);

    static int Checksum(string code) =>
        code.Select((c, i) => (i + 1) * "abcdefghjkmnpqrstuvwxyz23456789".IndexOf(c)).Sum() % 31;

    static string Rejoined(List<(TextChunk Piece, string Translation, string Gap)> cut) =>
        string.Concat(cut.Select((part, i) => part.Piece.Text + (i < cut.Count - 1 ? part.Piece.SeparatorAfter : "")));

    static void AssertNoCodeLine(PartMarks marks, string shown)
    {
        foreach (var code in CodesIn(marks.Text))
            Assert.DoesNotContain($"[[{code}]]", shown, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the request ---------------------

    [Fact]
    public Task PartCodes_EveryUnitBeginsWithItsOwnCodeLine() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(30);

            await Translate(vm, text);

            var source = SourceOf(http.Bodies[0]);
            var codes = CodesIn(source);
            Assert.Equal(30, codes.Count);
            Assert.Equal(30, codes.Distinct().Count());
            Assert.Equal(string.Join("\n\n", text.Split("\n\n").Select((paragraph, i) => $"[[{codes[i]}]]\n{paragraph}")), source);
            Assert.Contains($"Each part of the text begins with its own code line, such as [[{codes[0]}]]. " +
                "Copy each code line unchanged on its own line directly before the translation of its part. " +
                "The codes have no order; never invent, repeat or drop one.", ContentOf(http.Bodies[0], "system"));
        });

    // changing one character or swapping two different ones breaks the checksum: it gives no other code
    [Fact]
    public void PartCodes_HaveAChecksumAsTheirThirdCharacter()
    {
        for (var run = 0; run < 100; run++)
        {
            var codes = CodesIn(PartMarks.For(ManyParagraphs(60))!.Text);

            Assert.All(codes, code =>
            {
                Assert.Matches("^[a-hjkmnp-z2-9]{3}$", code);
                Assert.Equal(0, Checksum(code));
            });
        }
    }

    [Fact]
    public void PartCodes_DoNotOccurInTheText()
    {
        // every code the text can have, but for those that begin with a
        var all = from a in "bcdefghjkmnpqrstuvwxyz23456789"
                  from b in "abcdefghjkmnpqrstuvwxyz23456789"
                  from c in "abcdefghjkmnpqrstuvwxyz23456789"
                  select $"{a}{b}{c}";
        var taken = string.Join(' ', all.Where(code => Checksum(code) == 0)).ToUpperInvariant();
        var text = ManyParagraphs(20) + "\n\n" + taken;

        var codes = CodesIn(PartMarks.For(text)!.Text);

        Assert.NotEmpty(codes);
        Assert.All(codes, code => Assert.StartsWith("a", code));
    }

    // three characters give 961 codes: short units are joined when a text has more
    [Theory]
    [InlineData(961)]
    [InlineData(962)]
    [InlineData(4_000)]
    public void PartCodes_AreNeverMoreThanThereAre(int lines)
    {
        var text = string.Join('\n', Enumerable.Range(1, lines).Select(i => $"- item {i}"));

        var marks = PartMarks.For(text)!;
        var cut = marks.Cut(Translated(marks.Text));

        var codes = CodesIn(marks.Text);
        Assert.InRange(codes.Count, 200, 961);
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.Equal(text, string.Join('\n', marks.Text.Split('\n').Where(line => !IsMarkLine(line))));
        Assert.Equal(marks.Units, cut.Select(part => part.Piece));
    }

    [Theory]
    [InlineData("short", "https://api.example.com/v1")]
    [InlineData("one paragraph", "https://api.example.com/v1")]
    [InlineData("local", LocalUrl)]
    public Task PartCodes_ATextThatIsNotMarkedIsSentAsItIs(string kind, string url) => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = kind switch
            {
                "short" => ManyParagraphs(7),
                "one paragraph" => string.Concat(Enumerable.Repeat("This is a sentence of the paragraph. ", 60)).Trim(),
                _ => ManyParagraphs(10),
            };

            await Translate(vm, text);

            var body = Assert.Single(http.Bodies);
            var user = ContentOf(body, "user");
            var fence = user[1..user.IndexOf('>')];
            Assert.Equal(Prompts.SourceRecord(text, "de", fence), user);
            Assert.DoesNotContain("code line", body);
        }, s => { s.Providers[0].BaseUrl = url; s.ChunkThreshold = 20_000; s.LocalChunkThreshold = 20_000; if (kind == "local") s.TranslateOnlyChangedLocal = true; });

    [Fact]
    public void PartCodes_ALineEndingInAYearIsNoPartOfTheListBehindIt()
    {
        var units = TextChunker.SplitAtLines("The plan runs until 2024.\n- The first step\n- The second step", 1);

        Assert.Equal(["The plan runs until 2024.", "- The first step", "- The second step"], units.Select(unit => unit.Text));
    }

    // ---- bad answers ---------------------

    // ManyParagraphs(30): units are paragraphs, parts begin at paragraphs 8, 15, 22 and 29
    static (PartMarks Marks, string Text, string Answer) Marked()
    {
        var text = ManyParagraphs(30);
        var marks = PartMarks.For(text)!;
        return (marks, text, Translated(marks.Text));
    }

    static List<int> FirstParagraphs(List<(TextChunk Piece, string Translation, string Gap)> cut) =>
        cut.Select(part => int.Parse(Regex.Match(part.Piece.Text, @"^Paragraph (\d+)").Groups[1].Value)).ToList();

    [Fact]
    public void PartCodes_ASoundAnswerIsCutAtEveryPart()
    {
        var (marks, text, answer) = Marked();

        var cut = marks.Cut(answer);

        Assert.Equal(Enumerable.Range(1, 30), FirstParagraphs(cut));
        Assert.Equal(text, Rejoined(cut));
        Assert.Equal(Translated(text), marks.Show(answer));
    }

    [Theory]
    [InlineData("[[ {0} ]]")]
    [InlineData("[[{1}]]")]
    public void PartCodes_SpacesInTheBracketsAndCapitalsAreTolerated(string form)
    {
        var (marks, text, answer) = Marked();
        answer = Regex.Replace(answer, @"\[\[(\w{3})\]\]",
            mark => string.Format(form, mark.Groups[1].Value, mark.Groups[1].Value.ToUpperInvariant()));

        Assert.Equal(30, marks.Cut(answer).Count);
        Assert.Equal(Translated(text), marks.Show(answer));
    }

    // a code of a unit beside the border of paragraph 15 is wrong
    [Theory]
    [InlineData(13, false)]
    [InlineData(15, false)]
    [InlineData(13, true)]
    [InlineData(15, true)]
    public void PartCodes_AMistypedCodeMakesTheBordersBesideItUntrusted(int unit, bool isSwapped)
    {
        var (marks, text, answer) = Marked();
        var code = CodeLine(answer, unit)[2..5];
        var wrong = !isSwapped ? code[..2] + (code[2] == 'a' ? 'b' : 'a')
            : code[0] != code[1] ? $"{code[1]}{code[0]}{code[2]}" : $"{code[0]}{code[2]}{code[1]}";
        if (wrong == code) wrong = "a" + code[1..2] + (code[2] == 'a' ? 'b' : 'a');
        answer = answer.Replace($"[[{code}]]", $"[[{wrong}]]");

        Assert.Equal(Enumerable.Range(1, 30).Except([unit, unit + 1, unit + 2]), FirstParagraphs(marks.Cut(answer)));
        Assert.Equal(Translated(text), marks.Show(answer));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("twice")]
    [InlineData("repeated elsewhere")]
    [InlineData("repeated in front")]
    [InlineData("in mid-line")]
    [InlineData("exchanged")]
    [InlineData("units exchanged across it")] // the counts of lines stay
    public void PartCodes_AWrongCodeOfAPartLeavesItsBorderOut(string fault)
    {
        var (marks, text, answer) = Marked();
        var mark = CodeLine(answer, 14); // in front of paragraph 15
        answer = fault switch
        {
            "missing" => answer.Replace(mark + "\n", ""),
            "twice" => answer.Replace(mark, mark + "\n" + mark),
            "repeated elsewhere" => answer + "\n" + mark,
            "repeated in front" => mark + "\n" + answer,
            "in mid-line" => answer.Replace("\n\n" + mark + "\n", " " + mark + "\n\n"),
            "units exchanged across it" => Exchanged(answer, CodeLine(answer, 12), mark),
            _ => answer.Replace(mark, "@").Replace(CodeLine(answer, 21), mark).Replace("@", CodeLine(answer, 21)),
        };

        var cut = marks.Cut(answer);

        Assert.DoesNotContain(15, FirstParagraphs(cut));
        Assert.Equal(text, Rejoined(cut));
        AssertNoCodeLine(marks, marks.Show(answer));
        Assert.Equal(marks.Show(answer), string.Concat(cut.Select(part => part.Translation + part.Gap)));
    }

    // the two code lines with the line behind each change places
    static string Exchanged(string answer, string first, string second)
    {
        string Block(string code) => Regex.Match(answer, Regex.Escape(code) + @"\n[^\n]*").Value;
        var (one, other) = (Block(first), Block(second));
        return answer.Replace(one, "@").Replace(other, one).Replace("@", other);
    }

    // every code stands one unit too early or too late; a line added or lost somewhere cannot make up for that
    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    [InlineData(-1, -1)]
    public void PartCodes_ShiftedCodesAreNotTrusted(int units, int lines)
    {
        var (marks, _, answer) = Marked();
        var codes = CodesIn(marks.Text);
        var translations = Enumerable.Range(1, 30).Select(i => Translated(ManyParagraphs(30).Split("\n\n")[i - 1])).ToList();
        if (lines > 0) translations[10] += "\n\nde a line of the model";
        if (lines < 0) translations.RemoveAt(10);
        answer = string.Join("\n\n", translations.Select((translation, i) =>
            $"[[{codes[Math.Clamp(i - units, 0, codes.Count - 1)]}]]\n{translation}"));

        Assert.Single(marks.Cut(answer));
    }

    [Fact]
    public void PartCodes_AnEmptyUnitBesideABorderMakesItUntrusted()
    {
        var (marks, _, answer) = Marked();
        // the translation of paragraph 14 stands in front of its code, so its unit is empty: the counts of lines stay
        var mark = CodeLine(answer, 13);
        var line = answer.Split('\n').Single(line => line.StartsWith("de Paragraph 14.", StringComparison.Ordinal));
        answer = answer.Replace(mark + "\n" + line, line + "\n" + mark);

        Assert.DoesNotContain(15, FirstParagraphs(marks.Cut(answer)));
    }

    static string Lists() => string.Join("\n\n", Enumerable.Range(1, 20).Select(p => $"Heading {p}\n" +
        string.Join("\n", Enumerable.Range(1, 6).Select(l => $"{l}. step {l} of the list under heading {p}"))));

    [Theory]
    [InlineData("- ")] // another marker
    [InlineData("")] // none
    [InlineData("7. ")] // another number
    public void PartCodes_AChangedListMarkerBesideABorderMakesItUntrusted(string marker)
    {
        var text = Lists();
        var marks = PartMarks.For(text)!;
        var sound = marks.Cut(Translated(marks.Text));
        var border = sound[1].Piece.Text.Split('\n')[0];
        Assert.True(sound.Count > 2);

        // the first list item behind the border
        var answer = Translated(marks.Text);
        var lineStart = answer.IndexOf(Translated(border), StringComparison.Ordinal);
        var lineEnd = answer.IndexOf('\n', lineStart);
        var changed = Regex.Replace(answer[lineStart..lineEnd], @"^\d\. |^(?=de )", marker);
        answer = answer[..lineStart] + changed + answer[lineEnd..];
        Assert.NotEqual(Translated(marks.Text), answer);

        Assert.DoesNotContain(border, marks.Cut(answer).Select(part => part.Piece.Text.Split('\n')[0]));
    }

    // wherever a stream stands, and wherever a cut answer ends, no code and no half of one is on the screen
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void PartCodes_AnUnfinishedCodeIsNeverShown(string newLine)
    {
        var (marks, _, answer) = Marked();
        answer = answer.Replace("\n", newLine);

        for (var end = 0; end <= answer.Length; end++)
        {
            Assert.DoesNotContain("[", marks.Show(answer[..end]));
            Assert.DoesNotContain("[", string.Concat(marks.Cut(answer[..end], isCut: true).Select(part => part.Translation + part.Gap)));
        }
    }

    [Fact]
    public void PartCodes_ACodeInTheMiddleOfALineIsNotShown()
    {
        var (marks, _, answer) = Marked();
        answer = answer.Replace("de Paragraph 3. ", $"de Paragraph 3. {CodeLine(answer, 2)} ")
            .Replace("de Paragraph 4. ", "de Paragraph 4. [[zzz]] ")
            // taken for the letters a code never has
            .Replace("de Paragraph 5. ", "de Paragraph 5. [[a0l]] ").Replace("de Paragraph 6.", "[[1oi]]\nde Paragraph 6.");

        AssertNoCodeLine(marks, marks.Show(answer));
        Assert.DoesNotContain("[", marks.Show(answer));
    }

    // ---- bracketed text of the user ---------------------

    [Theory]
    [InlineData("[[h4x]]")]
    [InlineData("[[der]]")]
    [InlineData("[[Katze]]")]
    [InlineData("[[ abc ]]")]
    public void PartCodes_BracketedTextOfTheUserIsKept(string own)
    {
        var text = ManyParagraphs(30).Replace("Paragraph 3. ", $"Paragraph 3. {own} ")
            .Replace("Paragraph 16. ", $"{own}\nParagraph 16. ");
        var marks = PartMarks.For(text)!;
        // the user's line is no code line, so the model translates the answer around it
        var answer = Regex.Replace(marks.Text, @"(?m)^(?=Paragraph)", "de ");

        var cut = marks.Cut(answer);

        var expected = Regex.Replace(text, @"(?m)^(?=Paragraph)", "de ");
        Assert.Equal(expected, marks.Show(answer));
        Assert.Equal(expected, string.Concat(cut.Select(part => part.Translation + part.Gap)));
        Assert.Equal(text, Rejoined(cut));
        Assert.Equal(30, cut.Count);
    }

    // the model may translate the words in the brackets: in a text that has brackets, an unknown code can be that
    [Fact]
    public void PartCodes_AnUnknownCodeInATextWithBracketsStaysAndIsNotTrusted()
    {
        var text = ManyParagraphs(30).Replace("Paragraph 16. ", "Paragraph 16. [[Katze]] ");
        var marks = PartMarks.For(text)!;
        var answer = Translated(marks.Text).Replace("[[Katze]]", "[[cat]]");

        var cut = marks.Cut(answer);

        Assert.Equal(Translated(text).Replace("[[Katze]]", "[[cat]]"), marks.Show(answer));
        Assert.Equal(Enumerable.Range(1, 30).Except([16, 17]), FirstParagraphs(cut));

        // in the unit behind a border, it can as well be its code, mistyped
        var besideTheBorder = Translated(marks.Text).Replace("de Paragraph 15. ", "de Paragraph 15. [[cat]] ");
        Assert.Equal(Enumerable.Range(1, 30).Except([15, 16]), FirstParagraphs(marks.Cut(besideTheBorder)));
        Assert.Contains("[[cat]]", marks.Show(besideTheBorder));
    }

    // ---- kinds of text ---------------------

    static string OfKind(string kind)
    {
        string Block(int i) => kind switch
        {
            "crlf" => $"Paragraph {i} begins here.\r\nAnd it ends on this line.",
            "markdown" => $"## Heading {i}\n\n- **bold** item {i}.\n- *another* item.\n\n> A quote {i}.",
            "html" => $"<h2>Title {i}</h2>\n<p>Some <b>words</b> here.</p>\n<ul>\n<li>one</li>\n</ul>",
            "code" => $"Run this {i}.\n\n```\nif (a[[{i}]] > 0)\n    return;\n```",
            "table" => $"| Name {i} | Value |\n|---|---|\n| one | {i} |",
            "emoji" => $"😀 Paragraph {i} 👨‍👩‍👧 with faces.",
            "arabic" => $"هذه هي الفقرة رقم {i} من النص العربي.\nوهذا سطر آخر.",
            "invisible" => $"Para\u200Bgraph {i} of\u00A0the text.\n\u200B\nThe next\u2060 one.",
            "equal" => "The same paragraph stands here again and again.",
            "secret" => $"The key {i} is ⟪SECRET_1a2b3c4d_{i}⟫ for now.",
            "wrapped" => $"This sentence {i} is wrapped\nby hand over several\nlines of the text. Next\nsentence follows.",
            _ => $"The plan {i} runs until 2024.\n- first\n- second\n10. tenth",
        };
        return string.Join(kind == "crlf" ? "\r\n\r\n" : "\n\n", Enumerable.Range(1, 120).Select(Block));
    }

    [Theory]
    [InlineData("crlf")]
    [InlineData("markdown")]
    [InlineData("html")]
    [InlineData("code")]
    [InlineData("table")]
    [InlineData("emoji")]
    [InlineData("arabic")]
    [InlineData("invisible")]
    [InlineData("equal")]
    [InlineData("secret")]
    [InlineData("wrapped")]
    [InlineData("list behind a year")]
    public void PartCodes_AnyKindOfTextIsCutIntoItsParts(string kind)
    {
        var text = OfKind(kind);
        var marks = PartMarks.For(text)!;
        // what a model answers that copies the lines: the request without its code lines
        var source = string.Join('\n', marks.Text.Split('\n').Where(line => !IsMarkLine(line)));

        var cut = marks.Cut(marks.Text);

        Assert.Equal(text, source);
        Assert.Equal(source, marks.Show(marks.Text));
        Assert.Equal(source, string.Concat(cut.Select(part => part.Translation + part.Gap)));
        Assert.Equal(text, Rejoined(cut));
        Assert.Equal(marks.Units, cut.Select(part => part.Piece));
    }

    // ---- random answers ---------------------

    // Every line of a text has a number of its own, which its translation keeps. HAKATA_PART_CODE_SEEDS raises the seeds.
    [Fact]
    public void PartCodes_RandomAnswersNeverPutALineIntoAForeignPart()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_PART_CODE_SEEDS"), out var wanted) ? wanted : 10_000;
        for (var seed = 0; seed < seeds; seed++)
        {
            var random = new Random(seed);
            var (text, newLine) = RandomText(random);
            var marks = PartMarks.For(text);
            if (marks is null) continue;

            var lines = Regex.Replace(marks.Text.Replace("\r", ""), @"(#\d+#)", "de $1").Split('\n').ToList();
            var sound = string.Join('\n', lines);
            var parts = marks.Units;
            Assert.True(parts.SequenceEqual(marks.Cut(sound).Select(part => part.Piece)), $"seed {seed}: a sound answer is not cut");

            var fault = random.Next(3) == 0 ? random.Next(1, 4) : 0;
            if (fault > 0) SpoilLineCount(random, lines, fault);
            for (var i = random.Next(fault > 0 ? 0 : 1, 4); i > 0; i--) SpoilCodes(random, lines);
            // half a code at the end; brackets alone stay in a finished answer, and are a line of it
            if (random.Next(8) == 0 && lines.FindLastIndex(IsMarkLine) is >= 0 and var last)
            {
                var half = lines[last][..random.Next(3, 6)];
                lines.RemoveAt(last);
                lines.Add(half);
            }
            var answer = string.Join(newLine, lines);
            // a cut answer lost lines, which with an added one would not show
            var isCut = fault == 0 && random.Next(8) == 0;
            if (isCut) answer = answer[..random.Next(answer.Length + 1)];

            var cut = marks.Cut(answer, isCut);

            var where = $"seed {seed}\n--- text\n{text}\n--- answer\n{answer}";
            Assert.True(text == Rejoined(cut), $"a source line is lost or repeated, {where}");
            var shown = marks.Show(answer);
            var joined = string.Concat(cut.Select(part => part.Translation + part.Gap));
            Assert.True(isCut || shown.TrimEnd('[', ' ') == joined.TrimEnd('[', ' '), $"the parts are not what is shown, {where}");
            Assert.True(!Regex.IsMatch(shown, @"\[\[\s*\w{3}\s*\]\]"), $"a code is shown, {where}");
            if (cut.Count == 1) continue;
            Assert.True(fault == 0, $"a border is trusted although a line was added or lost, {where}");
            if (isCut) continue;
            foreach (var part in cut)
                Assert.True(NumbersIn(part.Piece.Text).SequenceEqual(NumbersIn(part.Translation)), $"a part has a foreign line, {where}");
        }
    }

    static List<string> NumbersIn(string text) => Regex.Matches(text, @"#\d+#").Select(number => number.Value).ToList();

    static (string Text, string NewLine) RandomText(Random random)
    {
        var newLine = random.Next(4) == 0 ? "\r\n" : "\n";
        var number = 0;
        var text = new StringBuilder();
        var size = random.Next(1_600, 4_000);
        while (text.Length < size)
        {
            var start = random.Next(8) switch { 0 => "- ", 1 => "    - ", 2 => $"{random.Next(1, 9)}. ", 3 => "| ", 4 => "## ", _ => "" };
            var words = string.Concat(Enumerable.Repeat(random.Next(5) == 0 ? "слово 字 " : "word ", random.Next(1, 30)));
            var end = random.Next(5) switch { 0 => "", 1 => " in 2024.", 2 => ",", _ => "." };
            text.Append(start).Append('#').Append(++number).Append("# ").Append(words.TrimEnd()).Append(end)
                .Append(newLine).Append(random.Next(3) == 0 ? newLine : "");
        }
        return (text.ToString().Trim(), newLine);
    }

    // one kind of fault for an answer: the number of lines would not show one added and one lost
    static void SpoilLineCount(Random random, List<string> lines, int fault)
    {
        var words = Enumerable.Range(0, lines.Count).Where(i => lines[i].Contains('#')).ToList();
        var at = words[random.Next(words.Count)];
        if (fault == 1) lines.RemoveAt(at);
        else if (fault == 2 || at == words[^1]) lines.Insert(at, "a note of the model");
        else
        {
            var next = words[words.IndexOf(at) + 1];
            if (lines.Skip(at).Take(next - at).Any(IsMarkLine)) lines.RemoveAt(at);
            else
            {
                lines[at] += " " + lines[next].TrimStart();
                lines.RemoveRange(at + 1, next - at);
            }
        }
    }

    static void SpoilCodes(Random random, List<string> lines)
    {
        var marks = Enumerable.Range(0, lines.Count).Where(i => IsMarkLine(lines[i])).ToList();
        if (marks.Count < 2) return;
        var at = marks[random.Next(marks.Count)];
        var mark = lines[at];
        var other = marks[random.Next(marks.Count)];
        switch (random.Next(8))
        {
            case 0: lines.RemoveAt(at); break;
            case 1: lines.Insert(random.Next(lines.Count), mark); break;
            case 2: (lines[at], lines[other]) = (lines[other], mark); break;
            case 3:
                lines.RemoveAt(at);
                lines.Insert(Math.Clamp(at + random.Next(-3, 4), 0, lines.Count), mark);
                break;
            case 4: // every code a unit earlier or later
                var codes = marks.Select(i => lines[i]).ToList();
                var shift = random.Next(2) == 0 ? 1 : codes.Count - 1;
                for (var i = 0; i < marks.Count; i++) lines[marks[i]] = codes[(i + shift) % codes.Count];
                break;
            case 5: lines[at] = "[[" + mark[2] + mark[3] + (mark[4] == 'a' ? "b" : "a") + "]]"; break;
            case 6: // in the middle of a line
                lines.RemoveAt(at);
                var line = random.Next(lines.Count);
                lines[line] = lines[line].Insert(IsMarkLine(lines[line]) ? 0 : lines[line].Length, mark);
                break;
            default: lines.Insert(random.Next(lines.Count), "[[qqq]]"); break;
        }
    }

    // ---- parts that the history kept ---------------------

    // places that were cut another way are taken where they fit the text, and the rest of it is sent
    [Fact]
    public Task PartCodes_PartsOfAnyCutInTheHistoryAreReusedOrLeft() => WithRestarts(Echo(),
        async (start, http, settings) =>
        {
            settings.ChunkThreshold = 20_000;
            var text = ManyParagraphs(30);
            var first = start();
            first.Coordinator.MaxChunkChars = null;
            await Translate(first.Vm, text);
            var entry = Assert.Single(first.History.Entries);
            var output = entry.OriginalOutput;

            // paragraphs 3 to 20 as one part (>= 50% of the text), and a part that begins and ends inside words
            TranslationPart Place(string from, string to)
            {
                var sourceStart = text.IndexOf(from, StringComparison.Ordinal);
                var sourceEnd = text.IndexOf(to, StringComparison.Ordinal);
                var outputStart = output.IndexOf("de " + from, StringComparison.Ordinal);
                var outputEnd = output.IndexOf("de " + to, StringComparison.Ordinal);
                return new(sourceStart, sourceEnd - 2 - sourceStart, outputStart, outputEnd - 2 - outputStart, IsCut: false);
            }
            var places = new List<TranslationPart> { Place("Paragraph 3.", "Paragraph 20."), new(1_005, 500, 7, 90, IsCut: false) };
            first.History.Remove([entry]);
            first.History.Add(entry with { Parts = entry.Parts! with { Places = places } });
            var second = start();
            second.Coordinator.MaxChunkChars = null;
            var edited = text.Replace("Paragraph 25. Some", "Paragraph 25. Other");

            await Translate(second.Vm, edited);

            Assert.False(second.Vm.IsError);
            Assert.Equal(Translated(edited), second.Vm.OutputText);
            Assert.Equal(3, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[1]);
            Assert.DoesNotContain("Paragraph 3. ", sent);
            Assert.Contains("Paragraph 20. ", sent);
            Assert.Contains("Paragraph 25. Other", sent);
        });
}
