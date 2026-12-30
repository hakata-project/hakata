using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>Part 1: per-paragraph storage, positional LCS reuse, single latest version, exact version restore, and 50% character thresholds.</summary>
public partial class SelfTest
{
    static string NumberedParagraph(int number, string body = "Some words of the text.") =>
        $"Paragraph {number}. " + string.Concat(Enumerable.Repeat(body + " ", 8)).Trim();

    static string ParagraphList(params string[] paragraphs) => string.Join("\n\n", paragraphs);

    // ---- 1. per-paragraph storage ---------------------

    [Fact]
    public Task Part1_PerParagraphStorage_StoresEveryUnitSeparately() => WithMarks(Echo(),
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
    public Task Part1_PositionalReuse_MovedShortLineIsRetranslated() => WithMarks(Echo(),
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

            Assert.Equal(before + 1, http.Bodies.Count);
            var sent = SourceOf(http.Bodies[^1]);
            Assert.Contains("Да.", sent);
            Assert.DoesNotContain("Paragraph 1.", sent);
            Assert.DoesNotContain("Paragraph 8.", sent);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task Part1_PositionalReuse_RepeatedShortLinesKeepOwnPosition() => WithMarks(
        (body, _) =>
        {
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

            Assert.Equal(before, http.Bodies.Count);
            Assert.DoesNotContain("Yes1.", vm.OutputText);
            Assert.Contains("Yes2.", vm.OutputText);
        });

    // ---- 3. single latest version only ---------------------

    [Fact]
    public Task Part1_SingleLatestVersion_DoesNotPullFromOlderVersion() => WithMarks(Echo(),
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
            var sent = string.Join("\n\n", http.Bodies.Skip(before).Select(SourceOf));
            Assert.Contains("Paragraph 1. Some words", sent);
            Assert.Contains("Paragraph 10. New words", sent);
            Assert.DoesNotContain("Paragraph 5.", sent);
            Assert.Equal(Translated(v3), vm.OutputText);
        });

    // ---- 4. exact earlier-version restore ---------------------

    [Fact]
    public Task Part1_ExactEarlierVersionRestore_ReturnsCachedWithZeroRequestsAndUpdatesNewest()
    {
        var runNumber = 0;
        return WithMarks(
            (body, _) =>
            {
                var tag = $"r{++runNumber}";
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
                Assert.Equal(beforeUndo + 1, http.Bodies.Count);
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
    public Task Part1_ExactEarlierVersionRestore_SkipsVersionWithTooShortPart()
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
    public Task Part1_DocumentIdentity_SharedSignatureDoesNotReplaceOrReuse()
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
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; });
    }

    [Fact]
    public Task Part1_IsReplacedBy_SharedSignatureDoesNotReplaceUnfinishedRun()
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
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; });
    }

    [Fact]
    public Task Part1_DocumentIdentity_CharacterThresholdNotCountThreshold() => WithMarks(Echo(),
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

            Assert.Equal(before + 1, http.Bodies.Count);
            var sent = SourceOf(http.Bodies[^1]);
            Assert.DoesNotContain("Substantial paragraph content", sent);
            Assert.Contains("Edited one here.", sent);
            Assert.Contains("Edited four here.", sent);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task Part1_IsReplacedBy_UsesCharacterThresholdNotCountThreshold()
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
            }, s => { s.Transliteration = false; s.ChunkThreshold = 60; });
    }

    // ---- 6. whole-text threshold (>= 50% of max(old, new) chars changed) ---------------------

    [Fact]
    public Task Part1_WholeTextThreshold_HalfEditedSendsWholeText() => WithMarks(Echo(),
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
    public Task Part1_WholeTextThreshold_LessThanHalfEditedSendsOnlyEditedParts() => WithMarks(Echo(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10);
            var edited = string.Join("\n\n", text.Split("\n\n")
                .Select((p, i) => i < 4 ? p.Replace("Some words", "Other words") : p));

            await Translate(vm, text);
            var before = http.Bodies.Count;

            await Translate(vm, edited);

            Assert.Equal(before + 1, http.Bodies.Count);
            var sent = SourceOf(http.Bodies[^1]);
            Assert.Contains("Paragraph 1.", sent);
            Assert.Contains("Paragraph 4.", sent);
            Assert.DoesNotContain("Paragraph 5.", sent);
            Assert.DoesNotContain("Paragraph 10.", sent);
            Assert.Equal(Translated(edited), vm.OutputText);
        });

    [Fact]
    public Task Part1_WholeTextThreshold_UsesLargerOfOldAndNewText() => WithMarks(Echo(),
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
    public void Part1_SplitAroundInOrder_PrefixOrSuffixDoesNotBlockLongMultiUnitMatch(bool isPrefix)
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
    public void Part1_PartMarks_ReturnsNullWhenFewerThanTwoCodesRemain()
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
    public Task Part1_ExactEarlierVersionRestore_SkipsOverlappingOrUncoveredPlaces() => WithMarks(Echo(),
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
    public Task Part1_ExactEarlierVersionRestore_SaveToHistoryFalseUpdatesLastLongRun()
    {
        var runNumber = 0;
        return WithMarks(
            (body, _) =>
            {
                var tag = $"r{++runNumber}";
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
                Assert.Equal(beforeUndo + 1, http.Bodies.Count);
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
    public Task Part1_ExactEarlierVersionRestore_SkipsVersionWithMissingSecretPlaceholder()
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
}
