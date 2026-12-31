using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>Per-paragraph storage, positional LCS reuse, single latest version, exact version restore, and 50% character thresholds.</summary>
public partial class SelfTest
{
    static string NumberedParagraph(int number, string body = "Some words of the text.") =>
        $"Paragraph {number}. " + string.Concat(Enumerable.Repeat(body + " ", 8)).Trim();

    static string ParagraphList(params string[] paragraphs) => string.Join("\n\n", paragraphs);

    // ---- 1. per-paragraph storage ---------------------

    [Fact]
    public Task PartStorage_StoresEveryUnitSeparately() => WithMarks(Echo(),
        async (vm, http, history, _) =>
        {
            var text = ManyParagraphs(30);

            await Translate(vm, text);

            Assert.Single(http.Bodies);
            var entry = Assert.Single(history.Entries);
            Assert.NotNull(entry.Parts);
            var places = entry.Parts!.Places;
            Assert.Equal(30, places.Count);

            var expectedParagraphs = text.Split("\n\n");
            for (var i = 0; i < 30; i++)
            {
                var src = entry.Source.Substring(places[i].SourceStart, places[i].SourceLength);
                var dst = entry.OriginalOutput.Substring(places[i].OutputStart, places[i].OutputLength);
                Assert.Equal(expectedParagraphs[i], src);
                Assert.Equal(Translated(expectedParagraphs[i]), dst);
            }
        });

    // ---- 2. positional LCS reuse ---------------------

    [Fact]
    public Task PositionalReuse_MovedShortLineIsRetranslated() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var p1 = NumberedParagraph(1);
            var p2 = NumberedParagraph(2);
            var p3 = NumberedParagraph(3);
            var p4 = NumberedParagraph(4);
            var p5 = NumberedParagraph(5);
            var p6 = NumberedParagraph(6);
            var p7 = NumberedParagraph(7);
            var p8 = NumberedParagraph(8);

            var v1 = ParagraphList(p1, "Да.", p2, p3, p4, p5, p6, p7, p8);
            var v2 = ParagraphList(p1, p2, p3, p4, p5, p6, p7, p8, "Да.");
            await Translate(vm, v1);
            var before = http.Bodies.Count;

            await Translate(vm, v2);

            Assert.Equal(before + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.Contains("Да.", sent);
            Assert.DoesNotContain("Paragraph 1.", sent);
            Assert.DoesNotContain("Paragraph 8.", sent);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task PositionalReuse_RepeatedShortLinesKeepOwnPosition() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body)) return Task.FromResult(TextAnswer(EditFirstEchoAnswer(body)));
            if (IsEditSecondRequest(body)) return Task.FromResult(TextAnswer("NONE"));
            var yesIndex = 0;
            var answer = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
            {
                if (line.Length == 0 || IsMarkLine(line)) return line;
                if (line == "Да.") return $"Yes{++yesIndex}.";
                return "de " + line;
            }));
            return Task.FromResult(TextAnswer(answer));
        },
        async (vm, http, _, _) =>
        {
            var p1 = NumberedParagraph(1);
            var p2 = NumberedParagraph(2);
            var p3 = NumberedParagraph(3);
            var p4 = NumberedParagraph(4);
            var p5 = NumberedParagraph(5);
            var p6 = NumberedParagraph(6);
            var p7 = NumberedParagraph(7);
            var p8 = NumberedParagraph(8);

            var v1 = ParagraphList(p1, "Да.", p2, p3, p4, "Да.", p5, p6, p7, p8);
            var v2 = ParagraphList(p1, p2, p3, p4, "Да.", p5, p6, p7, p8);
            await Translate(vm, v1);
            Assert.Contains("Yes1.", vm.OutputText);
            Assert.Contains("Yes2.", vm.OutputText);
            var before = http.Bodies.Count;

            await Translate(vm, v2);

            Assert.Equal(before + 1, http.Bodies.Count); // removal-only R4 (no B1)
            Assert.True(IsEditSecondRequest(http.Bodies[^1]));
            Assert.DoesNotContain("Yes1.", vm.OutputText);
            Assert.Contains("Yes2.", vm.OutputText);
        });

    // ---- 3. single latest version only ---------------------

    [Fact]
    public Task SingleLatestVersion_DoesNotPullFromOlderVersion() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(10);
            var v2 = v1.Replace("Paragraph 1. Some words", "Paragraph 1. Changed words");
            var v3 = v1.Replace("Paragraph 10. Some words", "Paragraph 10. New words");

            await Translate(vm, v1);
            await Translate(vm, v2);
            var before = http.Bodies.Count;

            await Translate(vm, v3);

            Assert.Equal(before + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.Contains("Paragraph 1. Some words", sent);
            Assert.Contains("Paragraph 10. New words", sent);
            Assert.DoesNotContain("Paragraph 5.", sent);
            Assert.Equal(Translated(v3), vm.OutputText);
        });

    // ---- 4. exact earlier-version restore ---------------------

    [Fact]
    public Task VersionRestore_ReturnsCachedWithZeroRequestsAndUpdatesNewest()
    {
        var runNumber = 0;
        return WithMarks(
            (body, _) =>
            {
                if (IsEditSecondRequest(body)) return Task.FromResult(TextAnswer("NONE"));
                var tag = $"r{++runNumber}";
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var missing = MissingCodesOf(user);
                    return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code => $"[[{code}]]\n{tag} " + srcUnits[code]))));
                }
                var answer = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                    line.Length == 0 || IsMarkLine(line) ? line : $"{tag} " + line));
                return Task.FromResult(TextAnswer(answer));
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await Translate(vm, v1);
                var v1Output = vm.OutputText;
                Assert.Contains("r1 Paragraph 5.", v1Output);

                await Translate(vm, v2);
                var v2Output = vm.OutputText;
                Assert.Contains("r2 Paragraph 5.", v2Output);
                var beforeUndo = http.Bodies.Count;

                // undo back to v1: 0 requests, exact v1 output, becomes newest entry
                await Translate(vm, v1);
                Assert.Equal(beforeUndo, http.Bodies.Count);
                Assert.Equal(v1Output, vm.OutputText);
                Assert.Equal(3, history.Entries.Count);
                Assert.Equal(v1, history.Entries[0].Source);
                Assert.Equal(v1Output, history.Entries[0].Output);
                Assert.Equal(0, history.Entries[0].Cost);
                Assert.NotNull(history.Entries[0].Parts);

                // editing after undo reuses v1's parts, not v2's
                var v3 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Third words");
                await Translate(vm, v3);
                Assert.Equal(beforeUndo + 2, http.Bodies.Count);
                Assert.Contains("r1 Paragraph 5.", vm.OutputText);
                Assert.DoesNotContain("r2 Paragraph 5.", vm.OutputText);
                Assert.Contains("r3 Paragraph 6.", vm.OutputText);

                // undo back to v1 again (0 requests), then translate v1 anew (same newest completed text -> full retranslation)
                var beforeSecondUndo = http.Bodies.Count;
                await Translate(vm, v1);
                Assert.Equal(beforeSecondUndo, http.Bodies.Count);
                await Translate(vm, v1);
                Assert.Equal(beforeSecondUndo + 1, http.Bodies.Count);
                Assert.Contains("Paragraph 1.", SourceOf(http.Bodies[^1]));
                Assert.Contains("Paragraph 10.", SourceOf(http.Bodies[^1]));
            });
    }

    [Fact]
    public Task VersionRestore_SkipsVersionWithTooShortPart()
    {
        var makeTooShort = true;
        return WithMarks(
            (body, _) =>
            {
                var source = SourceOf(body);
                var answer = string.Join('\n', source.Split('\n').Select(line =>
                {
                    if (line.Length == 0 || IsMarkLine(line)) return line;
                    if (makeTooShort && line.Contains("MarkerFive")) return "short.";
                    return "de " + line;
                }));
                return Task.FromResult(TextAnswer(answer));
            },
            async (vm, http, _, _) =>
            {
                var paragraphs = Enumerable.Range(1, 10).Select(i =>
                    i == 5 ? "MarkerFive. " + new string('x', 350) : NumberedParagraph(i)).ToArray();
                var v1 = ParagraphList(paragraphs);
                var v2 = v1.Replace("Paragraph 1. Some words", "Paragraph 1. Changed words");

                await Translate(vm, v1);
                Assert.Contains("short.", vm.OutputText);
                makeTooShort = false;
                await Translate(vm, v2);
                var beforeUndo = http.Bodies.Count;

                // v1 had an incomplete (too short) part, so it must NOT be restored with 0 requests
                await Translate(vm, v1);
                Assert.True(http.Bodies.Count > beforeUndo);
                Assert.DoesNotContain("short.", vm.OutputText);
            });
    }

    // ---- 5. document identity (>= 50% of finished text by chars) ---------------------

    [Fact]
    public Task DocumentIdentity_SharedSignatureDoesNotReplaceOrReuse()
    {
        var sent = 0;
        var hangOnFourth = true;
        const string signature = "Best regards, Alexandra Montgomery, Senior Systems Architect at Northwind Industrial Logistics Corporation.";
        var letter1 = ParagraphList(
            "Dear Director, we completed the first quarterly warehouse audit across all three northern sites yesterday.",
            "The inventory reconciliation matched every shipping manifest except for two pallets held at customs.",
            signature,
            "Please confirm whether you want the supplemental inspection report delivered on Monday morning.");
        var letter2 = ParagraphList(
            "Hello Marcus, thank you for sending the updated electrical schematic for the harbor maintenance facility.",
            "Our engineering team reviewed the breaker load calculations and approved the proposed transformer layout.",
            signature);

        return WithCosts(async (_, ct) =>
            {
                var n = ++sent;
                if (hangOnFourth && n == 4) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}.");
            },
            async (vm, http, history, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 150;
                vm.InputText = letter1;
                var run = vm.TranslateAsync();
                await UntilTrue(() => sent == 4);
                vm.StopCommand.Execute(null);
                await run;

                hangOnFourth = false;
                var beforeLetter2 = http.Bodies.Count;
                await Translate(vm, letter2);

                // signature is < 50% of letter1's finished chars (108 / 316 = 34%), so letter2 is another document
                Assert.Equal(2, history.Entries.Count);
                Assert.Contains(history.Entries, e => e.Source == letter1);
                Assert.Contains(history.Entries, e => e.Source == letter2);
                Assert.Equal(3, http.Bodies.Count - beforeLetter2);
                Assert.Contains(http.Bodies.Skip(beforeLetter2), body => SourceOf(body).Contains("Alexandra Montgomery"));
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Fact]
    public Task IsReplacedBy_SharedSignatureDoesNotReplaceUnfinishedRun()
    {
        var sent = 0;
        const string signature = "Best regards, Alexandra Montgomery, Senior Systems Architect at Northwind Industrial Logistics Corporation.";
        var letter1 = ParagraphList(
            "Dear Director, we completed the first quarterly warehouse audit across all three northern sites yesterday.",
            "The inventory reconciliation matched every shipping manifest except for two pallets held at customs.",
            signature,
            "Please confirm whether you want the supplemental inspection report delivered on Monday morning.");
        var letter2 = ParagraphList(
            "Hello Marcus, thank you for sending the updated electrical schematic for the harbor maintenance facility.",
            "Our engineering team reviewed the breaker load calculations and approved the proposed transformer layout.",
            signature);

        return WithCosts(async (_, ct) =>
            {
                var n = ++sent;
                if (n == 4) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}.");
            },
            async (_, http, history, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 150;
                var first = coordinator.TranslateAsync(letter1, "en", "de", QualityTier.Standard, _ => { });
                await UntilTrue(() => sent == 4);

                await coordinator.TranslateAsync(letter2, "en", "de", QualityTier.Standard, _ => { });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

                // signature is < 50% of letter1's finished chars, so letter1 is saved separately when replaced by letter2
                Assert.Equal(2, history.Entries.Count);
                Assert.Contains(history.Entries, e => e.Source == letter1);
                Assert.Contains(history.Entries, e => e.Source == letter2);
                Assert.Equal(7, http.Bodies.Count);
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Fact]
    public Task DocumentIdentity_CharacterThresholdNotCountThreshold() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var longPara = "Main body. " + string.Concat(Enumerable.Repeat("Substantial paragraph content here. ", 45)).Trim();
            var s1 = "Short line one here.";
            var s2 = "Short line two here.";
            var s3 = "Short line three here.";
            var s4 = "Short line four here.";
            var v1 = ParagraphList(longPara, s1, s2, s3, s4);
            // 4 of 5 units changed (80% by count), but only ~80 / 1600 chars (~5% by chars)
            var v2 = ParagraphList(longPara, "Edited one here.", "Edited two here.", "Edited three here.", "Edited four here.");

            await Translate(vm, v1);
            var before = http.Bodies.Count;

            await Translate(vm, v2);

            Assert.Equal(before + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.DoesNotContain("Substantial paragraph content", sent);
            Assert.Contains("Edited one here.", sent);
            Assert.Contains("Edited four here.", sent);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task IsReplacedBy_UsesCharacterThresholdNotCountThreshold()
    {
        var sent = 0;
        var longPara = "Main body. " + string.Concat(Enumerable.Repeat("Substantial paragraph content here. ", 25)).Trim();
        var s1 = "Short opening section. " + string.Concat(Enumerable.Repeat("Opening words here. ", 8)).Trim();
        var s2 = "Short closing section. " + string.Concat(Enumerable.Repeat("Closing words here. ", 8)).Trim();
        var tail = "Tail pending section. " + string.Concat(Enumerable.Repeat("Pending words here. ", 45)).Trim();
        var v1 = ParagraphList(s1, longPara, s2, tail);
        var v2 = ParagraphList(
            s1.Replace("Opening", "Edited opening"),
            longPara,
            s2.Replace("Closing", "Edited closing"),
            tail);

        return WithCosts(async (body, ct) =>
            {
                var n = ++sent;
                if (n == 4) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}: {SourceOf(body)}");
            },
            async (vm, _, history, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 1000;
                var first = coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                await UntilTrue(() => sent == 4);

                // s1 and s2 changed while longPara stayed (> 50% of finished chars, only 1/3 by chunk count)
                var second = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

                Assert.Single(history.Entries);
                Assert.Equal(v2, second.Entry.Source);
                Assert.Contains("T2:", second.Entry.Output);
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    // ---- 6. whole-text threshold (>= 50% of max(old, new) chars changed) ---------------------

    [Fact]
    public Task WholeTextThreshold_HalfEditedSendsWholeText() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10);
            var edited = string.Join("\n\n", text.Split("\n\n")
                .Select((p, i) => i < 5 ? p.Replace("Some words", "Other words") : p));

            await Translate(vm, text);
            var before = http.Bodies.Count;

            await Translate(vm, edited);

            Assert.Equal(before + 1, http.Bodies.Count);
            var sent = SourceOf(http.Bodies[^1]);
            Assert.Contains("Paragraph 1.", sent);
            Assert.Contains("Paragraph 10.", sent);
            Assert.Equal(Translated(edited), vm.OutputText);
        });

    [Fact]
    public Task WholeTextThreshold_LessThanHalfEditedSendsOnlyEditedParts() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10);
            var edited = string.Join("\n\n", text.Split("\n\n")
                .Select((p, i) => i < 4 ? p.Replace("Some words", "Other words") : p));

            await Translate(vm, text);
            var before = http.Bodies.Count;

            await Translate(vm, edited);

            Assert.Equal(before + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.Contains("Paragraph 1.", sent);
            Assert.Contains("Paragraph 4.", sent);
            Assert.DoesNotContain("Paragraph 5.", sent);
            Assert.DoesNotContain("Paragraph 10.", sent);
            Assert.Equal(Translated(edited), vm.OutputText);
        });

    [Fact]
    public Task WholeTextThreshold_UsesLargerOfOldAndNewText() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            // growing from 10 paragraphs to 21 paragraphs: matched chars < 50% of new text (10/21 < 0.5)
            var v1 = ManyParagraphs(10);
            var v2 = v1 + "\n\n" + string.Join("\n\n", Enumerable.Range(11, 11).Select(i => NumberedParagraph(i)));

            await Translate(vm, v1);
            var before = http.Bodies.Count;

            await Translate(vm, v2);

            Assert.Equal(before + 1, http.Bodies.Count);
            var sent = SourceOf(http.Bodies[^1]);
            Assert.Contains("Paragraph 1.", sent);
            Assert.Contains("Paragraph 21.", sent);
        });

    // ---- 7. regression and edge-case coverage ---------------------

    [Theory]
    [InlineData(true)]  // prefix single-unit match must not block multi-unit match
    [InlineData(false)] // suffix single-unit match must not block multi-unit match
    public void SplitAroundInOrder_PrefixOrSuffixDoesNotBlockLongMultiUnitMatch(bool isPrefix)
    {
        var longPara = "Main body. " + string.Concat(Enumerable.Repeat("Substantial paragraph content here. ", 10)).Trim();
        string[] previousParts = isPrefix
            ? ["Да.", "Да.\n\n" + longPara]
            : [longPara + "\n\nДа.", "Да."];
        var text = isPrefix ? "Да.\n\n" + longPara : longPara + "\n\nДа.";

        var (chunks, matchedParts) = TextChunker.SplitAroundInOrder(text, text.Length, previousParts);

        Assert.Single(chunks);
        Assert.Equal(isPrefix ? 1 : 0, matchedParts[0]);
        Assert.Equal(text, chunks[0].Text);
        Assert.Equal(text.Length, TextChunker.MatchedCharsInOrder(text, text.Length, previousParts));
    }

    [Fact]
    public void PartMarks_ReturnsNullWhenFewerThanTwoCodesRemain()
    {
        // leave only one valid 3-character checksummed code ("aaa") out of the text
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var used = from a in Enumerable.Range(0, alphabet.Length)
                   from b in Enumerable.Range(0, alphabet.Length)
                   let code = $"{alphabet[a]}{alphabet[b]}{alphabet[(a + 2 * b) * 10 % alphabet.Length]}"
                   where code != "aaa"
                   select code;
        var text = ManyParagraphs(20) + "\n\n" + string.Join(' ', used);

        Assert.Null(PartMarks.For(text));
    }

    [Fact]
    public Task VersionRestore_SkipsOverlappingOrUncoveredPlaces() => WithMarks(Echo(),
        async (vm, http, history, _) =>
        {
            var v1 = ManyParagraphs(10);
            var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Changed words");

            await Translate(vm, v1);
            var v1Entry = history.Entries[0];
            // replace v1's stored places with overlapping / incomplete places (like a legacy or corrupted entry)
            var badPlaces = new List<TranslationPart>
            {
                v1Entry.Parts!.Places[0],
                v1Entry.Parts.Places[0], // overlaps place 0 and leaves paragraphs 2..10 uncovered
            };
            history.Remove([v1Entry]);
            history.Add(v1Entry with { Parts = v1Entry.Parts with { Places = badPlaces } });

            await Translate(vm, v2);
            var beforeUndo = http.Bodies.Count;

            await Translate(vm, v1);
            Assert.True(http.Bodies.Count > beforeUndo);
            Assert.Equal(Translated(v1), vm.OutputText);
        });

    [Fact]
    public async Task VersionRestore_SavesOlderBeforeCommitAndKeepsZeroCost()
    {
        var sent = 0;
        var hangOnSeventh = false;
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider], Transliteration = false, ChunkThreshold = 500, TranslateOnlyChangedCloud = true };
            using var history = new History(dir);
            using var handler = new CostsHandler(async (body, ct) =>
            {
                var n = Interlocked.Increment(ref sent);
                if (hangOnSeventh && n == 3) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}: " + SourceOf(body));
            });
            using var http = new HttpClient(handler);
            var api = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(api, settings, history) { ChunkThreshold = 500, MaxChunkChars = 300, IsMidnight = true };

            var v1 = ManyParagraphs(6);
            var v1Edit = v1.Replace("Paragraph 3. Some words", "Paragraph 3. Edited words");
            var unrelated = string.Join("\n\n", Enumerable.Range(1, 6).Select(i =>
                $"Unrelated block {i}. " + string.Concat(Enumerable.Repeat("Different content altogether. ", 6)).Trim()));

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            await coordinator.TranslateAsync(v1Edit, "en", "de", QualityTier.Standard, _ => { });

            // start unrelated document, complete chunks 1..2 (billed), cancel on chunk 3
            sent = 0;
            hangOnSeventh = true;
            var run = coordinator.TranslateAsync(unrelated, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => Volatile.Read(ref sent) == 3);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            // restore v1: must save unrelated unfinished entry FIRST (with its billed cost), then commit restored v1 at index 0 with zero cost
            hangOnSeventh = false;
            var beforeRestore = handler.Bodies.Count;
            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(beforeRestore, handler.Bodies.Count);
            Assert.Equal(v1, history.Entries[0].Source);
            Assert.Equal(0, history.Entries[0].Cost);
            Assert.Equal(unrelated, history.Entries[1].Source);
            Assert.True(history.Entries[1].Cost > 0);
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public Task VersionRestore_SkipsUncoveredGapAndEmptyShortTranslation() => WithMarks(Echo(),
        async (vm, http, history, _) =>
        {
            var v1 = ManyParagraphs(10);
            var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Changed words");

            await Translate(vm, v1);
            var v1Entry = history.Entries[0];
            // skip place 1 (non-overlapping uncovered translatable gap)
            var gapPlaces = v1Entry.Parts!.Places.Where((_, idx) => idx != 1).ToList();
            history.Remove([v1Entry]);
            history.Add(v1Entry with { Parts = v1Entry.Parts with { Places = gapPlaces } });

            await Translate(vm, v2);
            var beforeUndo1 = http.Bodies.Count;
            await Translate(vm, v1);
            Assert.True(http.Bodies.Count > beforeUndo1);

            // replace v1's place 0 with an empty output for a short translatable paragraph (< 300 chars),
            // removing its translated text from OriginalOutput so AreOrderedPlaces still sees full coverage
            var latestV1 = history.Entries[0];
            var p0 = latestV1.Parts!.Places[0];
            var droppedLen = p0.OutputLength;
            var shorterOutput = latestV1.OriginalOutput.Remove(p0.OutputStart, droppedLen);
            var emptyPlaces = latestV1.Parts.Places
                .Select((p, idx) => idx == 0 ? p with { OutputLength = 0 } : p with { OutputStart = p.OutputStart - droppedLen })
                .ToList();
            history.Remove([latestV1]);
            history.Add(latestV1 with
            {
                Output = shorterOutput,
                OriginalOutput = shorterOutput,
                Parts = latestV1.Parts with { Places = emptyPlaces },
            });

            await Translate(vm, v2);
            var beforeUndo2 = http.Bodies.Count;
            await Translate(vm, v1);
            Assert.True(http.Bodies.Count > beforeUndo2);
            Assert.Equal(Translated(v1), vm.OutputText);
        });

    [Fact]
    public Task VersionRestore_SaveToHistoryFalseUpdatesLastLongRun()
    {
        var runNumber = 0;
        return WithMarks(
            (body, _) =>
            {
                if (IsEditSecondRequest(body)) return Task.FromResult(TextAnswer("NONE"));
                var tag = $"r{++runNumber}";
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var missing = MissingCodesOf(user);
                    return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code => $"[[{code}]]\n{tag} " + srcUnits[code]))));
                }
                var answer = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                    line.Length == 0 || IsMarkLine(line) ? line : $"{tag} " + line));
                return Task.FromResult(TextAnswer(answer));
            },
            async (_, http, history, coordinator) =>
            {
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: true);
                await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: true);
                var entriesBefore = history.Entries.Count;
                var beforeUndo = http.Bodies.Count;

                // restore v1 without saving to history: 0 requests, no new entry, lastLongRun becomes v1
                var restored = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: false);
                Assert.Equal(beforeUndo, http.Bodies.Count);
                Assert.Equal(entriesBefore, history.Entries.Count);
                Assert.Contains("r1 Paragraph 5.", restored.Entry.Output);

                // follow-up edit reuses v1's parts (r1), not v2's (r2)
                var v3 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Third words");
                var edited = await coordinator.TranslateAsync(v3, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: true);
                Assert.Equal(beforeUndo + 2, http.Bodies.Count);
                Assert.Contains("r1 Paragraph 5.", edited.Entry.Output);
                Assert.DoesNotContain("r2 Paragraph 5.", edited.Entry.Output);
                Assert.Contains("r3 Paragraph 6.", edited.Entry.Output);

                // restore v1 again with saveToHistory:false, then translate v1 again -> re-translates whole
                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: false);
                var beforeRepeat = http.Bodies.Count;
                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: true);
                Assert.Equal(beforeRepeat + 1, http.Bodies.Count);
                Assert.Contains("Paragraph 1.", SourceOf(http.Bodies[^1]));
                Assert.Contains("Paragraph 10.", SourceOf(http.Bodies[^1]));
            });
    }

    [Fact]
    public Task VersionRestore_SkipsVersionWithMissingSecretPlaceholder()
    {
        var dropPlaceholder = true;
        return WithMarks(
            (body, _) =>
            {
                var answer = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                {
                    if (line.Length == 0 || IsMarkLine(line)) return line;
                    var translated = "de " + line;
                    return dropPlaceholder ? translated.Replace("⟪SECRET_1a2b3c4d_1⟫", "") : translated;
                }));
                return Task.FromResult(TextAnswer(answer));
            },
            async (vm, http, _, coordinator) =>
            {
                var paragraphs = Enumerable.Range(1, 10).Select(i =>
                    i == 5 ? "Paragraph 5. Marker ⟪SECRET_1a2b3c4d_1⟫ stays here. " + string.Concat(Enumerable.Repeat("Some words of the text. ", 6)).Trim() : NumberedParagraph(i)).ToArray();
                var v1 = ParagraphList(paragraphs);
                var v2 = v1.Replace("Paragraph 1. Some words", "Paragraph 1. Changed words");

                var first = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                Assert.Single(http.Bodies);
                Assert.DoesNotContain("⟪SECRET_1a2b3c4d_1⟫", first.Entry.Output);
                dropPlaceholder = false;
                await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
                Assert.Equal(3, http.Bodies.Count); // P1 (edited) and P5 (incomplete placeholder)
                var beforeUndo = http.Bodies.Count;

                // v1 lost a secret placeholder, so it must NOT be restored with 0 requests
                var undone = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                Assert.True(http.Bodies.Count > beforeUndo);
                Assert.Contains("⟪SECRET_1a2b3c4d_1⟫", undone.Entry.Output);
            });
    }

    // ---- 8. blank line after code line (seeds 7248 and 4930) ---------------------

    [Theory]
    [InlineData("\n", "\n\n")]
    [InlineData("\r\n", "\r\n\r\n")]
    [InlineData("\n", "\n   \t \n")]
    public void PartMarks_BlankLineAfterCodeMovesToPreviousGapAndKeepsIndentation(string nl, string blankAfterCode)
    {
        var text = string.Join(nl + nl,
            "Paragraph 1. " + string.Concat(Enumerable.Repeat("Some words of the text. ", 12)).Trim(),
            "    if (x > 0)" + nl + "        return;",
            "    - nested item one" + nl + "        - nested item two",
            "\u3000Paragraph 4 begins with a full width space. " + string.Concat(Enumerable.Repeat("More words here. ", 12)).Trim(),
            "Paragraph 5. " + string.Concat(Enumerable.Repeat("Closing words of the text. ", 40)).Trim());
        var marks = PartMarks.For(text)!;
        Assert.True(marks.Units.Count >= 5);

        // model emits a blank line directly after every code line after the first
        var firstCode = true;
        var translated = string.Join('\n', marks.Text.Split('\n').Select(line =>
            line.Trim().Length == 0 || IsMarkLine(line) ? line
                : line.Insert(Regex.Match(line, @"^\s*(?:(?:-|\d{1,3}\.)[ \t]+)?").Length, "de ")));
        var answer = Regex.Replace(translated, @"\[\[[a-hjkmnp-z2-9]{3}\]\]\r?\n", match =>
        {
            if (firstCode) { firstCode = false; return match.Value; }
            return match.Value.TrimEnd('\r', '\n') + blankAfterCode;
        });

        var cut = marks.Cut(answer);

        Assert.Equal(marks.Units.Count, cut.Count);
        Assert.Equal(6, cut.Count);
        for (var i = 1; i < cut.Count; i++)
        {
            Assert.False(cut[i].Translation.StartsWith('\n') || cut[i].Translation.StartsWith('\r'),
                $"cut[{i}] starts with a line break: {cut[i].Translation[..Math.Min(30, cut[i].Translation.Length)]}");
        }
        Assert.StartsWith("    de if (x > 0)", cut[1].Translation);
        Assert.StartsWith("    - de nested item one", cut[2].Translation);
        Assert.StartsWith("        - de nested item two", cut[3].Translation);
        Assert.StartsWith("\u3000de Paragraph 4", cut[4].Translation);
        Assert.Equal(marks.Show(answer), string.Concat(cut.Select(p => p.Translation + p.Gap)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // indented list and code lines
    public Task BlankLineAfterCode_ReusedPieceAsFirstParagraphHasNoLeadingBlankLineAndKeepsIndentation(bool indented) =>
        WithRestarts(
            (body, _) =>
            {
                var translated = Translated(SourceOf(body));
                var firstCode = true;
                var answer = Regex.Replace(translated, @"\[\[[a-hjkmnp-z2-9]{3}\]\]\n", match =>
                {
                    if (firstCode) { firstCode = false; return match.Value; }
                    return match.Value + "\n";
                });
                return Task.FromResult(TextAnswer(answer));
            },
            async (start, http, settings) =>
            {
                settings.ChunkThreshold = 20_000;
                var p1 = NumberedParagraph(1);
                var p2 = indented
                    ? "    if (ready > 0)\n        return;"
                    : NumberedParagraph(2);
                var p3 = indented
                    ? "    - nested item three\n        - deeper item"
                    : NumberedParagraph(3);
                var tail = Enumerable.Range(4, 10).Select(i => NumberedParagraph(i));
                var v1 = ParagraphList([p1, p2, p3, .. tail]);
                var v2 = ParagraphList([p2, p3, .. tail]);

                var first = start();
                first.Coordinator.MaxChunkChars = null;
                await first.Coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                var entry = Assert.Single(first.History.Entries);
                Assert.NotNull(entry.Parts);
                Assert.All(entry.Parts!.Places, place =>
                {
                    var outText = entry.OriginalOutput.Substring(place.OutputStart, place.OutputLength);
                    Assert.False(outText.StartsWith('\n') || outText.StartsWith('\r'),
                        $"stored place starts with newline: {outText[..Math.Min(40, outText.Length)]}");
                });

                var second = start();
                second.Coordinator.MaxChunkChars = null;
                var outcome = await second.Coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

                Assert.Equal(2, http.Bodies.Count); // whole + removal-only R4 (no B1)
                Assert.True(IsEditSecondRequest(http.Bodies[1]));
                Assert.Equal(Translated(v2), outcome.Entry.Output);
            });

    // ---- 9. Unicode, CRLF, invisible chars ---------------------

    [Theory]
    [InlineData("crlf")]
    [InlineData("emoji")]
    [InlineData("rtl")]
    [InlineData("cjk")]
    [InlineData("invisible")]
    public Task UnicodeAndLayouts_ReuseAndExactRestoreWork(string kind) => WithMarks(
        (body, _) =>
        {
            if (IsEditSecondRequest(body)) return Task.FromResult(TextAnswer("NONE"));
            if (IsEditFirstRequest(body))
            {
                var user = ContentOf(body, "user");
                var nonce = NonceOfRequest(body);
                var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                var missing = MissingCodesOf(user);
                return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code =>
                    $"[[{code}]]\n" + string.Join('\n', srcUnits[code].Split('\n').Select(line =>
                        line.Trim().Length == 0 ? line : "tr " + line))))));
            }
            var src = SourceOf(body);
            var ans = string.Join('\n', src.Split('\n').Select(line =>
                line.Trim().Length == 0 || IsMarkLine(line.TrimEnd('\r')) ? line : "tr " + line));
            return Task.FromResult(TextAnswer(ans));
        },
        async (_, http, history, coordinator) =>
        {
            var nl = kind == "crlf" ? "\r\n" : "\n";
            var sep = nl + nl;
            string Block(int i) => kind switch
            {
                "crlf" => $"Paragraph {i}. First line of the block.{nl}Second line of the block {i}. " + string.Concat(Enumerable.Repeat("Words here. ", 10)).Trim(),
                "emoji" => $"😀 Paragraph {i} 👨‍👩‍👧‍👦 with emoji and surrogate pairs 🎉🚀. " + string.Concat(Enumerable.Repeat("Text words. ", 10)).Trim(),
                "rtl" => $"الفقرة {i} من النص العربي مع كلمة שלום {i}. " + string.Concat(Enumerable.Repeat("كلمات إضافية هنا. ", 10)).Trim(),
                "cjk" => $"第{i}段中文内容包含多个句子。这里还有一些用来凑长度的测试文字。" + string.Concat(Enumerable.Repeat("继续添加一些测试句子。", 14)),
                _ => $"Para\u200Bgraph {i}\uFEFF with\u00AD invisible\u2060 chars. " + string.Concat(Enumerable.Repeat("More words here. ", 10)).Trim(),
            };
            var v1 = string.Join(sep, Enumerable.Range(1, 10).Select(Block));
            var v2 = v1.Replace(Block(5), Block(5) + " X");

            var first = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            Assert.Single(http.Bodies);
            Assert.NotNull(first.Entry.Parts);
            Assert.True(first.Entry.Parts!.Places.Count >= 10);

            var edited = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
            Assert.Equal(3, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[1]);
            Assert.Contains("X", sent);
            Assert.DoesNotContain(kind switch { "cjk" => "第1段", "rtl" => "الفقرة 1 ", _ => "Paragraph 1 " }, sent);
            Assert.DoesNotContain(kind switch { "cjk" => "第10段", "rtl" => "الفقرة 10 ", _ => "Paragraph 10 " }, sent);
            var expectedV2 = string.Join('\n', v2.Split('\n').Select(line =>
                line.Trim().Length == 0 ? line : "tr " + line));
            Assert.Equal(TextRules.StripHidden(expectedV2).Replace("\r", ""), edited.Entry.Output.Replace("\r", ""));

            // exact restore of v1: 0 new requests
            var restored = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            Assert.Equal(3, http.Bodies.Count);
            Assert.Equal(first.Entry.Output, restored.Entry.Output);
        });

    // ---- 10. exact boundary limits ---------------------

    [Theory]
    [InlineData(999, 1001, false)]  // 2*999 = 1998 < 2000 (1 below 50%)
    [InlineData(1000, 1000, true)]  // 2*1000 = 2000 == 2000 (exactly 50%)
    [InlineData(1001, 999, true)]   // 2*1001 = 2002 > 2000 (1 above 50%)
    public Task DocumentIdentity_ExactBoundaryForNewestRunOfDocument(int keptLen, int changedLen, bool expectsSameDoc)
    {
        static string Sized(string tag, int len) => (tag + new string('a', len))[..len];
        var kept = Sized("K1 ", keptLen);
        var oldPart = Sized("E1 ", changedLen);
        var newPart = Sized("E2 ", changedLen);
        var v1 = kept + "\n\n" + oldPart;
        var v2 = kept + "\n\n" + newPart;

        return WithCosts((body, _) => Task.FromResult(TextAnswer("tr " + SourceOf(body))),
            async (_, http, _, _, coordinator) =>
            {
                coordinator.ChunkThreshold = 500;
                coordinator.MaxChunkChars = 1200;

                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                var before = http.Bodies.Count;

                await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
                var sentAll = string.Join("\n", http.Bodies.Skip(before).Select(SourceOf));

                if (expectsSameDoc)
                {
                    Assert.DoesNotContain("K1 ", sentAll);
                    Assert.Contains("E2 ", sentAll);
                }
                else
                {
                    Assert.Contains("K1 ", sentAll);
                    Assert.Contains("E2 ", sentAll);
                }
            }, s => { s.Transliteration = false; s.ChunkThreshold = 500; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Theory]
    [InlineData(999, 1001, false)]  // 2*999 = 1998 < 2000
    [InlineData(1000, 1000, true)]  // 2*1000 = 2000 == 2000
    [InlineData(1001, 999, true)]   // 2*1001 = 2002 > 2000
    public async Task IsReplacedBy_ExactBoundary(int keptLen, int changedLen, bool expectsReplaced)
    {
        static string Sized(string tag, int len) => (tag + new string('b', len))[..(len - 1)] + ".";
        var kept = Sized("K1 ", keptLen);
        var oldPart = Sized("E1 ", changedLen);
        var newPart = Sized("E2 ", changedLen);
        var tail = Sized("T1 ", 1100);
        var v1 = oldPart + "\n\n" + kept + "\n\n" + tail;
        var v2 = newPart + "\n\n" + kept + "\n\n" + tail;
        var sent = 0;

        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider], Transliteration = false, ChunkThreshold = 500, TranslateOnlyChangedCloud = true };
            using var history = new History(dir);
            using var handler = new CostsHandler(async (body, ct) =>
            {
                var n = ++sent;
                if (n == 3) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}: " + SourceOf(body));
            });
            using var http = new HttpClient(handler);
            var api = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(api, settings, history) { ChunkThreshold = 500, MaxChunkChars = 1200, IsMidnight = true };

            var first = coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => sent == 3);

            await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            Assert.Equal(expectsReplaced ? 1 : 2, history.Entries.Count);
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData(1000, 1000, true)]  // larger=2001, 2*1000=2000 < 2001 -> whole text
    [InlineData(1000, 999, false)]  // larger=2000, 2*1000=2000 == 2000 -> reuse kept
    [InlineData(1000, 998, false)]  // larger=1999, 2*1000=2000 > 1999 -> reuse kept
    public Task WholeTextThreshold_ExactBoundaries(int keptLen, int editedLen, bool expectsWhole)
    {
        static string Sized(string tag, int len) => (tag + new string('c', len))[..(len - 1)] + ".";
        var kept = Sized("K1 ", keptLen);
        var oldPart = Sized("E1 ", editedLen);
        var newPart = Sized("E2 ", editedLen);
        var v1 = kept + "\n" + oldPart;
        var v2 = kept + "\n" + newPart;

        return WithMarks(Echo(),
            async (_, http, _, coordinator) =>
            {
                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                var before = http.Bodies.Count;

                await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
                Assert.Equal(before + (expectsWhole ? 1 : 2), http.Bodies.Count);
                var sent = expectsWhole ? SourceOf(http.Bodies[^1]) : MissingTextOf(http.Bodies[^2]);

                Assert.Equal(expectsWhole, sent.Contains("K1 "));
                Assert.Contains("E2 ", sent);
            });
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void SplitAroundInOrder_MaxSpansPerPartBoundary(int totalYes, bool expectsTrailingYesMatched)
    {
        var anchor = "Anchor paragraph. " + string.Concat(Enumerable.Repeat("Unique words here. ", 10)).Trim();
        var units = Enumerable.Repeat("Да.", totalYes - 1).Append(anchor).Append("Да.").ToArray();
        var text = string.Join("\n\n", units);
        // k = 1, innerOldCount = 8 -> target ≈ totalYes / 8, so the trailing "Да." is the farthest occurrence
        string[] previousParts = [anchor, "Да.", "d1", "d2", "d3", "d4", "d5", "d6"];

        var (chunks, matchedParts) = TextChunker.SplitAroundInOrder(text, text.Length + 1, previousParts);

        Assert.Equal(text, string.Concat(chunks.Select(c => c.Text + c.SeparatorAfter)));
        var matchedLastYes = Enumerable.Range(0, chunks.Count).Any(i => matchedParts[i] == 1 && chunks[i].Text == "Да.");
        Assert.Equal(expectsTrailingYesMatched, matchedLastYes);
    }

    // ---- 11. restart, settings change, concurrency, cancellation ---------------------

    [Fact]
    public Task RestartWithDiskReload_RestoresExactVersionAndReusesPositional() => WithRestarts(Echo(),
        async (start, http, settings) =>
        {
            settings.ChunkThreshold = 20_000;
            var v1 = ManyParagraphs(10);
            var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

            var first = start();
            first.Coordinator.MaxChunkChars = null;
            await Translate(first.Vm, v1);
            await Translate(first.Vm, v2);
            var beforeUndo = http.Bodies.Count;

            var second = start();
            second.Coordinator.MaxChunkChars = null;
            await Translate(second.Vm, v1);
            Assert.Equal(beforeUndo, http.Bodies.Count);
            Assert.Equal(Translated(v1), second.Vm.OutputText);

            var v3 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Third words");
            var third = start();
            third.Coordinator.MaxChunkChars = null;
            await Translate(third.Vm, v3);
            Assert.Equal(beforeUndo + 2, http.Bodies.Count);
            var sent = MissingTextOf(http.Bodies[^2]);
            Assert.Contains("Paragraph 2. Third words", sent);
            Assert.DoesNotContain("Paragraph 5. Some words", sent);
            Assert.Equal(Translated(v3), third.Vm.OutputText);
        });

    [Theory]
    [InlineData("temperature")]
    [InlineData("target")]
    [InlineData("threshold")]
    public Task SettingsChanged_DoesNotReuseOrRestoreUnderDifferentKey(string changed) => WithCosts(Echo(),
        async (_, http, _, settings, coordinator) =>
        {
            coordinator.MaxChunkChars = null;
            var v1 = ManyParagraphs(10);
            var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");
            var target = "de";
            if (changed == "threshold") coordinator.ChunkThreshold = 20_000;

            await coordinator.TranslateAsync(v1, "en", target, QualityTier.Standard, _ => { });
            await coordinator.TranslateAsync(v2, "en", target, QualityTier.Standard, _ => { });
            var before = http.Bodies.Count;

            if (changed == "temperature")
                settings.Temperature = settings.Temperature > 0.5 ? 0.1 : 0.9;
            else if (changed == "target")
                target = "fr";
            else
            {
                coordinator.ChunkThreshold = 500;
                coordinator.MaxChunkChars = 400;
            }

            await coordinator.TranslateAsync(v1, "en", target, QualityTier.Standard, _ => { });
            Assert.True(http.Bodies.Count > before);
        }, s => { s.Transliteration = false; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);

    [Fact]
    public async Task TwoCoordinatorsAndCancel_KeepsHistoryConsistent()
    {
        var sent = 0;
        var hang = false;
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider], Transliteration = false, ChunkThreshold = 500, TranslateOnlyChangedCloud = true };
            using var history = new History(dir);
            using var handler = new CostsHandler(async (body, ct) =>
            {
                var n = Interlocked.Increment(ref sent);
                if (hang && n == 5) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer($"T{n}: " + SourceOf(body));
            });
            using var http = new HttpClient(handler);
            var api = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(api, settings, history) { ChunkThreshold = 500, MaxChunkChars = 300, IsMidnight = true };
            using var second = new TranslationCoordinator(api, settings, history) { ChunkThreshold = 500, MaxChunkChars = 300, IsMidnight = true };

            var v1 = ManyParagraphs(6);
            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });

            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Changed words");
            var t1 = coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });
            var t2 = second.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            await Task.WhenAll(t1, t2);
            Assert.True(history.Entries.Count >= 2);

            hang = true;
            sent = 0;
            var v3 = ManyParagraphs(10).Replace("Paragraph 1.", "Paragraph 1X.");
            var run = coordinator.TranslateAsync(v3, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => Volatile.Read(ref sent) == 5);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            // after cancel, restoring the earlier completed version succeeds with 0 requests
            hang = false;
            var toRestore = history.Entries[0].Source == v1 ? v2 : v1;
            var beforeRestore = handler.Bodies.Count;
            await second.TranslateAsync(toRestore, "en", "de", QualityTier.Standard, _ => { });
            Assert.Equal(beforeRestore, handler.Bodies.Count);
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }

    // ---- 12. property tests (>= 10,000 seeds) ---------------------

    [Fact]
    public void SplitAroundInOrder_PropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_LCS_SEEDS"), out var wanted) ? wanted : 10_000;
        var vocab = new[] { "Да.", "Нет.", "😀🎉", "中文段落。", "نص عربي", "\u200Bword\uFEFF", "Alpha one.", "Beta two.", "Gamma three.", "Delta four." };

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var nl = rng.Next(4) == 0 ? "\r\n" : "\n";
            var sep = nl + nl;
            var oldCount = rng.Next(1, 14);
            var oldUnits = Enumerable.Range(0, oldCount).Select(_ =>
            {
                var w = vocab[rng.Next(vocab.Length)];
                return rng.Next(3) == 0 ? w : $"{w} {rng.Next(1, 5)}";
            }).ToList();

            // pack some adjacent old units into multi-unit stored parts
            var previousParts = new List<string>();
            for (var i = 0; i < oldUnits.Count;)
            {
                var take = rng.Next(4) == 0 ? Math.Min(rng.Next(2, 4), oldUnits.Count - i) : 1;
                previousParts.Add(string.Join(sep, oldUnits.GetRange(i, take)));
                i += take;
            }

            // mutate oldUnits into newUnits with edits, inserts, deletes, moves, duplicates
            var newUnits = new List<string>(oldUnits);
            var ops = rng.Next(1, 5);
            for (var op = 0; op < ops; op++)
            {
                switch (rng.Next(5))
                {
                    case 0 when newUnits.Count > 0: newUnits.RemoveAt(rng.Next(newUnits.Count)); break;
                    case 1: newUnits.Insert(rng.Next(newUnits.Count + 1), vocab[rng.Next(vocab.Length)]); break;
                    case 2 when newUnits.Count > 1:
                        var from = rng.Next(newUnits.Count);
                        var item = newUnits[from];
                        newUnits.RemoveAt(from);
                        newUnits.Insert(rng.Next(newUnits.Count + 1), item);
                        break;
                    case 3 when newUnits.Count > 0: newUnits.Insert(rng.Next(newUnits.Count + 1), newUnits[rng.Next(newUnits.Count)]); break;
                    case 4 when newUnits.Count > 0: newUnits[rng.Next(newUnits.Count)] += " X"; break;
                }
            }
            if (newUnits.Count == 0) continue;

            var text = string.Join(sep, newUnits);
            var maxChunk = text.Length + 1;
            var (chunks, matchedParts) = TextChunker.SplitAroundInOrder(text, maxChunk, previousParts);

            Assert.True(text == string.Concat(chunks.Select(c => c.Text + c.SeparatorAfter)), $"seed {seed}: text reconstruction failed");
            Assert.Equal(chunks.Count, matchedParts.Length);

            var lastOld = -1;
            var actualMatchedChars = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (matchedParts[i] is not { } oldIdx) continue;
                Assert.True(oldIdx > lastOld, $"seed {seed}: non-monotonic match {oldIdx} <= {lastOld}");
                Assert.Equal(previousParts[oldIdx], chunks[i].Text);
                lastOld = oldIdx;
                if (!TextRules.HasNothingToTranslate(chunks[i].Text))
                    actualMatchedChars += chunks[i].Text.Length;
            }

            var reportedChars = TextChunker.MatchedCharsInOrder(text, maxChunk, previousParts);
            Assert.True(actualMatchedChars == reportedChars, $"seed {seed}: MatchedCharsInOrder {reportedChars} != {actualMatchedChars}");

            // independent naive O(N*M) reference DP check (no greedy fast-path assumptions)
            var activeOld = previousParts.Where(p => p.Length > 0 && !TextRules.HasNothingToTranslate(p)).ToList();
            var dp = new int[activeOld.Count + 1, newUnits.Count + 1];
            for (var k = 1; k <= activeOld.Count; k++)
            {
                var part = activeOld[k - 1];
                for (var e = 1; e <= newUnits.Count; e++)
                {
                    var best = Math.Max(dp[k - 1, e], dp[k, e - 1]);
                    var span = "";
                    for (var s = e; s >= 1; s--)
                    {
                        span = s == e ? newUnits[s - 1] : newUnits[s - 1] + sep + span;
                        if (span.Length > part.Length) break;
                        if (span == part)
                            best = Math.Max(best, dp[k - 1, s - 1] + part.Length);
                    }
                    dp[k, e] = best;
                }
            }
            var expectedBest = dp[activeOld.Count, newUnits.Count];
            Assert.True(expectedBest == actualMatchedChars, $"seed {seed}: Optimal DP {actualMatchedChars} != naive DP {expectedBest}");
        }
    }

    [Fact]
    public void PartMarks_BlankLinesPropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_MARKS_BLANK_LINES_SEEDS"), out var wanted) ? wanted : 10_000;
        var indents = new[] { "", "    ", "\t", "\u3000", "  - " };

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var nl = rng.Next(4) == 0 ? "\r\n" : "\n";
            var sep = rng.Next(2) == 0 ? nl + nl : nl;
            var count = rng.Next(12, 22);
            var lines = Enumerable.Range(1, count).Select(i =>
            {
                var indent = indents[rng.Next(indents.Length)];
                var body = $"Item {i}. " + string.Concat(Enumerable.Repeat("Some text words. ", rng.Next(5, 10))).Trim();
                return indent + body;
            });
            var text = string.Join(sep, lines);
            var marks = PartMarks.For(text);
            if (marks is null) continue;

            var translated = string.Join('\n', marks.Text.Split('\n').Select(line =>
                line.Trim().Length == 0 || IsMarkLine(line) ? line
                    : line.Insert(Regex.Match(line, @"^\s*(?:(?:-|\d{1,3}\.)[ \t]+)?").Length, "de ")));

            // randomly insert blank lines (LF, CRLF, whitespace-only) after code lines
            var answer = Regex.Replace(translated, @"\[\[[a-hjkmnp-z2-9]{3}\]\]\r?\n", match =>
            {
                var extra = rng.Next(4) switch
                {
                    0 => nl,
                    1 => "   \t " + nl,
                    2 => nl + nl,
                    _ => "",
                };
                return match.Value + extra;
            });

            // occasionally move a code line across a blank line
            if (rng.Next(3) == 0)
            {
                var ansLines = answer.Split('\n').ToList();
                var markIndices = Enumerable.Range(0, ansLines.Count).Where(i => IsMarkLine(ansLines[i].TrimEnd('\r'))).ToList();
                if (markIndices.Count > 2)
                {
                    var m = markIndices[rng.Next(1, markIndices.Count)];
                    var codeLine = ansLines[m];
                    ansLines.RemoveAt(m);
                    ansLines.Insert(Math.Clamp(m + rng.Next(-2, 3), 0, ansLines.Count), codeLine);
                    answer = string.Join('\n', ansLines);
                }
            }

            var cut = marks.Cut(answer);

            Assert.True(marks.Show(answer) == string.Concat(cut.Select(p => p.Translation + p.Gap)),
                $"seed {seed}: cut concat != Show");
            for (var i = 1; i < cut.Count; i++)
            {
                Assert.False(cut[i].Translation.StartsWith('\n') || cut[i].Translation.StartsWith('\r'),
                    $"seed {seed}: cut[{i}] starts with newline");
                // indentation of first non-blank line preserved when part starts with indented source
                var srcIndent = Regex.Match(cut[i].Piece.Text, @"^\s*").Value;
                if (srcIndent.Length > 0)
                    Assert.True(cut[i].Translation.StartsWith(srcIndent, StringComparison.Ordinal),
                        $"seed {seed}: cut[{i}] lost indentation");
            }
        }
    }
}
