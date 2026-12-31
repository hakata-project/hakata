using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

public partial class SelfTest
{
    [Fact]
    public void TextChunker_SplitsAndReconstructsHierarchically()
    {
        // Short text stays a single chunk.
        var shortChunks = TextChunker.Split("Hello world.", 50);
        Assert.Single(shortChunks);
        Assert.Equal("Hello world.", shortChunks[0].Text);
        Assert.Equal("", shortChunks[0].SeparatorAfter);

        // Paragraph boundaries are preferred and packed greedily.
        var paras = "First paragraph.\n\nSecond paragraph.\n\nThird paragraph.";
        var paraChunks = TextChunker.Split(paras, 36);
        Assert.Equal(2, paraChunks.Count);
        Assert.Equal("First paragraph.\n\nSecond paragraph.", paraChunks[0].Text);
        Assert.Equal("\n\n", paraChunks[0].SeparatorAfter);
        Assert.Equal("Third paragraph.", paraChunks[1].Text);
        Assert.Equal(paras, string.Concat(paraChunks.Select(c => c.Text + c.SeparatorAfter)));

        // A single long paragraph falls back to sentence boundaries.
        var sentences = "First sentence is here. Second sentence follows. Third sentence ends it.";
        var sentChunks = TextChunker.Split(sentences, 48);
        Assert.Equal(2, sentChunks.Count);
        Assert.Equal("First sentence is here. Second sentence follows.", sentChunks[0].Text);
        Assert.Equal(" ", sentChunks[0].SeparatorAfter);
        Assert.Equal("Third sentence ends it.", sentChunks[1].Text);
        Assert.Equal(sentences, string.Concat(sentChunks.Select(c => c.Text + c.SeparatorAfter)));

        // An unbroken token falls back to hard splits.
        var unbroken = new string('x', 25);
        var hardChunks = TextChunker.Split(unbroken, 10);
        Assert.Equal(3, hardChunks.Count);
        Assert.All(hardChunks, c => Assert.True(c.Text.Length <= 10));
        Assert.Equal(unbroken, string.Concat(hardChunks.Select(c => c.Text + c.SeparatorAfter)));
    }

    // One paragraph per letter; a lowercase letter stands for an edited paragraph.
    static string Paragraphs(string letters, string newLine = "\n") =>
        string.Join(newLine + newLine, letters.Select(letter => $"Paragraph {letter} is here."));

    static string Reconstruct(IReadOnlyList<TextChunk> chunks) =>
        string.Concat(chunks.Select(c => c.Text + c.SeparatorAfter));

    // The original text is split into the parts AB, CD and E.
    [Theory]
    [InlineData("ABcDE", "AB,E", "\n")]
    [InlineData("XABCDE", "AB,CD,E", "\n")]
    [InlineData("ABCDEF", "AB,CD,E", "\n")]
    [InlineData("ACDE", "CD,E", "\n")]
    [InlineData("aBCDe", "CD", "\n")]
    [InlineData("XABcDE", "AB,E", "\r\n")]
    public void Split_KeepsFinishedPartsOfAnEditedText(string editedLetters, string keptParts, string newLine)
    {
        var finished = TextChunker.Split(Paragraphs("ABCDE", newLine), 45).Select(c => c.Text).ToList();
        Assert.Equal(["AB", "CD", "E"], finished.Select(part => PartName(part)));

        var edited = Paragraphs(editedLetters, newLine);
        var chunks = TextChunker.SplitAround(edited, 45, finished);

        var kept = chunks.Select(c => c.Text).Where(finished.Contains).Select(PartName);
        Assert.Equal(keptParts.Split(','), kept);
        Assert.Equal(edited, Reconstruct(chunks));

        static string PartName(string part) =>
            string.Concat(part.Split("Paragraph ").Skip(1).Select(rest => rest[0]));
    }

    [Fact]
    public void Split_IgnoresFinishedTextsThatDoNotMatchWholeUnits()
    {
        var text = "Intro words. Middle part here.\n\nTail paragraph of the text.";

        // The first does not start at a paragraph, the second does not end with one.
        var chunks = TextChunker.SplitAround(text, 40, ["Middle part here.", "Tail paragraph", ""]);

        Assert.Equal(TextChunker.Split(text, 40), chunks);
    }

    [Fact]
    public void Split_DoesNotMakeAChunkOfWhitespaceBetweenFinishedTexts()
    {
        // text pasted from Word or a web page often has paragraphs of a non-breaking space
        var edited = "Paragraph A is here.\n\n\u00A0\n\nParagraph B is here.";

        var chunks = TextChunker.SplitAround(edited, 25, ["Paragraph A is here.", "Paragraph B is here."]);

        Assert.Equal(["Paragraph A is here.", "Paragraph B is here."], chunks.Select(c => c.Text));
        Assert.Equal(edited, Reconstruct(chunks));
    }

    [Fact]
    public void Split_TreatsALineOfANonBreakingSpaceAsBlank()
    {
        var text = "Paragraph A is here.\n\n\u00A0\n\nParagraph B is here.";

        // a paragraph almost fills a part, so the line would not fit beside either of them
        var chunks = TextChunker.Split(text, 21);

        Assert.Equal(["Paragraph A is here.", "Paragraph B is here."], chunks.Select(c => c.Text));
        Assert.Equal(text, Reconstruct(chunks));
        Assert.Equal("PARAGRAPH A IS HERE.\n\n\u00A0\n\nPARAGRAPH B IS HERE.",
            TextChunker.Join(chunks.Select(c => c.Text.ToUpperInvariant()).ToList(), chunks));
    }

    [Theory]
    [InlineData("\u200B")]
    [InlineData("\uFEFF")]
    [InlineData(" \u200B\u00A0\u2060")]
    public void Split_TreatsALineWithNothingToTranslateAsBlank(string line)
    {
        var text = $"Paragraph A is here.\n\n{line}\n\nParagraph B is here.";

        var chunks = TextChunker.Split(text, 21);

        Assert.Equal(["Paragraph A is here.", "Paragraph B is here."], chunks.Select(c => c.Text));
        Assert.Equal(text, Reconstruct(chunks));
    }

    [Fact]
    public void ParagraphBreak_IsNotFoundInALongRunOfBlankCharactersWithoutALineBreak()
    {
        // vertical tabs are both whitespace and hidden characters, so two ways to match them would never finish
        var text = "a\n" + string.Concat(Enumerable.Repeat("\u000B\u200B\u00A0", 100_000)) + "b";

        Assert.DoesNotMatch(TextChunker.ParagraphBreakRegex(), text);
    }

    [Fact]
    public void Split_UsesEveryFinishedTextOnce()
    {
        var text = string.Join("\n\n", Enumerable.Repeat("Same paragraph here.", 3));

        var chunks = TextChunker.SplitAround(text, 45, ["Same paragraph here."]);

        Assert.Equal(["Same paragraph here.", "Same paragraph here.\n\nSame paragraph here."], chunks.Select(c => c.Text));
        Assert.Equal(text, Reconstruct(chunks));
    }

    [Fact]
    public void Split_KeepsFinishedSentencesOfALongParagraph()
    {
        var original = "First sentence is here. Second sentence follows. Third sentence ends it. Fourth one closes.";
        var finished = TextChunker.Split(original, 50).Select(c => c.Text).ToList();
        var edited = original.Replace("First sentence is here.", "First sentence is much longer than it was before.");

        var chunks = TextChunker.SplitAround(edited, 50, finished);

        Assert.Equal(
            ["First sentence is much longer than it was before.", "Second sentence follows.",
                "Third sentence ends it. Fourth one closes."],
            chunks.Select(c => c.Text));
        Assert.Equal(edited, Reconstruct(chunks));
    }

    [Fact]
    public void Split_OfAnUnfinishedTextIsTheSameAsTheFirstOne()
    {
        var text = Paragraphs("ABCDE");
        var firstSplit = TextChunker.Split(text, 45);

        var chunks = TextChunker.SplitAround(text, 45, firstSplit.Take(2).Select(c => c.Text).ToList());

        Assert.Equal(firstSplit, chunks);
    }

    [Fact]
    public void TextChunker_JoinsWithoutDuplicateWhitespace()
    {
        var sourceChunks = new List<TextChunk>
        {
            new("Para one.", "\n\n"),
            new("Sentence one.", " "),
            new("Sentence two.", "")
        };
        var translated = new[]
        {
            "Абзац один.\n\n",
            "\nПредложение один.  ",
            "  Предложение два."
        };

        var joined = TextChunker.Join(translated, sourceChunks);
        Assert.Equal("Абзац один.\n\nПредложение один. Предложение два.", joined);
    }

    [Fact]
    public void Prompts_ChunkUser_IncludesPrecedingContext()
    {
        var first = Prompts.ChunkUser("Hello", "de", new ChunkContext(0, 3, null, null), "f1");
        Assert.DoesNotContain("PRECEDING CONTEXT", first);
        Assert.Contains("part 1 of 3", first);
        Assert.Contains("<f1>\nHello\n</f1>", first);

        var second = Prompts.ChunkUser("World", "de", new ChunkContext(1, 3, "Hello.", "Hallo."), "f2");
        Assert.Contains("PRECEDING CONTEXT", second);
        Assert.Contains("Previous source tail: Hello.", second);
        Assert.Contains("Previous translation tail: Hallo.", second);
        Assert.Contains("part 2 of 3", second);
        Assert.Contains("<f2>\nWorld\n</f2>", second);
    }

    sealed class ChunkCapturingProvider : StubTranslationProvider
    {
        public List<(string Text, string From, ChunkContext Context)> Calls { get; } = [];

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            onUsage?.Invoke(new TokenUsage(10, 5, Estimated: false));
            return Task.FromResult("en");
        }

        public override async IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ChunkContext context,
            [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Calls.Add((text, from, context));
            await Task.Yield();
            var output = $"[{context.Index + 1}:{text.ToUpperInvariant()}]";
            yield return output;
            onUsage?.Invoke(new TokenUsage(100, 50, Estimated: false));
            onCut?.Invoke(false);
        }
    }

    [Fact]
    public async Task Coordinator_ChunksLongInputWithContextProgressAndUsage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-chunk-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example/v1", ApiKey = "k", Model = "m" }],
            StandardProvider = "p",
            StandardModel = "m",
        };
            var history = new History(Path.Combine(dir, "history.db"));
            var provider = new ChunkCapturingProvider();
            using var coordinator = new TranslationCoordinator(provider, settings, history)
            {
                ChunkThreshold = 30,
                MaxChunkChars = 25,
            };

            var source = "First paragraph here.\n\nSecond paragraph here.\n\nThird paragraph.";
            var streamed = new List<string>();
            var progress = new List<(int Current, int Total)>();
            string? detected = null;

            var outcome = await coordinator.TranslateAsync(
                source, "auto", "de", QualityTier.Standard,
                text => streamed.Add(text),
                iso => detected = iso,
                (cur, tot) => progress.Add((cur, tot)));

            Assert.Equal("en", detected);
            Assert.Equal(3, provider.Calls.Count);
            Assert.Equal([(1, 3), (2, 3), (3, 3)], progress);

            // Language detected once and passed to every chunk; context flows from chunk N-1 to N.
            Assert.All(provider.Calls, c => Assert.Equal("en", c.From));
            Assert.Null(provider.Calls[0].Context.PreviousSourceTail);
            Assert.Null(provider.Calls[0].Context.PreviousTranslationTail);
            Assert.Equal("First paragraph here.", provider.Calls[1].Context.PreviousSourceTail);
            Assert.Equal("[1:FIRST PARAGRAPH HERE.]", provider.Calls[1].Context.PreviousTranslationTail);
            Assert.Equal("Second paragraph here.", provider.Calls[2].Context.PreviousSourceTail);
            Assert.Equal("[2:SECOND PARAGRAPH HERE.]", provider.Calls[2].Context.PreviousTranslationTail);

            var expected = "[1:FIRST PARAGRAPH HERE.]\n\n[2:SECOND PARAGRAPH HERE.]\n\n[3:THIRD PARAGRAPH.]";
            Assert.Equal(expected, outcome.Entry.Output);
            Assert.Equal(source, outcome.Entry.Source);
            Assert.Equal(expected, streamed[^1]);

            // Usage aggregates all 3 chunks (3 * 100 = 300, 3 * 50 = 150) plus pending detect (10, 5).
            Assert.Equal(310, outcome.Entry.PromptTokens);
            Assert.Equal(155, outcome.Entry.CompletionTokens);
            Assert.False(outcome.Truncated);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task OpenAiProvider_ChunkedTranslationOverHttpIncludesContext()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-chunk-http-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var prefix = LocalPrefix();
        var bodies = new List<string>();
        var callIndex = 0;
        var listener = StartMock(prefix, async ctx =>
        {
            using (var sr = new StreamReader(ctx.Request.InputStream)) bodies.Add(await sr.ReadToEndAsync());
            var text = Interlocked.Increment(ref callIndex) == 1 ? "Teil eins." : "Teil zwei.";
            await WriteSse(ctx,
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}},\"finish_reason\":\"stop\"}}]}}\n\n",
                "data: [DONE]\n\n");
        });
        var baseUrl = prefix + "v1";
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, ApiKey = "k", Model = "m" }],
                StandardProvider = "p",
                StandardModel = "m",
            };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            var history = new History(Path.Combine(dir, "history.db"));
            using var coordinator = new TranslationCoordinator(provider, settings, history)
            {
                ChunkThreshold = 20,
                MaxChunkChars = 20,
            };

            var source = "Part one here.\n\nPart two here.";
            var outcome = await coordinator.TranslateAsync(source, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(2, bodies.Count);
            Assert.DoesNotContain("PRECEDING CONTEXT", bodies[0]);
            Assert.Contains("PRECEDING CONTEXT", bodies[1]);
            Assert.Contains("Part one here.", bodies[1]);
            Assert.Contains("Teil eins.", bodies[1]);
            Assert.Equal("Teil eins.\n\nTeil zwei.", outcome.Entry.Output);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsViewModel_ChunkThresholdRoundtripAndSanitize()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example/v1", ApiKey = "k", Model = "m" }],
            StandardProvider = "p",
            StandardModel = "m",
        };
        Assert.Equal(TextChunker.LongInputThreshold, settings.ChunkThreshold);

        var vm = new SettingsViewModel(new SettingsService(settings));
        Assert.True(vm.ChunkLongInput);
        Assert.Equal(TextChunker.LongInputThreshold, vm.ChunkThreshold);

        vm.ChunkThreshold = 4000;
        vm.SaveCommand.Execute(null);
        Assert.Equal(4000, settings.ChunkThreshold);

        // Local models have a threshold of their own
        Assert.Equal(TextChunker.LocalLongInputThreshold, vm.LocalChunkThreshold);
        vm.LocalChunkThreshold = 3000;
        Assert.True(vm.IsDirty);
        vm.SaveCommand.Execute(null);
        Assert.Equal(3000, settings.LocalChunkThreshold);

        // Turn off auto-splitting
        vm.ChunkLongInput = false;
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, settings.ChunkThreshold);

        // Reloading keeps it disabled, and re-enabling restores default threshold
        var vm2 = new SettingsViewModel(new SettingsService(settings));
        Assert.False(vm2.ChunkLongInput);
        vm2.ChunkLongInput = true;
        Assert.Equal(TextChunker.LongInputThreshold, vm2.ChunkThreshold);
        vm2.SaveCommand.Execute(null);
        Assert.Equal(TextChunker.LongInputThreshold, settings.ChunkThreshold);
    }

    [Theory]
    [InlineData("http://localhost:11434/v1", TextChunker.LongInputThreshold, 0, 5)]
    [InlineData("https://api.example/v1", TextChunker.LongInputThreshold, 1, 0)]
    [InlineData("http://localhost:11434/v1", 0, 1, 0)] // splitting is turned off
    public async Task Coordinator_SplitsForLocalModelsEarlier(string baseUrl, int chunkThreshold, int wholeRequests, int partRequests)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-chunk-local-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers =
                [
                    new ProviderConfig { Name = "default", BaseUrl = "https://default.example/v1", Model = "m" },
                    new ProviderConfig { Name = "picked", BaseUrl = baseUrl, Model = "m" },
                ],
                ChunkThreshold = chunkThreshold,
            };
            using var history = new History(Path.Combine(dir, "history.db"));
            var provider = new SingleChunkOnlyProvider();
            using var coordinator = new TranslationCoordinator(provider, settings, history);

            var source = string.Join("\n\n", Enumerable.Repeat(new string('a', 1000), 5));
            await coordinator.TranslateAsync(source, "en", "de", QualityTier.Standard, _ => { },
                routeOverride: settings.RouteFor("picked", "m"));

            Assert.Equal(wholeRequests, provider.SingleCalls);
            Assert.Equal(partRequests, provider.ChunkCalls);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ChunkThresholdForLocalRoute_IsNeverAboveTheGeneralOne()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://localhost:11434/v1", Model = "m" }],
        };
        var route = settings.Route(QualityTier.Standard);
        Assert.Equal(TextChunker.LocalLongInputThreshold, settings.ChunkThresholdFor(route));

        settings.ChunkThreshold = 2000; // lowered for a local model before it had a threshold of its own
        Assert.Equal(2000, settings.ChunkThresholdFor(route));

        settings.ChunkThreshold = TextChunker.LongInputThreshold;
        settings.LocalChunkThreshold = 10_000; // a model with a larger context
        Assert.Equal(10_000, settings.ChunkThresholdFor(route));
    }

    [Fact]
    public async Task Coordinator_RespectsDisabledChunkThresholdFromSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-chunk-off-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { ChunkThreshold = 0 };
            var history = new History(Path.Combine(dir, "history.db"));
            var provider = new SingleChunkOnlyProvider();
            using var coordinator = new TranslationCoordinator(provider, settings, history);

            var longText = new string('a', 25_000);
            var outcome = await coordinator.TranslateAsync(longText, "en", "de", QualityTier.Standard, _ => { });
            Assert.Equal(1, provider.SingleCalls);
            Assert.Equal(0, provider.ChunkCalls);
            Assert.Equal("single", outcome.Entry.Output);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Split_PreservesLeadingSeparatorsAndWhitespaceOnlyInputs()
    {
        var withLeading = "\n\n" + new string('a', 15) + "\n\n" + new string('b', 15);
        var chunks = TextChunker.Split(withLeading, maxChunkChars: 20);
        Assert.NotEmpty(chunks);
        Assert.Equal(withLeading, string.Concat(chunks.Select(c => c.Text + c.SeparatorAfter)));

        var whitespaceOnly = string.Concat(Enumerable.Repeat("\n\n", 15));
        var wsChunks = TextChunker.Split(whitespaceOnly, maxChunkChars: 8);
        Assert.NotEmpty(wsChunks);
        Assert.Equal(whitespaceOnly, string.Concat(wsChunks.Select(c => c.Text + c.SeparatorAfter)));
    }

    [Fact]
    public void MaxChunkCharsFor_LocalCjkScalesProportionallyWithThreshold()
    {
        var cjk = new string('中', 100);
        var latin = new string('a', 100);

        // Default local threshold (2500) -> 800 for local CJK, 1500 for local Latin
        Assert.Equal(800, TextChunker.MaxChunkCharsFor(TextChunker.LocalLongInputThreshold, cjk, isLocal: true));
        Assert.Equal(1500, TextChunker.MaxChunkCharsFor(TextChunker.LocalLongInputThreshold, latin, isLocal: true));

        // Raised local threshold scales proportionally instead of staying capped at 800
        Assert.Equal(1600, TextChunker.MaxChunkCharsFor(5_000, cjk, isLocal: true));
        Assert.Equal(3200, TextChunker.MaxChunkCharsFor(10_000, cjk, isLocal: true));

        // Lowered local threshold clamps to minimum 500 (and below 500 never throws ArgumentException)
        Assert.Equal(500, TextChunker.MaxChunkCharsFor(1_000, cjk, isLocal: true));
        Assert.Equal(300, TextChunker.MaxChunkCharsFor(300));
        Assert.Equal(300, TextChunker.MaxChunkCharsFor(300, cjk, isLocal: true));
        Assert.Equal(300, TextChunker.MaxChunkCharsFor(300, latin, isLocal: false));

        // Cloud CJK is unaffected by the local CJK ratio
        Assert.Equal(12_000, TextChunker.MaxChunkCharsFor(20_000, cjk, isLocal: false));
    }

    sealed class SingleChunkOnlyProvider : StubTranslationProvider
    {
        public int SingleCalls { get; private set; }
        public int ChunkCalls { get; private set; }

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            SingleCalls++;
            await Task.Yield();
            yield return "single";
            onCut?.Invoke(false);
        }

        public override async IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, ChunkContext context,
            [EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            ChunkCalls++;
            await Task.Yield();
            yield return "chunk";
            onCut?.Invoke(false);
        }
    }
}
