using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>Marker lines in the request of a long text let its translation be cut into parts, so an edit sends one of them.</summary>
public partial class SelfTest
{
    const string LocalUrl = "http://localhost:1234/v1";

    // about 200 characters each
    static string ManyParagraphs(int count, string separator = "\n\n") => string.Join(separator, Enumerable.Range(1, count)
        .Select(i => $"Paragraph {i}. " + string.Concat(Enumerable.Repeat("Some words of the text. ", 8)).Trim()));

    static string EditedWord(string text) => text.Replace("Paragraph 20. Some words", "Paragraph 20. Other words");

    static string SourceOf(string body)
    {
        var user = ContentOf(body, "user");
        var open = user.IndexOf('\n', user.IndexOf("<source_text-", StringComparison.Ordinal)) + 1;
        return user[open..user.IndexOf("\n</source_text-", StringComparison.Ordinal)];
    }

    static bool IsMarkLine(string line) => Regex.IsMatch(line, @"^\[\[[a-hjkmnp-z2-9]{3}\]\]$");

    // what a model that keeps the markers answers: "de " before the words of every line, behind its indentation and list marker
    static string Translated(string source) => string.Join('\n', source.Split('\n').Select(line =>
        line.Length == 0 || IsMarkLine(line) ? line : line.Insert(Regex.Match(line, @"^\s*(?:(?:-|\d{1,3}\.)[ \t]+)?").Length, "de ")));

    static string WithoutMarkLines(string answer) => Regex.Replace(answer, @"\[\[[a-hjkmnp-z2-9]{3}\]\]\n", "");

    static string MissingTextOf(string body)
    {
        var user = ContentOf(body, "user");
        var nonce = NonceOfRequest(body);
        var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
        var missing = MissingCodesOf(user);
        return string.Join("\n\n", missing.Select(code => srcUnits[code]));
    }

    static Func<string, CancellationToken, Task<HttpResponseMessage>> Echo(Func<string, string>? spoil = null) =>
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(TextAnswer(EditFirstEchoAnswer(body)));
            if (IsEditSecondRequest(body))
                return Task.FromResult(TextAnswer("NONE"));
            var ans = Translated(SourceOf(body));
            return Task.FromResult(TextAnswer(spoil is null ? ans : spoil(ans)));
        };

    static Task WithMarks(Func<string, CancellationToken, Task<HttpResponseMessage>> answer,
        Func<TranslateViewModel, CostsHandler, History, TranslationCoordinator, Task> body, Action<AppSettings>? setup = null,
        bool? isMidnight = true) =>
        WithCosts(answer, (vm, http, history, _, coordinator) =>
        {
            coordinator.MaxChunkChars = null;
            return body(vm, http, history, coordinator);
        }, s => { s.Transliteration = false; s.TranslateOnlyChangedCloud = true; setup?.Invoke(s); }, isMidnight: isMidnight);

    [Fact]
    public Task Costs_Marks_FirstTranslationIsOneRequestAndShowsNoMarker() => WithMarks(Echo(),
        async (vm, http, _, coordinator) =>
        {
            var text = ManyParagraphs(50);
            var progress = new List<int>();

            var outcome = await coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, _ => { }, onProgress: (i, _) => progress.Add(i));

            Assert.Single(http.Bodies);
            var marks = SourceOf(http.Bodies[0]).Split('\n').Where(IsMarkLine).ToList();
            Assert.Equal(50, marks.Count); // one for every paragraph
            Assert.Contains($"Each part of the text begins with its own code line, such as {marks[0]}. Copy each code line unchanged " +
                "on its own line directly before the translation of its part. The codes have no order; never invent, repeat or drop one. Output only the translation",
                ContentOf(http.Bodies[0], "system"));
            Assert.Equal(Translated(text), outcome.Entry.Output);
            Assert.Empty(progress);
        });

    [Theory]
    [InlineData(50, "\n\n")]
    [InlineData(50, "\n")] // no blank lines
    [InlineData(120, "\n\n")] // over 20,000 characters
    public Task Costs_Marks_AnEditedWordSendsOnlyItsPart(int paragraphs, string separator) => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(paragraphs, separator);
            await Translate(vm, text);
            var first = http.Bodies.Count;

            await Translate(vm, EditedWord(text));

            Assert.Equal(first + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.Contains("Paragraph 20. Other words", sent);
            Assert.InRange(sent.Length, 1, 1500);
            Assert.DoesNotContain("[[", sent);
            Assert.Equal(Translated(EditedWord(text)), vm.OutputText);
        });

    // markers stand at line breaks only: inside a paragraph they would cut what the model writes
    [Theory]
    [InlineData("This is a sentence of the paragraph. ")]
    [InlineData("这是段落中的一个句子。")]
    public Task Costs_Marks_ALongParagraphIsOnePart(string sentence) => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = string.Concat(Enumerable.Repeat(sentence, 2400 / sentence.Length + 1)).Trim();
            await Translate(vm, text);
            Assert.Equal(text, SourceOf(http.Bodies[0]));
            Assert.Equal(Translated(text), vm.OutputText);

            var edited = text.Insert(text.Length / 2, "X");
            await Translate(vm, edited);

            Assert.Equal(2, http.Bodies.Count);
            Assert.Equal(edited, SourceOf(http.Bodies[1]));
        });

    static string NestedList() => string.Join("\n", Enumerable.Range(1, 100)
        .Select(i => $"- Item {i} of the list\n    - an item nested under item {i}"));

    static string IndentedParagraphs() => "Title\n\n" + string.Join("\n\n", Enumerable.Range(1, 100)
        .Select(i => $"\u3000Paragraph {i} begins with a full width space."));

    // the model writes a blank line of its own before every marker
    static string Loosened(string answer) => answer.Replace("\n[[", "\n\n[[");

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // indented paragraphs
    public Task Costs_Marks_TheAnswerIsKeptAsWrittenWithoutItsMarkLines(bool isParagraphs)
    {
        var answer = "";
        return WithMarks((body, _) => Task.FromResult(TextAnswer(answer = Loosened(Translated(SourceOf(body))))),
            async (vm, http, history, coordinator) =>
            {
                var shown = "";

                var outcome = await coordinator.TranslateAsync(isParagraphs ? IndentedParagraphs() : NestedList(),
                    "en", "de", QualityTier.Standard, soFar => shown = soFar);

                Assert.Contains("[[", answer);
                Assert.Equal(WithoutMarkLines(answer), outcome.Entry.Output);
                Assert.Equal(outcome.Entry.Output, shown);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // indented paragraphs
    public Task Costs_Marks_AReusedPartKeepsItsIndentationAfterARestart(bool isParagraphs) => WithRestarts(Echo(),
        async (start, http, settings) =>
        {
            settings.ChunkThreshold = 20_000;
            var text = isParagraphs ? IndentedParagraphs() : NestedList();
            var edited = text.Replace(isParagraphs ? "Paragraph 50 begins" : "Item 50 of", "Something else of");
            var first = start();
            first.Coordinator.MaxChunkChars = null;
            await Translate(first.Vm, text);
            var second = start();
            second.Coordinator.MaxChunkChars = null;

            await Translate(second.Vm, edited);

            Assert.Equal(3, http.Bodies.Count);
            Assert.InRange(MissingTextOf(http.Bodies[1]).Length, 1, 1500);
            Assert.Equal(Translated(edited), second.Vm.OutputText);
        });

    [Theory]
    [InlineData(true)] // all markers at the end of the answer
    [InlineData(false)] // all at its start
    public Task Costs_Marks_MarkersAwayFromTheirPiecesMakeTheAnswerOnePart(bool isAtEnd) => WithMarks(
        Echo(answer =>
        {
            var marks = string.Concat(answer.Split('\n').Where(IsMarkLine).Select(mark => mark + "\n"));
            return isAtEnd ? WithoutMarkLines(answer) + "\n" + marks : marks + WithoutMarkLines(answer);
        }),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(30);
            await Translate(vm, text);

            // the piece that got the whole translation stays unedited
            var edited = isAtEnd ? "Paragraph 30. " : "Paragraph 1. ";
            await Translate(vm, text.Replace(edited + "Some", edited + "Other"));

            Assert.Contains("Paragraph 1. ", SourceOf(http.Bodies[1]));
            Assert.Contains("Paragraph 30. ", SourceOf(http.Bodies[1]));
            Assert.Equal(1, Regex.Matches(vm.OutputText, @"Paragraph 1\. ").Count);
            Assert.Equal(1, Regex.Matches(vm.OutputText, @"Paragraph 30\. ").Count);
        });

    [Fact]
    public Task Costs_Marks_HalfAnExtraMarkerIsNotShown() => WithMarks(
        Echo(answer => answer + "\n" + answer.Split('\n').First(IsMarkLine)[..4]),
        async (vm, _, _, _) =>
        {
            await Translate(vm, ManyParagraphs(30));

            Assert.DoesNotContain("[", vm.OutputText);
        });

    [Fact]
    public Task Costs_Marks_AMarkerWrittenWithSpacesIsStillOne() => WithMarks(
        Echo(answer => answer.Replace("[[", "[[ ").Replace(":", ": ").Replace("]]", " ]]")),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(50);
            await Translate(vm, text);
            Assert.DoesNotContain("[", vm.OutputText);

            await Translate(vm, EditedWord(text));

            Assert.InRange(MissingTextOf(http.Bodies[1]).Length, 1, 1500);
        });

    [Fact]
    public Task Costs_Marks_WithSplittingOffTheGapsAreNotSplit() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(140);
            // the first 65 paragraphs change: under 50% of the text, yet more than a chunk of 12,000 characters
            var edited = string.Join("\n\n", text.Split("\n\n")
                .Select((paragraph, i) => i < 65 ? paragraph.Replace("Some", "More") : paragraph));
            await Translate(vm, text);

            await Translate(vm, edited);

            Assert.Equal(3, http.Bodies.Count);
            Assert.InRange(MissingTextOf(http.Bodies[1]).Length, 12_000, 18_000);
        }, s => s.ChunkThreshold = 0);

    [Fact]
    public Task Costs_FailuresAfterEditsAddNoEntry()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent > 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer($"Satz{sent}.")),
            async (vm, _, history, _, _) =>
            {
                await Translate(vm, LongText);

                foreach (var word in new[] { "A", "Another", "One more" })
                {
                    await Translate(vm, LongText.Replace("Third", word));
                    Assert.True(vm.IsError);
                }
                await vm.TranslateAsync(); // what the Retry button runs

                Assert.Equal("Satz1.\n\nSatz2.\n\nSatz3.", Assert.Single(history.Entries).Output);
            }, LongTranslations, isMidnight: true);
    }

    [Theory]
    // the code in front of paragraph 15, or it and that of paragraph 22 are wrong
    [InlineData("lost", 14, 15)]
    [InlineData("repeated", 14, 15)]
    [InlineData("swapped", 14, 22)]
    public Task Costs_Marks_WrongMarkersAreRemovedAndTheirPiecesAreOnePart(string fault, int first, int last) => WithMarks(Echo(answer => Spoil(answer, fault)),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(50);
            await Translate(vm, text);
            Assert.Single(http.Bodies);
            Assert.DoesNotContain("[[", vm.OutputText);
            Assert.Equal(Translated(text), vm.OutputText);

            await Translate(vm, text.Replace("Paragraph 15. Some words", "Paragraph 15. Other words"));

            Assert.Equal(3, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[1]);
            Assert.StartsWith($"Paragraph {first}. ", sent);
            Assert.Contains($"Paragraph {last}. ", sent);
            Assert.DoesNotContain($"Paragraph {last + 1}. ", sent);
        });

    static string Spoil(string answer, string fault)
    {
        var marks = answer.Split('\n').Where(IsMarkLine).ToList();
        return fault switch
        {
            "lost" => answer.Replace(marks[14] + "\n", ""),
            "repeated" => answer.Replace(marks[14], marks[14] + "\n" + marks[14]),
            _ => answer.Replace(marks[14], "@").Replace(marks[21], marks[14]).Replace("@", marks[21]),
        };
    }

    [Fact]
    public Task Costs_Marks_HalfAMarkerAtTheEndIsNotShown() => WithMarks(
        Echo(answer => answer[..(answer.LastIndexOf("[[", StringComparison.Ordinal) + 5)]),
        async (vm, _, history, _) =>
        {
            await Translate(vm, ManyParagraphs(50));

            Assert.DoesNotContain("[", vm.OutputText);
            Assert.DoesNotContain("[", history.Entries[0].Output);
        });

    [Theory]
    [InlineData(" [")]
    [InlineData(" [[")]
    public void Costs_Marks_AFinishedAnswerKeepsItsLastBrackets(string end)
    {
        var marks = PartMarks.For(ManyParagraphs(30))!;
        var answer = Translated(marks.Text) + end;

        var cut = marks.Cut(answer);

        Assert.EndsWith(end, cut[^1].Translation);
        // while the answer streams, or when it was cut off, it can be the beginning of a marker
        Assert.DoesNotContain("[", marks.Show(answer));
        Assert.DoesNotContain("[", marks.Cut(answer, isCut: true)[^1].Translation);
    }

    // a stream that brings one delta at a time, slower than the screen is refreshed
    sealed class SlowStream(string[] deltas) : Stream
    {
        int next;
        ReadOnlyMemory<byte> pending;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (pending.IsEmpty)
            {
                if (next == deltas.Length) return 0;
                await Task.Delay(80, ct);
                pending = Encoding.UTF8.GetBytes(deltas[next++]);
            }
            var count = Math.Min(buffer.Length, pending.Length);
            pending[..count].CopyTo(buffer);
            pending = pending[count..];
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public Task Costs_Marks_SplitBetweenDeltasAreNeverShown() => WithMarks((body, _) =>
        {
            // every delta but the last ends inside a marker
            var answer = Translated(SourceOf(body));
            var deltas = new List<string>();
            var start = 0;
            foreach (Match mark in Regex.Matches(answer, @"\[\["))
            {
                deltas.Add(Delta(answer[start..(mark.Index + 4)]));
                start = mark.Index + 4;
            }
            deltas.Add(Delta(answer[start..]) + Stop + Done);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream([.. deltas])) };
            response.Content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(response);
        },
        async (vm, _, _, coordinator) =>
        {
            var text = ManyParagraphs(30);
            var shown = new List<string>();

            var outcome = await coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, shown.Add);

            Assert.True(shown.Count > 2);
            Assert.All(shown, soFar => Assert.DoesNotContain("[", soFar));
            Assert.All(shown, soFar => Assert.StartsWith(soFar.TrimEnd(), outcome.Entry.Output));
            Assert.Equal(Translated(text), outcome.Entry.Output);
        });

    [Fact]
    public Task Costs_Marks_AnAnswerContinuedInTheMiddleOfAMarkerKeepsItsParts()
    {
        var answer = "";
        var sent = 0;
        return WithMarks((body, _) =>
            {
                if (++sent > 2) return Echo()(body, default);
                if (sent == 1) answer = Translated(SourceOf(body));
                var cut = answer.LastIndexOf("[[", StringComparison.Ordinal) + 4;
                return Task.FromResult(sent == 1 ? TextAnswer(answer[..cut], "length") : TextAnswer(answer[cut..]));
            },
            async (vm, http, _, _) =>
            {
                var text = ManyParagraphs(50);
                await Translate(vm, text);
                Assert.Equal(2, http.Bodies.Count);
                Assert.Equal(Translated(text), vm.OutputText);

                await Translate(vm, EditedWord(text));

                Assert.Equal(4, http.Bodies.Count);
                Assert.InRange(MissingTextOf(http.Bodies[2]).Length, 1, 1500);
                Assert.Equal(Translated(EditedWord(text)), vm.OutputText);
            });
    }

    [Fact]
    public Task Costs_Marks_AnEditThatLeavesLittleToReuseSendsTheTextWhole() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10); // two parts
            await Translate(vm, text);
            var edited = text.Replace("Some words", "Other words").Replace("Paragraph 10. Other words", "Paragraph 10. Some words");

            await Translate(vm, edited);

            Assert.Equal(2, http.Bodies.Count);
            Assert.Contains("Paragraph 1. ", SourceOf(http.Bodies[1]));
            Assert.Contains("Paragraph 10. ", SourceOf(http.Bodies[1]));
        });

    [Fact]
    public Task Costs_Marks_ACompletedTextIsSentWholeAgain() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(50);
            await Translate(vm, text);
            await Translate(vm, text);

            Assert.Equal(2, http.Bodies.Count);
            Assert.Equal(SourceOf(http.Bodies[0]).Length, SourceOf(http.Bodies[1]).Length);
            Assert.Equal(Translated(text), vm.OutputText);
        });

    [Fact]
    public Task Costs_Marks_ALocalEndpointGetsNoMarkerAndNoRule() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10); // one request under the local limit of 2,500 characters
            await Translate(vm, text);
            await Translate(vm, EditedWord(text.Replace("Paragraph 5. Some", "Paragraph 5. Other")));

            var body = Assert.IsType<string>(http.Bodies[0]);
            Assert.DoesNotContain("code line", body);
            var user = ContentOf(body, "user");
            var fence = user[1..user.IndexOf('>')];
            Assert.Equal(Prompts.SourceRecord(text, "de", fence), user);
            Assert.Contains("Paragraph 1. ", SourceOf(http.Bodies[^1]));
        }, s => { s.Providers[0].BaseUrl = LocalUrl; s.ChunkThreshold = 20_000; s.LocalChunkThreshold = 20_000; s.TranslateOnlyChangedLocal = true; });

    [Fact]
    public Task Costs_Marks_AnEditAfterARestartSendsOnlyItsPart() => WithRestarts(Echo(),
        async (start, http, settings) =>
        {
            settings.ChunkThreshold = 20_000;
            var text = ManyParagraphs(50);
            var first = start();
            first.Coordinator.MaxChunkChars = null;
            await Translate(first.Vm, text);
            var second = start();
            second.Coordinator.MaxChunkChars = null;

            await Translate(second.Vm, EditedWord(text));

            Assert.Equal(3, http.Bodies.Count);
            Assert.InRange(MissingTextOf(http.Bodies[1]).Length, 1, 1500);
            Assert.Equal(Translated(EditedWord(text)), second.Vm.OutputText);
        });

    static string HardWrappedMail() => string.Join("\n\n", Enumerable.Range(1, 25).Select(p => string.Join("\n",
        Enumerable.Range(1, 6).Select(l => $"line {l} of paragraph {p}, wrapped by the mail program."))));

    static string HeadingsWithLists() => string.Join("\n\n", Enumerable.Range(1, 25).Select(p => $"Heading {p}\n" +
        string.Join("\n", Enumerable.Range(1, 8).Select(l => $"- item {l} of the list under heading {p}"))));

    static string Dialogue() => string.Join("\n\n", Enumerable.Range(1, 30).Select(p => string.Join("\n",
        Enumerable.Range(1, 5).Select(l => $"- Line {l} of scene {p}, said by someone there."))));

    [Theory]
    [InlineData("mail")]
    [InlineData("lists")]
    [InlineData("dialogue")]
    public Task Costs_Marks_AnAddedWordSendsOnlyItsPartInAnyLayout(string layout) => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = layout switch { "mail" => HardWrappedMail(), "lists" => HeadingsWithLists(), _ => Dialogue() };
            await Translate(vm, text);
            var edited = text.Insert(text.IndexOf(' ', text.Length / 2), " indeed");

            await Translate(vm, edited);

            Assert.Equal(3, http.Bodies.Count);
            Assert.InRange(MissingTextOf(http.Bodies[1]).Length, 1, 1500);
            Assert.Equal(Translated(edited), vm.OutputText);
        });

    [Theory]
    [InlineData("这是段落中的一个句子。")]
    [InlineData("This is a sentence of the paragraph. ")]
    public Task Costs_Marks_ASentenceAddedToALongParagraphKeepsTheModelsSpacing(string sentence) => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = string.Concat(Enumerable.Repeat(sentence, 2400 / sentence.Length + 1)).Trim();
            await Translate(vm, text);
            var edited = text + (sentence[^1] == ' ' ? " " : "") + sentence.Trim();

            await Translate(vm, edited);

            Assert.Equal(edited, SourceOf(http.Bodies[1]));
            Assert.Equal(Translated(edited), vm.OutputText);
        });

    [Fact]
    public Task Costs_Marks_ALineLongerThanARequestIsStillReusedBySentences() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var line = string.Join(" ", Enumerable.Range(1, 300).Select(i => $"This is the sentence number {i} of the long line."));
            var text = line + "\n\n" + ManyParagraphs(40);
            await Translate(vm, text);
            var first = http.Bodies.Count;

            await Translate(vm, EditedWord(text));
            Assert.Equal(first + 2, http.Bodies.Count);
            Assert.InRange(MissingTextOf(http.Bodies[^2]).Length, 1, 1500);

            await Translate(vm, EditedWord(text).Replace(line, line + " One more sentence."));
            Assert.Equal(first + 4, http.Bodies.Count);
            Assert.Equal("One more sentence.", MissingTextOf(http.Bodies[^2]));
        });

    [Fact]
    public Task Costs_Marks_AMarkerBehindTextKeepsTheLineBreak()
    {
        var answer = "";
        return WithMarks((body, _) =>
            {
                answer = Translated(SourceOf(body));
                var mark = answer.Split('\n').Where(IsMarkLine).ElementAt(1);
                answer = answer.Replace("\n\n" + mark, " " + mark);
                return Task.FromResult(TextAnswer(answer));
            },
            async (_, _, _, coordinator) =>
            {
                var shown = "";

                var outcome = await coordinator.TranslateAsync(ManyParagraphs(20), "en", "de", QualityTier.Standard, soFar => shown = soFar);

                var mark = Regex.Match(answer, @"\S+ (\[\[\w{3}\]\])").Groups[1].Value;
                Assert.NotEqual("", mark);
                var expected = WithoutMarkLines(answer.Replace(" " + mark, " "));
                Assert.Equal(expected, outcome.Entry.Output);
                Assert.Equal(expected, shown);
            });
    }

    // Quick Translate writes no entry when it is stopped
    [Theory]
    [InlineData("Paragraph five is here.")] // the same text again
    [InlineData("Paragraph five changed.")]
    public Task Costs_PartsOfAStoppedRunWithoutAnEntryAreKeptWhenTheNextRunFails(string lastParagraph)
    {
        var sent = 0;
        return WithCosts(async (_, ct) =>
            {
                if (++sent < 4) return TextAnswer($"Satz{sent}.");
                if (sent > 4) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("only the stop ends this request");
            },
            async (_, _, history, _, coordinator) =>
            {
                const string start = "Paragraph one is here.\n\nParagraph two is here.\n\nParagraph three is here.\n\nParagraph four is here.\n\n";
                var run = coordinator.TranslateAsync(start + "Paragraph five is here.", "en", "de", QualityTier.Standard, _ => { });
                await UntilTrue(() => sent == 4);
                coordinator.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Empty(history.Entries);

                await Assert.ThrowsAsync<ChunkTranslationException>(() =>
                    coordinator.TranslateAsync(start + lastParagraph, "en", "de", QualityTier.Standard, _ => { }));

                Assert.Equal("Satz1.\n\nSatz2.\n\nSatz3.", Assert.Single(history.Entries).Output);
            }, LongTranslations, isMidnight: true);
    }
}
