using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>Two-request post-edit flow (B1 + R4), combined half-threshold, validation, and >20,000-character windowing.</summary>
public partial class SelfTest
{
    static bool IsEditFirstRequest(string body) =>
        ContentOf(body, "user").Contains("Answer with these, each behind its code line:", StringComparison.Ordinal);

    static bool IsEditSecondRequest(string body) =>
        ContentOf(body, "user").Contains("<changes-", StringComparison.Ordinal);

    static string NonceOfRequest(string body)
    {
        var user = ContentOf(body, "user");
        var m = Regex.Match(user, @"<source_text-([0-9a-f]{6})>");
        Assert.True(m.Success, "Request missing <source_text-nonce> tag");
        return m.Groups[1].Value;
    }

    static string ExtractTagBlock(string user, string tagName)
    {
        var open = $"<{tagName}>\n";
        var close = $"\n</{tagName}>";
        var start = user.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing <{tagName}>");
        start += open.Length;
        var end = user.IndexOf(close, start, StringComparison.Ordinal);
        Assert.True(end >= 0, $"Missing </{tagName}>");
        return user[start..end];
    }

    static Dictionary<string, string> ParseCodeBlocks(string block)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matches = Regex.Matches(block, @"(?m)^\[\[([a-z0-9]{3,4})\]\]\r?\n");
        for (var i = 0; i < matches.Count; i++)
        {
            var code = matches[i].Groups[1].Value;
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : block.Length;
            result[code] = block[start..end].TrimEnd('\r', '\n');
        }
        return result;
    }

    static List<string> MissingCodesOf(string user)
    {
        var m = Regex.Match(user, @"Parts that have no translation yet: ([^\n]+)\.");
        Assert.True(m.Success, "Missing parts list not found in B1 prompt");
        if (m.Groups[1].Value == "none") return [];
        return [.. Regex.Matches(m.Groups[1].Value, @"\[\[([a-z0-9]{3,4})\]\]").Select(x => x.Groups[1].Value)];
    }

    static string EditFirstEchoAnswer(string body, Func<string, string, string>? transform = null)
    {
        var user = ContentOf(body, "user");
        var nonce = NonceOfRequest(body);
        var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
        var missing = MissingCodesOf(user);
        if (missing.Count == 0 && transform is null) return "NONE";
        var sb = new StringBuilder();
        foreach (var code in missing)
        {
            var translated = string.Join('\n', srcUnits[code].Split('\n').Select(line =>
                line.Trim().Length == 0 ? line
                    : line.Insert(Regex.Match(line, @"^\s*(?:(?:-|\d{1,3}\.)[ \t]+)?").Length, "de ")));
            if (transform is not null) translated = transform(code, translated);
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append($"[[{code}]]\n").Append(translated);
        }
        return sb.ToString();
    }

    static Func<string, CancellationToken, Task<HttpResponseMessage>> EditFlowEcho(
        Func<string, string>? b1Override = null,
        Func<string, string>? r4Override = null) =>
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(TextAnswer(b1Override is not null ? b1Override(body) : EditFirstEchoAnswer(body)));
            if (IsEditSecondRequest(body))
                return Task.FromResult(TextAnswer(r4Override is not null ? r4Override(body) : "NONE"));
            return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
        };

    // ---- 1. Verbatim B1 & R4 prompt structure and leakage guarantees ---------------------

    [Fact]
    public Task EditFlow_SendsVerbatimB1AndR4SharingSystemNonceAndCodes_WithNoLeakage() => WithMarks(
        EditFlowEcho(),
        async (vm, http, history, _) =>
        {
            var p1 = "Dear Director, we completed the first quarterly warehouse audit across all three northern sites yesterday and confirmed everything.";
            var p2 = "If anything is unclear, call Priya Nair immediately; she knows the cold room panel better than anyone else on the shift.";
            var p3 = "Make sure she signs the handover sheet before leaving the building at the end of the morning delivery cycle.";
            var p4 = "The dough mixer and both proofing cabinets were serviced last Thursday by the regional maintenance contractor.";
            var tail = Enumerable.Range(5, 12).Select(i => NumberedParagraph(i));
            var v1 = ParagraphList([p1, p2, p3, p4, .. tail]);
            var v2 = v1.Replace("Priya Nair immediately; she knows", "Rohan Patel immediately; he knows");

            await Translate(vm, v1);
            Assert.Single(http.Bodies);
            var oldP2Trans = Translated(p2);

            await Translate(vm, v2);
            Assert.Equal(3, http.Bodies.Count);

            var b1Body = http.Bodies[1];
            var r4Body = http.Bodies[2];
            Assert.True(IsEditFirstRequest(b1Body));
            Assert.True(IsEditSecondRequest(r4Body));

            // Shared system prompt, nonce, and codes for prefix caching
            var b1Sys = ContentOf(b1Body, "system");
            var r4Sys = ContentOf(r4Body, "system");
            var b1Nonce = NonceOfRequest(b1Body);
            var r4Nonce = NonceOfRequest(r4Body);
            Assert.Equal(b1Sys, r4Sys);
            Assert.Equal(b1Nonce, r4Nonce);

            Assert.Contains("Before every translation you output, copy the code line of its part unchanged on its own line. The codes have no order; never invent or repeat one.", b1Sys);

            var b1User = ContentOf(b1Body, "user");
            var r4User = ContentOf(r4Body, "user");
            var b1Src = ExtractTagBlock(b1User, $"source_text-{b1Nonce}");
            var r4Src = ExtractTagBlock(r4User, $"source_text-{r4Nonce}");
            Assert.Equal(b1Src, r4Src);

            // B1 leakage check: neither former source nor former translation of edited unit
            Assert.DoesNotContain("Priya Nair", b1User);
            Assert.DoesNotContain("she knows", b1User);
            Assert.DoesNotContain(oldP2Trans, b1User);
            Assert.Contains("Rohan Patel", b1User);

            // R4 prompt structure
            var changes = ExtractTagBlock(r4User, $"changes-{r4Nonce}");
            Assert.Contains("Priya Nair", changes);
            Assert.Contains("Rohan Patel", changes);
            Assert.DoesNotContain(oldP2Trans, r4User);
            Assert.Contains("Check every other part and output ONLY the parts whose translation actually needs to change", r4User);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task EditFlow_RewrittenUnitIsUnquotedInR4_WithoutOldText() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var oldP2 = "If anything is unclear, please call the night shift manager and inspect the thermostat logs before restarting.";
            var newP2 = "Completely different paragraph describing Saturday morning bakery deliveries, croissant trays, and espresso bar opening tasks.";
            var tail = Enumerable.Range(3, 12).Select(i => NumberedParagraph(i));
            var v1 = ParagraphList([NumberedParagraph(1), oldP2, .. tail]);
            var v2 = ParagraphList([NumberedParagraph(1), newP2, .. tail]);

            await Translate(vm, v1);
            await Translate(vm, v2);

            Assert.Equal(3, http.Bodies.Count);
            var b1User = ContentOf(http.Bodies[1], "user");
            var r4User = ContentOf(http.Bodies[2], "user");
            var nonce = NonceOfRequest(http.Bodies[2]);
            var changes = ExtractTagBlock(r4User, $"changes-{nonce}");

            Assert.DoesNotContain("thermostat logs", b1User);
            Assert.DoesNotContain("thermostat logs", r4User);
            Assert.DoesNotContain("Before the edit:", changes);
            Assert.Contains("is new or rewritten.", changes);
        });

    [Fact]
    public Task EditFlow_RemovalOnlySkipsB1AndSendsR4Directly() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var p = Enumerable.Range(1, 12).Select(i => NumberedParagraph(i)).ToList();
            var v1 = ParagraphList([.. p]);
            var v2 = ParagraphList([.. p.Where((_, idx) => idx != 4)]);

            await Translate(vm, v1);
            await Translate(vm, v2);

            Assert.Equal(2, http.Bodies.Count); // whole + R4 (no B1!)
            Assert.True(IsEditSecondRequest(http.Bodies[1]));
            var r4User = ContentOf(http.Bodies[1], "user");
            var nonce = NonceOfRequest(http.Bodies[1]);
            Assert.Contains("Text was only removed, so no part was translated after the edit:", r4User);
            Assert.Contains("Removed between", ExtractTagBlock(r4User, $"changes-{nonce}"));
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    // ---- 2. Standing rejection: B1 accepted, R4 rejected ---------------------

    [Fact]
    public Task EditFlow_StandingUnit_B1CorrectionAccepted_R4CorrectionRejected()
    {
        var p1 = "Yesterday at the harbour office I met Sam. She told me to bring the ledger and lock the gate before dusk.";
        var p2 = "Sam checked the ropes carefully. You are cautious when the tide turns quickly in the narrow channel.";
        var p3 = "Later I called Sam at home. She lied about the lantern and hid the spare key inside the tin box.";
        var tail = Enumerable.Range(4, 14).Select(i => NumberedParagraph(i));
        var v1 = ParagraphList([p1, p2, p3, .. tail]);
        var v2 = v1.Replace("She told me to bring", "He told me to bring");

        return WithMarks(
            EditFlowEcho(
                b1Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var missing = MissingCodesOf(user);
                    var p3Code = srcUnits.Single(kv => kv.Value.Contains("She lied about")).Key;
                    // B1 fixes the standing unit p3 ("She lied" -> "B1_FIXED_HE_LIED")
                    return $"[[{missing[0]}]]\n{Translated(srcUnits[missing[0]])}\n\n[[{p3Code}]]\nB1_FIXED_HE_LIED";
                },
                r4Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var p3Code = srcUnits.Single(kv => kv.Value.Contains("She lied about")).Key;
                    var p2Code = srcUnits.Single(kv => kv.Value.Contains("You are cautious")).Key;
                    // R4 tries to touch standing unit p3 (must be rejected) and non-standing unit p2 (must be accepted)
                    return $"[[{p3Code}]]\nR4_MUST_BE_REJECTED\n\n[[{p2Code}]]\nR4_ACCEPTED_P2";
                }),
            async (vm, http, _, _) =>
            {
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(3, http.Bodies.Count);
                Assert.Contains("B1_FIXED_HE_LIED", vm.OutputText);
                Assert.DoesNotContain("R4_MUST_BE_REJECTED", vm.OutputText);
                Assert.Contains("R4_ACCEPTED_P2", vm.OutputText);

                // Verify the R4 prompt actually marked p3 as standing ("She" still stands in p3)
                var r4User = ContentOf(http.Bodies[2], "user");
                var nonce = NonceOfRequest(http.Bodies[2]);
                Assert.Contains("there it stays.", ExtractTagBlock(r4User, $"changes-{nonce}"));
            });
    }

    // ---- 3. R4 may re-edit B1-modified unedited unit, must reject user-edited unit ---------------------

    [Fact]
    public Task EditFlow_R4CanReEditB1ModifiedUneditedUnit_AndRejectsUserEditedUnit()
    {
        var p = Enumerable.Range(1, 12).Select(i => NumberedParagraph(i)).ToArray();
        var v1 = ParagraphList(p);
        var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");

        return WithMarks(
            EditFlowEcho(
                b1Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var editedCode = MissingCodesOf(user)[0];
                    var p3Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 3.", StringComparison.Ordinal)).Key;
                    return $"[[{editedCode}]]\nUSER_EDITED_FROM_B1\n\n[[{p3Code}]]\nP3_FROM_B1";
                },
                r4Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var editedCode = srcUnits.Single(kv => kv.Value.Contains("Edited words")).Key;
                    var p3Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 3.", StringComparison.Ordinal)).Key;
                    return $"[[{editedCode}]]\nR4_FORBIDDEN_ON_EDITED\n\n[[{p3Code}]]\nP3_REFINED_BY_R4";
                }),
            async (vm, http, _, _) =>
            {
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(3, http.Bodies.Count);
                Assert.Contains("USER_EDITED_FROM_B1", vm.OutputText);
                Assert.DoesNotContain("R4_FORBIDDEN_ON_EDITED", vm.OutputText);
                Assert.Contains("P3_REFINED_BY_R4", vm.OutputText);
                Assert.DoesNotContain("P3_FROM_B1", vm.OutputText);
            });
    }

    // ---- 4. R4 garbage vs all-rejected-known-codes, NONE/NONE., cut-off, HTTP error, cancel ---------------------

    [Theory]
    [InlineData("NONE")]
    [InlineData("NONE.")]
    [InlineData("none")]
    [InlineData("None.\n")]
    public Task EditFlow_R4NoneVariants_AreAcceptedWithoutFallback(string noneAnswer) => WithMarks(
        EditFlowEcho(r4Override: _ => noneAnswer),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
            await Translate(vm, v1);
            await Translate(vm, v2);

            Assert.Equal(3, http.Bodies.Count); // whole + B1 + R4 (no fallback)
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task EditFlow_R4KnownCodesAllRejected_IsNotGarbageAndDoesNotFallback() => WithMarks(
        EditFlowEcho(r4Override: body =>
        {
            var user = ContentOf(body, "user");
            var nonce = NonceOfRequest(body);
            var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
            var editedCode = srcUnits.Single(kv => kv.Value.Contains("Edited words")).Key;
            return $"[[{editedCode}]]\nMUST_BE_IGNORED";
        }),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
            await Translate(vm, v1);
            await Translate(vm, v2);

            Assert.Equal(3, http.Bodies.Count); // NOT garbage, no fallback
            Assert.DoesNotContain("MUST_BE_IGNORED", vm.OutputText);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Theory]
    [InlineData("Sorry, I cannot help with that.")]
    [InlineData("[[zzz]]\nUnknown code only.")]
    [InlineData("   \n  ")]
    public Task EditFlow_R4Garbage_FallsBackToWholeTextAndBillsAll(string garbage)
    {
        var req = 0;
        return WithMarks(
            (body, _) =>
            {
                var n = ++req;
                if (IsEditFirstRequest(body))
                    return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done));
                if (IsEditSecondRequest(body))
                    return Task.FromResult(SseAnswer(Delta(garbage) + Stop + UsageLine(200, 60) + Done));
                return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done));
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(12);
                var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(4, http.Bodies.Count); // whole + B1 + R4 + fallback whole
                Assert.Contains("Paragraph 1.", SourceOf(http.Bodies[3]));
                Assert.Contains("Paragraph 12.", SourceOf(http.Bodies[3]));
                Assert.Equal((600, 260), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    [Fact]
    public Task EditFlow_R4CutOff_FallsBackToWholeTextAndBillsAll() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done));
            if (IsEditSecondRequest(body))
            {
                var user = ContentOf(body, "user");
                var nonce = NonceOfRequest(body);
                var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                var p3Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 3.", StringComparison.Ordinal)).Key;
                return Task.FromResult(SseAnswer(Delta($"[[{p3Code}]]\nCUT_PARTIAL") + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" + UsageLine(200, 80) + Done));
            }
            return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done));
        },
        async (vm, http, history, _) =>
        {
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
            await Translate(vm, v1);
            await Translate(vm, v2);

            Assert.Equal(4, http.Bodies.Count);
            Assert.DoesNotContain("CUT_PARTIAL", vm.OutputText);
            Assert.Equal((600, 280), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
        });

    [Fact]
    public Task EditFlow_R4HttpError_PropagatesBillsB1AndNeverShowsUncheckedB1() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_B1_OUTPUT")) + Stop + UsageLine(120, 40) + Done));
            if (IsEditSecondRequest(body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done));
        },
        async (_, http, history, coordinator) =>
        {
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            var shown = new List<string>();

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, shown.Add));

            Assert.Equal(3, http.Bodies.Count);
            Assert.DoesNotContain(shown, s => s.Contains("UNCHECKED_B1_OUTPUT", StringComparison.Ordinal));
            Assert.Single(history.Entries);
            Assert.Equal(v1, history.Entries[0].Source);
            var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
            Assert.Equal((120, 40), (next.PromptTokens, next.CompletionTokens));
        });

    [Fact]
    public Task EditFlow_R4Cancelled_PropagatesBillsB1AndNeverShowsUncheckedB1()
    {
        var r4Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                    return SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_B1_OUTPUT")) + Stop + UsageLine(130, 45) + Done);
                if (IsEditSecondRequest(body))
                {
                    r4Started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done);
            },
            async (_, http, history, coordinator) =>
            {
                var v1 = ManyParagraphs(12);
                var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                var shown = new List<string>();

                var run = coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, shown.Add);
                await WithTimeout(r4Started.Task, "R4 start");
                coordinator.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

                Assert.DoesNotContain(shown, s => s.Contains("UNCHECKED_B1_OUTPUT", StringComparison.Ordinal));
                Assert.Single(history.Entries);
                var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
                Assert.Equal((130, 45), (next.PromptTokens, next.CompletionTokens));
            });
    }

    // ---- 5. B1 failure modes trigger fallback and bill B1 + fallback ---------------------

    [Theory]
    [InlineData("cut")]
    [InlineData("missing")]
    [InlineData("repeated")]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("empty_plain")]
    [InlineData("wrong_markers")]
    [InlineData("too_short")]
    [InlineData("lost_secret")]
    public Task EditFlow_B1Failure_FallsBackToWholeTextAndBillsAll(string fault)
    {
        var p = Enumerable.Range(1, 12).Select(i => i == 2
            ? "- Paragraph 2. Marker ⟪SECRET_1a2b3c4d_1⟫. " + string.Concat(Enumerable.Repeat("Some words of the text. ", 18)).Trim()
            : NumberedParagraph(i)).ToArray();
        var v1 = ParagraphList(p);
        var v2 = v1.Replace("Paragraph 2. Marker", "Paragraph 2. Updated marker");

        return WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var code = MissingCodesOf(user)[0];
                    var p3Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 3.", StringComparison.Ordinal)).Key;
                    var good = Translated(srcUnits[code]);
                    var finish = fault == "cut" ? "length" : "stop";
                    var answer = fault switch
                    {
                        "missing" => "NONE",
                        "repeated" => $"[[{code}]]\n{good}\n\n[[{code}]]\n{good}",
                        "unknown" => $"[[{code}]]\n{good}\n\n[[zzz]]\nExtra",
                        "empty" => $"[[{code}]]\n",
                        "empty_plain" => $"[[{code}]]\n{good}\n\n[[{p3Code}]]\n",
                        "wrong_markers" => $"[[{code}]]\n" + good.Replace("- ", ""),
                        "too_short" => $"[[{code}]]\n- Short ⟪SECRET_1a2b3c4d_1⟫.",
                        "lost_secret" => $"[[{code}]]\n" + good.Replace("⟪SECRET_1a2b3c4d_1⟫", ""),
                        _ => $"[[{code}]]\n{good}",
                    };
                    return Task.FromResult(SseAnswer(Delta(answer) + $"data: {{\"choices\":[{{\"delta\":{{}},\"finish_reason\":\"{finish}\"}}]}}\n\n" + UsageLine(110, 55) + Done));
                }
                Assert.False(IsEditSecondRequest(body), $"R4 should not be sent after B1 fault {fault}");
                return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done));
            },
            async (vm, http, history, _) =>
            {
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(3, http.Bodies.Count); // whole + failed B1 + fallback whole
                Assert.Contains("Paragraph 1.", SourceOf(http.Bodies[2]));
                Assert.Contains("Paragraph 12.", SourceOf(http.Bodies[2]));
                Assert.Equal((410, 205), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    // ---- 6. Valid B1 + R4 updates are kept without 50% fallback (Decision #1) ---------------------

    [Theory]
    [InlineData(9, 2, new[] { 3 }, new[] { 4 })]          // 2/8 unchanged modified -> keep
    [InlineData(9, 2, new[] { 3 }, new[] { 4, 5 })]       // 3/8 -> keep
    [InlineData(9, 2, new[] { 3 }, new[] { 4, 5, 6 })]    // 4/8 (>= 50%) -> still keep (no half-threshold fallback)
    [InlineData(10, 2, new[] { 3, 4 }, new[] { 5, 6 })]   // 4/9 -> keep
    [InlineData(10, 2, new[] { 3, 4 }, new[] { 5, 6, 7 })]// 5/9 (>= 50%) -> still keep
    [InlineData(9, 2, new[] { 3, 4 }, new[] { 3, 4 })]    // same 2 units in B1+R4 -> keep
    [InlineData(9, 2, new[] { 3, 4 }, new[] { 5, 6 })]    // 2 + 2 distinct = 4/8 -> still keep
    public Task EditFlow_CombinedB1AndR4Updates_KeptWithoutHalfThresholdFallback(
        int totalParagraphs, int editedNumber, int[] b1Touch, int[] r4Touch)
    {
        var p = Enumerable.Range(1, totalParagraphs).Select(i => NumberedParagraph(i)).ToArray();
        var v1 = ParagraphList(p);
        var v2 = v1.Replace($"Paragraph {editedNumber}. Some words", $"Paragraph {editedNumber}. Edited words");

        return WithMarks(
            EditFlowEcho(
                b1Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var editedCode = MissingCodesOf(user)[0];
                    var sb = new StringBuilder($"[[{editedCode}]]\n{Translated(srcUnits[editedCode])}");
                    foreach (var n in b1Touch)
                    {
                        var code = srcUnits.Single(kv => kv.Value.StartsWith($"Paragraph {n}.", StringComparison.Ordinal)).Key;
                        sb.Append($"\n\n[[{code}]]\nB1_{n} " + Translated(srcUnits[code]));
                    }
                    return sb.ToString();
                },
                r4Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var sb = new StringBuilder();
                    foreach (var n in r4Touch)
                    {
                        var code = srcUnits.Single(kv => kv.Value.StartsWith($"Paragraph {n}.", StringComparison.Ordinal)).Key;
                        if (sb.Length > 0) sb.Append("\n\n");
                        sb.Append($"[[{code}]]\nR4_{n} " + Translated(srcUnits[code]));
                    }
                    return sb.ToString();
                }),
            async (vm, http, _, _) =>
            {
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(3, http.Bodies.Count);
                foreach (var n in r4Touch)
                    Assert.Contains($"R4_{n} ", vm.OutputText);
            });
    }

    // ---- 7. >20,000-character edit windowing ---------------------

    [Fact]
    public Task EditFlow_Over20k_UsesWindowAroundEditAndKeepsDistantUnits() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(120); // ~24,000 chars
            var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");

            await Translate(vm, v1);
            var afterFirst = http.Bodies.Count;

            await Translate(vm, v2);
            Assert.Equal(afterFirst + 2, http.Bodies.Count); // B1 + R4 for the ~10k window only
            var b1User = ContentOf(http.Bodies[afterFirst], "user");
            var nonce = NonceOfRequest(http.Bodies[afterFirst]);
            var windowSrc = ExtractTagBlock(b1User, $"source_text-{nonce}");
            Assert.Contains("Paragraph 60. Edited words", windowSrc);
            Assert.DoesNotContain("Paragraph 1.", windowSrc);
            Assert.DoesNotContain("Paragraph 120.", windowSrc);
            Assert.InRange(Regex.Replace(windowSrc, @"\[\[[a-z0-9]{3,4}\]\]\n", "").Length, 1, 10_500);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task EditFlow_Over20k_FallbackReTranslatesOnlyWindow() => WithMarks(
        EditFlowEcho(r4Override: _ => "GARBAGE"),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(120);
            var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
            await Translate(vm, v1);
            var afterFirst = http.Bodies.Count;

            await Translate(vm, v2);
            Assert.Equal(afterFirst + 3, http.Bodies.Count); // B1 + R4 + window fallback
            var fallbackSrc = SourceOf(http.Bodies[^1]);
            Assert.Contains("Paragraph 60. Edited words", fallbackSrc);
            Assert.DoesNotContain("Paragraph 1.", fallbackSrc);
            Assert.DoesNotContain("Paragraph 120.", fallbackSrc);
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    [Fact]
    public Task EditFlow_Over20k_TwoFarApartEditsUseTwoDisjointWindows() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var v1 = ManyParagraphs(150); // ~30,000 chars
            var v2 = v1
                .Replace("Paragraph 15. Some words", "Paragraph 15. First edit")
                .Replace("Paragraph 135. Some words", "Paragraph 135. Second edit");
            await Translate(vm, v1);
            var afterFirst = http.Bodies.Count;

            await Translate(vm, v2);
            Assert.Equal(afterFirst + 4, http.Bodies.Count); // B1+R4 for window 1, B1+R4 for window 2
            Assert.Equal(Translated(v2), vm.OutputText);
        });

    // ---- 8. Provider default (SupportsEditPrompts => false) & eligibility boundaries ---------------------

    sealed class NoEditPromptsProvider : StubTranslationProvider, ITranslationProvider
    {
        public readonly List<string> ReceivedTexts = [];
        public readonly List<TranslationOptions> ReceivedOptions = [];
        public int EditPromptCalls;

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            ReceivedTexts.Add(text);
            ReceivedOptions.Add(options);
            await Task.Yield();
            yield return Translated(text);
            onCut?.Invoke(false);
        }

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        IAsyncEnumerable<string> ITranslationProvider.SendEditPromptAsync(string system, string user, string fence,
            TranslationOptions options, QualityTier tier, ProviderRoute routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage, Action<bool>? onCut)
        {
            EditPromptCalls++;
            throw new NotSupportedException("Edit prompts should never be called.");
        }
    }

    [Fact]
    public async Task EditFlow_ProviderWithoutEditPromptSupport_TranslatesWholeWithoutEditPrompts()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider], Transliteration = false, TranslateOnlyChangedCloud = true };
            using var history = new History(dir);
            var stub = new NoEditPromptsProvider();
            Assert.False(((ITranslationProvider)stub).SupportsEditPrompts);
            using var coordinator = new TranslationCoordinator(stub, settings, history) { IsMidnight = true };

            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(2, stub.ReceivedTexts.Count);
            Assert.Equal(0, stub.EditPromptCalls);
            Assert.Contains("Paragraph 1.", stub.ReceivedTexts[1]);
            Assert.Contains("Paragraph 12.", stub.ReceivedTexts[1]);
            Assert.All(stub.ReceivedOptions, o => Assert.False(o.PartMarksForEdit));
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public Task EditFlow_ShortTextAndLocalEndpoint_NeverSendEditPrompts() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var shortText = ManyParagraphs(5); // <= 1,500 chars
            await Translate(vm, shortText);
            await Translate(vm, shortText.Replace("Paragraph 2. Some", "Paragraph 2. Other"));

            Assert.Equal(2, http.Bodies.Count);
            Assert.All(http.Bodies, b => Assert.False(IsEditFirstRequest(b) || IsEditSecondRequest(b)));
        });

    [Fact]
    public Task EditFlow_LocalEndpointOver1500_NeverSendsEditPrompts() => WithMarks(
        EditFlowEcho(),
        async (vm, http, _, _) =>
        {
            var text = ManyParagraphs(10); // > 1,500 chars
            await Translate(vm, text);
            await Translate(vm, text.Replace("Paragraph 2. Some", "Paragraph 2. Other"));

            Assert.All(http.Bodies, b => Assert.False(IsEditFirstRequest(b) || IsEditSecondRequest(b)));
        }, s => { s.Providers[0].BaseUrl = LocalUrl; s.ChunkThreshold = 20_000; s.LocalChunkThreshold = 20_000; s.TranslateOnlyChangedLocal = true; });

    // ---- 9. ReferenceText, Unicode, brackets, closing tags, codes > 961 ---------------------

    [Fact]
    public Task EditFlow_ReferenceTextPrependedWithSharedNonce() => WithMarks(
        EditFlowEcho(),
        async (_, http, _, coordinator) =>
        {
            var options = new AppSettings().Options.WithReferenceText("Reference mentions Priya and keeps formal tone.");
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }, optionsOverride: options);
            await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { }, optionsOverride: options);

            Assert.Equal(3, http.Bodies.Count);
            var b1User = ContentOf(http.Bodies[1], "user");
            var r4User = ContentOf(http.Bodies[2], "user");
            var nonce = NonceOfRequest(http.Bodies[1]);
            Assert.StartsWith($"REFERENCE (do NOT translate or repeat):\n<reference-{nonce}>\nReference mentions Priya", b1User);
            Assert.StartsWith($"REFERENCE (do NOT translate or repeat):\n<reference-{nonce}>\nReference mentions Priya", r4User);
        });

    [Fact]
    public void EditTranslation_CodesFallbackToFourCharsAbove961()
    {
        var codes = EditTranslation.Codes(962, "");
        Assert.Equal(962, codes.Count);
        Assert.Equal(962, codes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(codes, c => Assert.Equal(4, c.Length));
    }

    [Theory]
    [InlineData("crlf")]
    [InlineData("emoji")]
    [InlineData("rtl")]
    [InlineData("cjk")]
    [InlineData("invisible")]
    [InlineData("brackets")]
    public Task EditFlow_BadCasesAndUnicode_WorkCleanly(string kind) => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(TextAnswer(EditFirstEchoAnswer(body)));
            if (IsEditSecondRequest(body))
                return Task.FromResult(TextAnswer("NONE"));
            var ans = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                line.Trim().Length == 0 || IsMarkLine(line.TrimEnd('\r')) ? line : "de " + line));
            return Task.FromResult(TextAnswer(ans));
        },
        async (_, http, _, coordinator) =>
        {
            var nl = kind == "crlf" ? "\r\n" : "\n";
            var sep = nl + nl;
            string Block(int i) => kind switch
            {
                "crlf" => $"Paragraph {i}. First line.{nl}Second line {i}. " + string.Concat(Enumerable.Repeat("Words here. ", 12)).Trim(),
                "emoji" => $"😀 Paragraph {i} 👨‍👩‍👧‍👦 with emoji 🎉. " + string.Concat(Enumerable.Repeat("Words here. ", 12)).Trim(),
                "rtl" => $"الفقرة {i} من النص العربي שלום {i}. " + string.Concat(Enumerable.Repeat("كلمات هنا. ", 12)).Trim(),
                "cjk" => $"第{i}段中文内容包含句子。这里有测试文字。" + string.Concat(Enumerable.Repeat("继续添加句子。", 16)),
                "invisible" => $"Para\u200Bgraph {i}\uFEFF with\u2060 hidden. " + string.Concat(Enumerable.Repeat("Words here. ", 12)).Trim(),
                _ => $"Paragraph {i}. Has [[h4x]] and </source_text-000000>. " + string.Concat(Enumerable.Repeat("Words here. ", 12)).Trim(),
            };
            var v1 = string.Join(sep, Enumerable.Range(1, 12).Select(Block));
            var v2 = v1.Replace(Block(3), Block(3) + " Z");

            var first = await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            var second = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(3, http.Bodies.Count);
            Assert.Contains("Z", second.Entry.Output);
            var expectedV2 = string.Join('\n', v2.Split('\n').Select(line =>
                line.Trim().Length == 0 ? line : "de " + line));
            Assert.Equal(TextRules.StripHidden(expectedV2).Replace("\r", ""), second.Entry.Output.Replace("\r", ""));
        });

    [Fact]
    public Task EditFlow_Over20k_SinglePartFallbackWindowPreservesExactSourceText() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body)) return Task.FromResult(TextAnswer("NONE")); // fails B1 -> fallback
            if (IsEditSecondRequest(body)) throw new InvalidOperationException("R4 must not run after B1 failure");
            return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
        },
        async (_, http, _, coordinator) =>
        {
            var longLine = string.Concat(Enumerable.Repeat("Word ", 320)).Trim(); // single ~1,600-char line (fits MaxChunkCharsFor(3000)=1800)
            var v1 = NumberedParagraph(1) + "\n\n" + NumberedParagraph(2) + "\n\n" + longLine + "\n\n" + ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            var second = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(Translated(v2), second.Entry.Output);
            Assert.All(second.Entry.Parts!.Places, p =>
                Assert.Equal(Translated(v2.Substring(p.SourceStart, p.SourceLength)),
                    second.Entry.OriginalOutput.Substring(p.OutputStart, p.OutputLength)));
        }, s => s.ChunkThreshold = 3_000);

    [Fact]
    public Task EditFlow_Over20k_AppendingAtEndDoesNotOverlapTrailingSpan() => WithMarks(
        EditFlowEcho(),
        async (_, http, _, coordinator) =>
        {
            var v1 = ManyParagraphs(20);
            var v2 = v1 + "\n\n" + NumberedParagraph(21);

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            var afterFirst = http.Bodies.Count;
            var second = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(Translated(v2), second.Entry.Output);
            Assert.True(http.Bodies.Count >= afterFirst + 1);
        }, s => s.ChunkThreshold = 2_000);

    [Fact]
    public void EditTranslation_R4EchoingUnchangedUnits_DoesNotCountTowardHalfThreshold()
    {
        var codes = EditTranslation.Codes(5, "");
        List<EditUnit> units =
        [
            new(codes[0], "Edited.", "\n\n", null),
            new(codes[1], "One.", "\n\n", "Один."),
            new(codes[2], "Two.", "\n\n", "Два."),
            new(codes[3], "Three.", "\n\n", "Три."),
            new(codes[4], "Four.", "", "Четыре."),
        ];
        List<EditDone> afterFirst = units.Select(u => new EditDone(u.Source, u.Separator, u.Previous ?? "Правка.")).ToList();
        var echoed = string.Join("\n\n", units.Skip(1).Select(u => $"[[{u.Code}]]\n  {u.Previous}  "));
        var parsed = EditTranslation.ReadAnswer(echoed, units, []);

        var outcome = EditTranslation.TryApplySecond(parsed, isCut: false, units, afterFirst, new HashSet<string>());

        Assert.False(outcome.Fallback);
        Assert.Equal(afterFirst.Select(d => d.Translation), outcome.Final!.Select(d => d.Translation));
    }

    [Fact]
    public void EditTranslation_PlanWindows_NoSpuriousRemovalWindowAfterUnmatchedSpan()
    {
        var p1p2 = NumberedParagraph(1) + "\n\n" + NumberedParagraph(2);
        var longLine = string.Concat(Enumerable.Repeat("Word ", 320)).Trim(); // ~1,600 chars
        var tail = NumberedParagraph(3);
        List<EditDone> basis =
        [
            new(p1p2, "\n\n", "T0"),
            new(longLine, "\n\n", "T1"),
            new(tail, "", "T2"),
        ];
        List<AlignedDocUnit> aligned =
        [
            new(NumberedParagraph(1), "\n\n", null, null),
            new(NumberedParagraph(2).Replace("Some", "Edited"), "\n\n", null, null),
            new(longLine, "\n\n", 1, "T1"),
            new(tail, "", 2, "T2"),
        ];

        var windows = EditTranslation.PlanWindows(aligned, basis, maxChunkChars: 1_800, mustSplit: true, oldText: "", newText: "");

        var single = Assert.Single(windows);
        Assert.Equal((0, 1), (single.StartUnit, single.EndUnit));
        Assert.Single(single.WindowBasis);
        Assert.Equal(p1p2, single.WindowBasis[0].Source);
    }

    [Fact]
    public void EditTranslation_PlanWindows_KeepsPureRemovalNextToUnmatchedBlankUnit()
    {
        var spacer = new string('x', 1_200);
        List<EditDone> basis =
        [
            new("Deleted opening.", "\n\n", "T0"),
            new("Kept paragraph.", "\n\n", "T1"),
            new(spacer, "\n\n", "T2"),
            new("Kept tail.", "\n\n", "T3"),
            new("Deleted trailing.", "", "T4"),
        ];
        List<AlignedDocUnit> aligned =
        [
            new("   ", "\n", null, null), // unmatched blank unit before opening deletion's next match
            new("Kept paragraph.", "\n\n", 1, "T1"),
            new(spacer, "\n\n", 2, "T2"),
            new("Kept tail.", "\n\n", 3, "T3"),
            new("   ", "", null, null), // unmatched blank unit after trailing deletion
        ];

        var windows = EditTranslation.PlanWindows(aligned, basis, maxChunkChars: 1_000, mustSplit: true, oldText: "", newText: "");

        Assert.Equal(2, windows.Count);
        Assert.Contains(windows[0].WindowBasis, b => b.Source == "Deleted opening.");
        Assert.Contains(windows[1].WindowBasis, b => b.Source == "Deleted trailing.");
    }

    [Fact]
    public void EditTranslation_RejectsInlineCodeMentionsAndUnknownTruncation()
    {
        var codes = EditTranslation.Codes(4, "");
        List<EditUnit> units =
        [
            new(codes[0], "Edited.", "\n\n", null),
            new(codes[1], "Has [[foo]] inside.", "\n\n", "Есть [[foo]] внутри."),
            new(codes[2], "Plain paragraph.", "\n\n", "Обычный абзац."),
            new(codes[3], "Fourth paragraph.", "", "Четвёртый абзац."),
        ];
        List<EditDone> afterFirst = units.Select(u => new EditDone(u.Source, u.Separator, u.Previous ?? "Правка.")).ToList();

        // B1 inline code mention fails B1
        var b1Inline = EditTranslation.ReadAnswer($"For [[{codes[0]}]] the translation is:\nПравка.", units, [codes[0]]);
        Assert.Null(EditTranslation.TryApplyFirst(b1Inline, isCut: false, units).Merged);

        // R4 inline commentary is ignored
        var r4Inline = EditTranslation.ReadAnswer($"Note: [[{codes[2]}]] stays unchanged.", units, []);
        var r4InlineOut = EditTranslation.TryApplySecond(r4Inline, isCut: false, units, afterFirst, new HashSet<string>());
        Assert.False(r4InlineOut.Fallback);
        Assert.Equal("Обычный абзац.", r4InlineOut.Final![2].Translation);

        // R4 case-changed user bracket [[FOO]] does not split the segment (1/3 unedited < 50%)
        var r4Bracket = EditTranslation.ReadAnswer($"[[{codes[1]}]]\nТут есть [[FOO]] внутри.", units, []);
        var r4BracketOut = EditTranslation.TryApplySecond(r4Bracket, isCut: false, units, afterFirst, new HashSet<string>());
        Assert.False(r4BracketOut.Fallback);
        Assert.Equal("Тут есть [[FOO]] внутри.", r4BracketOut.Final![1].Translation);

        // R4 unknown marker following a known segment rejects the truncated segment
        var r4Trunc = EditTranslation.ReadAnswer($"[[{codes[2]}]]\nНачало [[zzz]] хвост.", units, []);
        var r4TruncOut = EditTranslation.TryApplySecond(r4Trunc, isCut: false, units, afterFirst, new HashSet<string>());
        Assert.False(r4TruncOut.Fallback);
        Assert.Equal("Обычный абзац.", r4TruncOut.Final![2].Translation);
    }

    [Fact]
    public void EditChanges_Words_HandlesLoneSurrogateWithoutThrowing()
    {
        var words = EditChanges.Words("hello \uD800 world");
        Assert.NotEmpty(words);
        Assert.Contains(words, w => w.Text == "hello");
        Assert.Contains(words, w => w.Text == "world");
    }

    [Fact]
    public void EditTranslation_PlanWindows_AdjacentWindowsNeverStealBasisItems()
    {
        var b0 = new string('a', 200);
        var b1 = new string('b', 100); // deleted
        var b2 = new string('c', 9_700);
        var b3 = new string('d', 500); // replaced by u2
        var b4 = new string('e', 200);
        List<EditDone> basis =
        [
            new(b0, "\n\n", "T0"),
            new(b1, "\n\n", "T1"),
            new(b2, "\n\n", "T2"),
            new(b3, "\n\n", "T3"),
            new(b4, "", "T4"),
        ];

        // Right-side adjacency: Window 0 removes b1, Window 1 replaces b3 with u2
        List<AlignedDocUnit> rightAligned =
        [
            new(b0, "\n\n", 0, "T0"),
            new(b2, "\n\n", 2, "T2"),
            new(new string('f', 500), "\n\n", null, null),
            new(b4, "", 4, "T4"),
        ];
        var rightWindows = EditTranslation.PlanWindows(rightAligned, basis, maxChunkChars: 12_000, mustSplit: true, oldText: "", newText: "");
        Assert.Equal(2, rightWindows.Count);
        Assert.Contains(rightWindows[0].WindowBasis, b => b.Source == b1);
        Assert.DoesNotContain(rightWindows[0].WindowBasis, b => b.Source == b3);
        Assert.DoesNotContain(rightWindows[1].WindowBasis, b => b.Source == b1);
        Assert.Contains(rightWindows[1].WindowBasis, b => b.Source == b3);

        // Left-side adjacency: Window 0 replaces b1 with u1, Window 1 removes b3
        List<AlignedDocUnit> leftAligned =
        [
            new(b0, "\n\n", 0, "T0"),
            new(new string('g', 500), "\n\n", null, null),
            new(b2, "\n\n", 2, "T2"),
            new(b4, "", 4, "T4"),
        ];
        var leftWindows = EditTranslation.PlanWindows(leftAligned, basis, maxChunkChars: 12_000, mustSplit: true, oldText: "", newText: "");
        Assert.Equal(2, leftWindows.Count);
        Assert.Contains(leftWindows[0].WindowBasis, b => b.Source == b1);
        Assert.DoesNotContain(leftWindows[0].WindowBasis, b => b.Source == b3);
        Assert.DoesNotContain(leftWindows[1].WindowBasis, b => b.Source == b1);
        Assert.Contains(leftWindows[1].WindowBasis, b => b.Source == b3);

        // Leading insertion before BasisIndex == 0: basisEnd is -1 (found), not "not found"
        List<AlignedDocUnit> leadingInsert =
        [
            new(new string('z', 10_000), "\n\n", null, null),
            new(b0, "\n\n", 0, "T0"),
            new(b1, "", 1, "T1"),
        ];
        var leadWindows = EditTranslation.PlanWindows(leadingInsert, [new(b0, "\n\n", "T0"), new(b1, "", "T1")],
            maxChunkChars: 12_000, mustSplit: true, oldText: "", newText: "");
        var leadSingle = Assert.Single(leadWindows);
        Assert.Empty(leadSingle.WindowBasis);
        Assert.False(leadSingle.EligibleForEdit);
    }

    [Fact]
    public void EditChanges_HugeCjkParagraph_ClassifiesAsRewrittenWithoutHugeLcs()
    {
        var body = new string('汉', 3_000);
        var oldText = "甲" + body + "乙";
        var newText = "丙" + body + "丁";
        List<EditDone> basis = [new(oldText, "", "Old translation.")];
        List<EditUnit> units = [new("aaa", newText, "", null)];

        var lines = EditChanges.Lines(basis, units, inContext: true, standing: true, unquoted: true);

        var single = Assert.Single(lines);
        Assert.Equal("[[aaa]] is new or rewritten.", single.Text);

        // Exercise Join's MaxLcsCells guard: f0 matches n0 (750*1333 <= 1_000_000), then f1..f15 grow group.Old past 8,000 CJK chars
        var aChars = string.Concat(Enumerable.Range(0x4E00, 750).Select(c => (char)c));
        var bChars = string.Concat(Enumerable.Range(0x5200, 583).Select(c => (char)c));
        var filler = string.Concat(Enumerable.Range(0x5600, 249).Select(c => (char)c));
        var fUnit = bChars[..251] + filler;
        var joinBasis = new List<EditDone> { new(aChars, "\n", "T0") };
        for (var k = 1; k <= 15; k++) joinBasis.Add(new(fUnit, k < 15 ? "\n" : "", $"T{k}"));
        List<EditUnit> joinUnits = [new("bbb", aChars + bChars, "", null)];

        var joinLines = EditChanges.Lines(joinBasis, joinUnits, inContext: true, standing: true, unquoted: true);
        Assert.NotEmpty(joinLines);
    }

    // ---- 10. Property tests (>= 10,000 seeds) ---------------------

    [Fact]
    public void EditChanges_PropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_EDIT_CHANGES_SEEDS"), out var wanted) ? wanted : 10_000;
        var vocab = new[] { "Tomas", "Lukas", "Berg", "she", "he", "the", "dog", "cat", "call", "met", "yesterday", "harbour", "40", "他", "她", "王", "，", ",", "- ", "\"" };

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var oldCount = rng.Next(2, 8);
            var oldSources = Enumerable.Range(0, oldCount)
                .Select(i => (rng.Next(4) == 0 ? "- " : "") + string.Join(' ', Enumerable.Range(0, rng.Next(2, 8)).Select(_ => vocab[rng.Next(vocab.Length)])) + ".")
                .ToList();
            var basis = oldSources.Select(s => new EditDone(s, "\n\n", "T:" + s)).ToList();

            var newSources = new List<string>(oldSources);
            var ops = rng.Next(1, 4);
            for (var op = 0; op < ops; op++)
            {
                switch (rng.Next(4))
                {
                    case 0 when newSources.Count > 1: newSources.RemoveAt(rng.Next(newSources.Count)); break;
                    case 1: newSources.Insert(rng.Next(newSources.Count + 1), "Inserted sentence " + rng.Next(100) + "."); break;
                    case 2 when newSources.Count > 0:
                        var idx = rng.Next(newSources.Count);
                        newSources[idx] = newSources[idx].Replace(vocab[rng.Next(vocab.Length)], "NEW_" + rng.Next(50));
                        break;
                    case 3 when newSources.Count > 1:
                        var from = rng.Next(newSources.Count);
                        var item = newSources[from];
                        newSources.RemoveAt(from);
                        newSources.Insert(rng.Next(newSources.Count + 1), item);
                        break;
                }
            }

            var match = EditChanges.Match(oldSources, newSources);
            var codes = EditTranslation.Codes(newSources.Count, "");
            var units = newSources.Select((s, i) => new EditUnit(codes[i], s, i < newSources.Count - 1 ? "\n\n" : "",
                match[i] is { } oldIdx ? basis[oldIdx].Translation : null)).ToList();

            var lines = EditChanges.Lines(basis, units, inContext: true, standing: true, unquoted: true);
            var uneditedCodes = units.Where(u => u.Previous is not null).Select(u => u.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var line in lines)
            {
                Assert.False(string.IsNullOrWhiteSpace(line.Text), $"seed {seed}: empty change line");
                Assert.DoesNotContain("Before the edit:", line.Text);
                Assert.All(line.StandsIn, c => Assert.True(uneditedCodes.Contains(c), $"seed {seed}: standing code {c} is not unedited"));
            }
        }
    }

    [Fact]
    public void EditTranslation_AnswerParsingAndApplyPropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_EDIT_ANSWER_SEEDS"), out var wanted) ? wanted : 10_000;
        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var count = rng.Next(3, 12);
            var codes = EditTranslation.Codes(count, "");
            var units = Enumerable.Range(0, count).Select(i =>
            {
                var edited = i == 0 || rng.Next(4) == 0;
                var src = (rng.Next(3) == 0 ? "- " : "") + $"Unit {i} content words here.";
                return new EditUnit(codes[i], src, "\n\n", edited ? null : "OLD_" + src);
            }).ToList();
            var required = units.Where(u => u.Previous is null).Select(u => u.Code).ToList();
            var standingCodes = units.Where(u => u.Previous is not null && rng.Next(4) == 0).Select(u => u.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Build B1 answer
            var b1Parts = new List<string>();
            foreach (var u in units)
            {
                if (u.Previous is null || rng.Next(5) == 0)
                {
                    var marker = TextChunker.ListItemRegex().Match(u.Source).Value;
                    var indent = rng.Next(3) == 0 ? "    " : "";
                    var blank = rng.Next(3) == 0 ? "\n" : "";
                    b1Parts.Add($"[[{u.Code}]]\n{blank}{indent}{marker}NEW_{u.Source}");
                }
            }
            var b1Answer = string.Join("\n\n", b1Parts);
            var b1Parsed = EditTranslation.ReadAnswer(b1Answer, units, required);
            var b1Outcome = EditTranslation.TryApplyFirst(b1Parsed, isCut: false, units);

            Assert.Null(b1Outcome.FailureReason);
            Assert.NotNull(b1Outcome.Merged);
            Assert.Equal(count, b1Outcome.Merged!.Count);
            foreach (var u in b1Outcome.Merged)
                Assert.False(u.Translation.StartsWith('\n') || u.Translation.StartsWith('\r'), $"seed {seed}: leading blank line in B1 merged translation");

            // Build R4 answer with random valid/rejected/standing/unknown segments
            var r4Parts = new List<string>();
            var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in units)
            {
                if (rng.Next(3) != 0) continue;
                touched.Add(u.Code);
                var marker = TextChunker.ListItemRegex().Match(u.Source).Value;
                r4Parts.Add($"[[{u.Code}]]\n{marker}R4_{u.Source}");
            }
            var r4Answer = r4Parts.Count == 0 ? "NONE" : string.Join("\n\n", r4Parts);
            var r4Parsed = EditTranslation.ReadAnswer(r4Answer, units, []);
            var r4Outcome = EditTranslation.TryApplySecond(r4Parsed, isCut: false, units, b1Outcome.Merged, standingCodes);

            Assert.False(r4Outcome.Fallback, $"seed {seed}: unexpected fallback");
            Assert.NotNull(r4Outcome.Final);
            for (var i = 0; i < count; i++)
            {
                if (units[i].Previous is null || standingCodes.Contains(units[i].Code))
                    Assert.Equal(b1Outcome.Merged[i].Translation, r4Outcome.Final![i].Translation);
            }
        }
    }

    [Fact]
    public async Task EditFlow_LeadingAndTrailingHiddenOnlyLines_PreservesLineBreaks()
    {
        string[] samples =
        [
            "\u200B\u200B\u200B\nPara 1.\n\nPara 2.",
            "\uFEFF\r\nPara 1.\r\n\r\nPara 2.",
            "\u200B\n\nPara 1.\n\nPara 2.",
            "\nPara 1.\n\nPara 2.",
            "Para 1.\n\nPara 2 without period\n\u200B\u200B\u200B",
            "Para 1.\r\n\r\nPara 2 without period\r\n\uFEFF",
            "Para 1.\n\nPara 2.\n\u200B\n",
            "\u200B\n\uFEFF",
        ];

        foreach (var sample in samples)
        {
            var (units, _) = EditTranslation.AlignDocument(sample, [], maxChunkChars: 12_000, mustSplit: false);
            Assert.Equal(sample, string.Concat(units.Select(u => u.Text + u.SeparatorAfter)));
            foreach (var u in units)
            {
                if (u.IsBlank) continue;
                var lines = u.Text.Replace("\r", "").Split('\n');
                Assert.False(TextRules.HasNothingToTranslate(lines[0]),
                    $"Non-blank unit starts with blank/hidden-only line for {JsonSerializer.Serialize(sample)}: {JsonSerializer.Serialize(u.Text)}");
                Assert.False(TextRules.HasNothingToTranslate(lines[^1]),
                    $"Non-blank unit ends with blank/hidden-only line for {JsonSerializer.Serialize(sample)}: {JsonSerializer.Serialize(u.Text)}");
            }
        }

        // End-to-end check: removing blank lines around leading/trailing hidden-only lines and editing first & last units
        static string HiddenAwareTranslate(string source) => string.Join('\n', source.Split('\n').Select(line =>
            TextRules.HasNothingToTranslate(line) || IsMarkLine(line) ? TextRules.StripHidden(line)
                : line.Insert(Regex.Match(line, @"^\s*(?:(?:-|\d{1,3}\.)[ \t]+)?").Length, "de ")));

        var initial = "\u200B\u200B\u200B\n\n" + ManyParagraphs(19) + "\n\nParagraph 20 without period\n\n\u200B\u200B\u200B";
        var edited = "\u200B\u200B\u200B\n" + ManyParagraphs(19).Replace("Paragraph 1. Some", "Paragraph 1. Other")
            + "\n\nParagraph 20 without period edited\n\u200B\u200B\u200B";

        await WithMarks((body, _) =>
        {
            if (IsEditFirstRequest(body))
            {
                var user = ContentOf(body, "user");
                var nonce = NonceOfRequest(body);
                var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                var missing = MissingCodesOf(user);
                return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code => $"[[{code}]]\n" + HiddenAwareTranslate(srcUnits[code])))));
            }
            if (IsEditSecondRequest(body))
                return Task.FromResult(TextAnswer("NONE"));
            return Task.FromResult(TextAnswer(HiddenAwareTranslate(SourceOf(body))));
        }, async (vm, http, history, _) =>
        {
            await Translate(vm, initial);
            var afterFirst = http.Bodies.Count;

            await Translate(vm, edited);

            Assert.True(http.Bodies.Skip(afterFirst).Any(IsEditFirstRequest), "Expected B1 edit request to run");
            var expected = TextRules.StripHidden(HiddenAwareTranslate(edited));
            Assert.StartsWith("\n", vm.OutputText, StringComparison.Ordinal);
            Assert.EndsWith("\n", vm.OutputText, StringComparison.Ordinal);
            Assert.Equal(expected, vm.OutputText);

            var latest = history.SnapshotEntries()[0];
            Assert.NotNull(latest.Parts);
            var sourceEnd = 0;
            var outputEnd = 0;
            foreach (var place in latest.Parts!.Places)
            {
                Assert.True(place.SourceStart >= sourceEnd && place.SourceLength >= 0 && place.SourceStart <= latest.Source.Length - place.SourceLength);
                Assert.True(place.OutputStart >= outputEnd && place.OutputLength >= 0 && place.OutputStart <= latest.OriginalOutput.Length - place.OutputLength);
                Assert.True(TextRules.HasNothingToTranslate(latest.Source.Substring(sourceEnd, place.SourceStart - sourceEnd)));
                Assert.True(TextRules.HasNothingToTranslate(latest.OriginalOutput.Substring(outputEnd, place.OutputStart - outputEnd)));
                sourceEnd = place.SourceStart + place.SourceLength;
                outputEnd = place.OutputStart + place.OutputLength;
            }
            Assert.True(TextRules.HasNothingToTranslate(latest.Source[sourceEnd..]));
            Assert.True(TextRules.HasNothingToTranslate(latest.OriginalOutput[outputEnd..]));
        });
    }

    [Fact]
    public void EditTranslation_PlanWindows_TrailingRemovalWithTrailingBlankUnitAnchorsAtLastNonBlank()
    {
        var b0 = new string('a', 200);
        var b1 = new string('b', 10_000);
        var b2 = new string('c', 200); // deleted
        List<EditDone> basis =
        [
            new(b0, "\n\n", "T0"),
            new(b1, "\n\n", "T1"),
            new(b2, "", "T2"),
        ];
        List<AlignedDocUnit> units =
        [
            new(b0, "\n\n", 0, "T0"),
            new(b1, "\n\n", 1, "T1"),
            new("\u200B", "", null, null),
        ];

        var windows = EditTranslation.PlanWindows(units, basis, maxChunkChars: 12_000, mustSplit: true, oldText: "", newText: "");

        var window = Assert.Single(windows);
        Assert.True(window.StartUnit <= 1, $"Expected StartUnit <= 1 to include last non-blank unit, got {window.StartUnit}");
        Assert.Equal(2, window.EndUnit);
        Assert.Contains(window.WindowBasis, b => b.Source == b2);
    }

    // ---- 11. Unified TranslateCore loop for post-edit fallback, partial saves, billing, and cancel ---------------------

    [Fact]
    public Task EditFlow_Over20k_MiddleFallbackSendsPrecedingContextAndStreamsProgress() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_B1_MARKER")) + Stop + UsageLine(100, 50) + Done));
            if (IsEditSecondRequest(body))
                return Task.FromResult(SseAnswer(Delta("GARBAGE") + Stop + UsageLine(200, 60) + Done));
            return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(300, 150) + Done));
        },
        async (_, http, history, coordinator) =>
        {
            var v1 = ManyParagraphs(120); // ~24,000 chars
            var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");

            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
            var afterFirst = http.Bodies.Count;

            var shown = new List<string>();
            var progress = new List<(int Current, int Total)>();
            var outcome = await coordinator.TranslateAsync(
                v2, "en", "de", QualityTier.Standard,
                shown.Add,
                onProgress: (cur, total) => progress.Add((cur, total)));

            Assert.Equal(afterFirst + 3, http.Bodies.Count); // B1 + R4 + fallback chunk
            var fallbackSrc = SourceOf(http.Bodies[^1]);
            var firstParaMatch = Regex.Match(fallbackSrc, @"Paragraph (\d+)\.");
            Assert.True(firstParaMatch.Success);
            var prevParaNum = int.Parse(firstParaMatch.Groups[1].Value) - 1;
            Assert.True(prevParaNum >= 1);
            var prevPara = NumberedParagraph(prevParaNum);
            var fallbackUser = ContentOf(http.Bodies[^1], "user");
            Assert.Contains("PRECEDING CONTEXT", fallbackUser);
            Assert.Contains(prevPara, fallbackUser); // tail of prior source
            Assert.Contains(Translated(prevPara), fallbackUser); // tail of prior translation
            Assert.Contains(progress, p => p.Total > 1);
            Assert.NotEmpty(shown);
            Assert.DoesNotContain(shown, s => s.Contains("UNCHECKED_B1_MARKER", StringComparison.Ordinal));
            Assert.Equal(Translated(v2), outcome.Entry.Output);
            Assert.Equal((600, 260), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
        });

    [Fact]
    public Task EditFlow_Over20k_Appended40kFailsOnFourthRequest_SavesThreeChunksShowsPartialAndRetrySendsOnlyFourth()
    {
        var appendedChunkReq = 0;
        var failFourth = true;
        return WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body) || IsEditSecondRequest(body))
                    throw new InvalidOperationException("Appended 40k block must not use B1/R4 edit prompt");
                var src = SourceOf(body);
                if (src.Contains("Paragraph 121.", StringComparison.Ordinal) ||
                    src.Contains("Paragraph 200.", StringComparison.Ordinal) ||
                    src.Contains("Paragraph 280.", StringComparison.Ordinal) ||
                    src.Contains("Paragraph 330.", StringComparison.Ordinal))
                {
                    if (++appendedChunkReq == 4 && failFourth)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                }
                return Task.FromResult(SseAnswer(Delta(Translated(src)) + Stop + UsageLine(100, 50) + Done));
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(120);
                var appended = ParagraphList([.. Enumerable.Range(121, 220).Select(i => NumberedParagraph(i))]); // ~42,000 chars -> 4 chunks at 12,000
                var v2 = v1 + "\n\n" + appended;

                await Translate(vm, v1);
                var afterFirst = http.Bodies.Count;

                // Verify our test input really splits into 4 appended chunks
                var appendedSplit = TextChunker.Split(appended, 12_000);
                Assert.Equal(4, appendedSplit.Count);

                await Translate(vm, v2);
                Assert.Equal(afterFirst + 4, http.Bodies.Count);
                Assert.True(vm.IsError);
                Assert.Contains("PRECEDING CONTEXT", ContentOf(http.Bodies[afterFirst], "user"));
                Assert.Contains(Translated(NumberedParagraph(120)), ContentOf(http.Bodies[afterFirst], "user"));

                Assert.NotEmpty(vm.OutputText);
                Assert.Contains(Translated(NumberedParagraph(1)), vm.OutputText);
                Assert.Contains(Translated(NumberedParagraph(120)), vm.OutputText);
                var chunk1FirstPara = appendedSplit[0].Text.Split("\n\n")[0];
                var chunk3LastPara = appendedSplit[2].Text.Split("\n\n")[^1];
                var chunk4FirstPara = appendedSplit[3].Text.Split("\n\n")[0];
                Assert.Contains(Translated(chunk1FirstPara), vm.OutputText);
                Assert.Contains(Translated(chunk3LastPara), vm.OutputText);
                Assert.DoesNotContain(Translated(chunk4FirstPara), vm.OutputText);

                Assert.NotNull(history.Entries[0].Parts);
                Assert.False(history.Entries[0].Parts!.IsCompleted);
                Assert.Equal((300, 150), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));

                // Retry sends ONLY the 4th chunk with preceding context from chunk 3
                failFourth = false;
                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(beforeRetry + 1, http.Bodies.Count);
                Assert.Contains("PRECEDING CONTEXT", ContentOf(http.Bodies[^1], "user"));
                Assert.Contains(Translated(chunk3LastPara), ContentOf(http.Bodies[^1], "user"));
                Assert.Equal(Translated(v2), vm.OutputText);
                Assert.NotNull(history.Entries[0].Parts);
                Assert.True(history.Entries[0].Parts!.IsCompleted);
                Assert.Equal((400, 200), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    [Theory]
    [InlineData("r4_http_error")]
    [InlineData("fallback_http_error")]
    public Task EditFlow_Over20k_TwoWindows_FailureInSecondWindowPreservesFirstWindowAndBillsOnce(string failureMode)
    {
        var window1Failed = false;
        var shouldFail = true;
        var v1Done = false;
        var verifiedP16 = "W0_R4_VERIFIED_P16 " + Translated(NumberedParagraph(16));
        return WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    if (srcUnits.Values.Any(v => v.Contains("Paragraph 15.", StringComparison.Ordinal)))
                        return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done));
                    return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_W1_B1")) + Stop + UsageLine(120, 60) + Done));
                }
                if (IsEditSecondRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    if (srcUnits.Values.Any(v => v.Contains("Paragraph 15.", StringComparison.Ordinal)))
                    {
                        var p16Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 16.", StringComparison.Ordinal)).Key;
                        return Task.FromResult(SseAnswer(Delta($"[[{p16Code}]]\n{verifiedP16}") + Stop + UsageLine(110, 20) + Done));
                    }
                    if (failureMode == "r4_http_error" && shouldFail)
                    {
                        window1Failed = true;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                    }
                    return Task.FromResult(SseAnswer(Delta("GARBAGE") + Stop + UsageLine(130, 30) + Done));
                }
                var src = SourceOf(body);
                if (v1Done && failureMode == "fallback_http_error" && shouldFail && src.Contains("Paragraph 135.", StringComparison.Ordinal))
                {
                    window1Failed = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                }
                var usage = window1Failed ? UsageLine(140, 70) : UsageLine(50, 25);
                return Task.FromResult(SseAnswer(Delta(Translated(src)) + Stop + usage + Done));
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(150); // ~30,000 chars
                var v2 = v1
                    .Replace("Paragraph 15. Some words", "Paragraph 15. First edit")
                    .Replace("Paragraph 135. Some words", "Paragraph 135. Second edit");

                await Translate(vm, v1);
                v1Done = true;
                await Translate(vm, v2);

                Assert.True(vm.IsError);
                Assert.Contains("W0_R4_VERIFIED_P16", vm.OutputText);
                Assert.Contains(Translated(NumberedParagraph(80)), vm.OutputText);
                Assert.DoesNotContain("UNCHECKED_W1_B1", vm.OutputText);

                var expectedFailedPrompt = failureMode == "r4_http_error" ? 330 : 460;
                var expectedFailedCompletion = failureMode == "r4_http_error" ? 130 : 160;
                Assert.NotNull(history.Entries[0].Parts);
                Assert.False(history.Entries[0].Parts!.IsCompleted);
                Assert.Contains("W0_R4_VERIFIED_P16", history.Entries[0].Output);
                Assert.DoesNotContain("UNCHECKED_W1_B1", history.Entries[0].Output);
                Assert.Equal((expectedFailedPrompt, expectedFailedCompletion), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));

                shouldFail = false;
                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);

                Assert.Equal(beforeRetry + 1, http.Bodies.Count); // Window 1 only
                var retrySrc = SourceOf(http.Bodies[^1]);
                Assert.Contains("Paragraph 135. Second edit", retrySrc);
                Assert.DoesNotContain("Paragraph 15.", retrySrc);
                Assert.DoesNotContain("Paragraph 16.", retrySrc);
                Assert.Contains("W0_R4_VERIFIED_P16", vm.OutputText);
                Assert.Contains(Translated(NumberedParagraph(135).Replace("Paragraph 135. Some words", "Paragraph 135. Second edit")), vm.OutputText);
                Assert.NotNull(history.Entries[0].Parts);
                Assert.True(history.Entries[0].Parts!.IsCompleted);
                Assert.Equal((expectedFailedPrompt + 140, expectedFailedCompletion + 70),
                    (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    [Fact]
    public async Task EditFlow_B1R4UsageBilledOnce_OnFallbackFailureAndLaterCommit()
    {
        // Sub-case A: <= 20k single window, B1 + R4 GARBAGE + fallback HTTP 500
        await WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                    return Task.FromResult(SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_B1_SHORT")) + Stop + UsageLine(100, 50) + Done));
                if (IsEditSecondRequest(body))
                    return Task.FromResult(SseAnswer(Delta("GARBAGE") + Stop + UsageLine(200, 60) + Done));
                if (SourceOf(body).Contains("Edited words", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(10, 5) + Done));
            },
            async (_, _, history, coordinator) =>
            {
                var v1 = ManyParagraphs(12);
                var v2 = v1.Replace("Paragraph 2. Some words", "Paragraph 2. Edited words");
                await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });
                var shown = new List<string>();

                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, shown.Add));

                Assert.DoesNotContain(shown, s => s.Contains("UNCHECKED_B1_SHORT", StringComparison.Ordinal));
                Assert.Single(history.Entries);
                Assert.Equal(v1, history.Entries[0].Source);
                var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
                Assert.Equal((300, 110), (next.PromptTokens, next.CompletionTokens));
            });

        // Sub-case B: > 20k single window in middle, B1 + R4 HTTP 500 -> retry still runs B1+R4 (v1 not shadowed) and bills once
        var attempt = 0;
        await WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                {
                    attempt++;
                    return Task.FromResult(attempt == 1
                        ? SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_B1_MID")) + Stop + UsageLine(100, 50) + Done)
                        : SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(105, 55) + Done));
                }
                if (IsEditSecondRequest(body))
                {
                    return Task.FromResult(attempt == 1
                        ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        : SseAnswer(Delta("NONE") + Stop + UsageLine(115, 25) + Done));
                }
                return Task.FromResult(SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(10, 5) + Done));
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(120);
                var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
                await Translate(vm, v1);

                await Translate(vm, v2);
                Assert.True(vm.IsError);
                Assert.DoesNotContain("UNCHECKED_B1_MID", vm.OutputText);
                Assert.Single(history.Entries);
                Assert.Equal(v1, history.Entries[0].Source);

                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(beforeRetry + 2, http.Bodies.Count); // retry STILL runs B1 + R4 (v1 was not shadowed)
                Assert.True(IsEditFirstRequest(http.Bodies[beforeRetry]));
                Assert.True(IsEditSecondRequest(http.Bodies[beforeRetry + 1]));
                Assert.Equal(Translated(v2), vm.OutputText);
                Assert.Equal((320, 130), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    [Fact]
    public async Task EditFlow_Over20k_CancelInSecondWindowPreservesFirstWindow_CancelInFirstWindowKeepsV1()
    {
        // Sub-case A: cancel during Window 1 R4 preserves verified Window 0 and bills once
        var w1R4Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    if (srcUnits.Values.Any(v => v.Contains("Paragraph 15.", StringComparison.Ordinal)))
                        return SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done);
                    return SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_W1_B1")) + Stop + UsageLine(120, 60) + Done);
                }
                if (IsEditSecondRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    if (srcUnits.Values.Any(v => v.Contains("Paragraph 15.", StringComparison.Ordinal)))
                    {
                        var p16Code = srcUnits.Single(kv => kv.Value.StartsWith("Paragraph 16.", StringComparison.Ordinal)).Key;
                        var verified = "W0_VERIFIED " + Translated(NumberedParagraph(16));
                        return SseAnswer(Delta($"[[{p16Code}]]\n{verified}") + Stop + UsageLine(110, 20) + Done);
                    }
                    w1R4Started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(140, 70) + Done);
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(150);
                var v2 = v1
                    .Replace("Paragraph 15. Some words", "Paragraph 15. First edit")
                    .Replace("Paragraph 135. Some words", "Paragraph 135. Second edit");
                await Translate(vm, v1);

                vm.InputText = v2;
                var run = vm.TranslateAsync();
                await WithTimeout(w1R4Started.Task, "Window 1 R4 start");
                vm.StopCommand.Execute(null);
                await run;
                await vm.WhenIdleAsync();

                Assert.Contains("W0_VERIFIED", vm.OutputText);
                Assert.DoesNotContain("UNCHECKED_W1_B1", vm.OutputText);
                Assert.NotNull(history.Entries[0].Parts);
                Assert.False(history.Entries[0].Parts!.IsCompleted);
                Assert.Contains("W0_VERIFIED", history.Entries[0].Output);
                Assert.DoesNotContain("UNCHECKED_W1_B1", history.Entries[0].Output);
                Assert.Equal((330, 130), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));

                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(beforeRetry + 1, http.Bodies.Count); // Window 0 reused, only Window 1 sent
                Assert.Contains("W0_VERIFIED", vm.OutputText);
            });

        // Sub-case B: cancel during Window 0 R4 on >20k single window leaves output empty, keeps v1, retry runs B1+R4 and bills cancelled B1 once
        var w0R4Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var w0Attempt = 0;
        await WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                {
                    w0Attempt++;
                    return w0Attempt == 1
                        ? SseAnswer(Delta(EditFirstEchoAnswer(body, (_, _) => "UNCHECKED_W0_B1")) + Stop + UsageLine(100, 50) + Done)
                        : SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(105, 55) + Done);
                }
                if (IsEditSecondRequest(body))
                {
                    if (w0Attempt == 1)
                    {
                        w0R4Started.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return SseAnswer(Delta("NONE") + Stop + UsageLine(115, 25) + Done);
                }
                return SseAnswer(Delta(Translated(SourceOf(body))) + Stop + UsageLine(10, 5) + Done);
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(120);
                var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
                await Translate(vm, v1);

                vm.InputText = v2;
                var run = vm.TranslateAsync();
                await WithTimeout(w0R4Started.Task, "Window 0 R4 start");
                vm.StopCommand.Execute(null);
                await run;
                await vm.WhenIdleAsync();

                Assert.Equal("", vm.OutputText);
                Assert.Single(history.Entries);
                Assert.Equal(v1, history.Entries[0].Source);

                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(beforeRetry + 2, http.Bodies.Count);
                Assert.Equal(Translated(v2), vm.OutputText);
                Assert.Equal((320, 130), (history.Entries[0].PromptTokens, history.Entries[0].CompletionTokens));
            });
    }

    [Fact]
    public Task EditFlow_Over20k_CancelDuringWindow0Fallback_RetryReusesTrailingUnchangedParagraphs()
    {
        var fallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelFallback = true;
        return WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                    return SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done);
                if (IsEditSecondRequest(body))
                    return SseAnswer(Delta("GARBAGE") + Stop + UsageLine(200, 60) + Done);
                var src = SourceOf(body);
                if (cancelFallback && src.Contains("Edited words", StringComparison.Ordinal))
                {
                    fallbackStarted.TrySetResult();
                    await Task.Delay(100, ct); // lets the first delta be shown at once past StreamSingleAsync's 60ms coalesce window
                    return HangingSse(Delta("de Paragraph 36."));
                }
                return SseAnswer(Delta(Translated(src)) + Stop + UsageLine(150, 75) + Done);
            },
            async (vm, http, history, _) =>
            {
                var v1 = ManyParagraphs(120);
                var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
                await Translate(vm, v1);

                vm.InputText = v2;
                var run = vm.TranslateAsync();
                await WithTimeout(fallbackStarted.Task, "Window 0 fallback start");
                await UntilTrue(() => vm.OutputText.EndsWith("de Paragraph 36.", StringComparison.Ordinal));
                vm.StopCommand.Execute(null);
                await run;
                await vm.WhenIdleAsync();

                Assert.NotNull(history.Entries[0].Parts);
                Assert.False(history.Entries[0].Parts!.IsCompleted);

                cancelFallback = false;
                var beforeRetry = http.Bodies.Count;
                await Translate(vm, v2);

                Assert.Equal(beforeRetry + 1, http.Bodies.Count);
                var retrySrc = SourceOf(http.Bodies[^1]);
                Assert.Contains("Paragraph 60. Edited words", retrySrc);
                Assert.DoesNotContain("Paragraph 1.", retrySrc);
                Assert.DoesNotContain("Paragraph 120.", retrySrc);
                Assert.Equal(Translated(v2), vm.OutputText);
            });
    }

    [Fact]
    public Task EditFlow_Over1500_WhitespaceOnlyEditSendsZeroRequestsAndPreservesEditFlow() => WithMarks(
        EditFlowEcho(),
        async (vm, http, history, _) =>
        {
            var v1 = ManyParagraphs(12);
            var p4 = NumberedParagraph(4);
            var v2 = v1.Replace(p4 + "\n\n", p4 + "\n\n\n");
            Assert.NotEqual(v1, v2);

            await Translate(vm, v1);
            var afterFirst = http.Bodies.Count;

            await Translate(vm, v2);
            Assert.Equal(afterFirst, http.Bodies.Count);
            Assert.Equal(Translated(v2), vm.OutputText);
            Assert.NotNull(history.Entries[0].Parts);
            Assert.True(history.Entries[0].Parts!.IsCompleted);

            var v3 = v2.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");
            await Translate(vm, v3);
            Assert.Equal(afterFirst + 2, http.Bodies.Count);
            Assert.True(IsEditFirstRequest(http.Bodies[afterFirst]));
            Assert.True(IsEditSecondRequest(http.Bodies[afterFirst + 1]));
            Assert.Equal(Translated(v3), vm.OutputText);
        });

    [Fact]
    public Task EditFlow_Over20k_CommitCancelled_SavesOlderUnfinishedRunBelowCancelledEntry()
    {
        var docAChunk2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v2FallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v1 = ManyParagraphs(120);
        var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
        var docA = string.Join("\n\n", Enumerable.Range(1, 140).Select(i =>
            $"Alpha {i}. " + string.Concat(Enumerable.Repeat("Different words in another document. ", 6)).Trim()));

        return WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                    return SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done);
                if (IsEditSecondRequest(body))
                    return SseAnswer(Delta("GARBAGE") + Stop + UsageLine(200, 60) + Done);
                var src = SourceOf(body);
                if (src.Contains("Alpha 1.", StringComparison.Ordinal))
                    return SseAnswer(Delta(Translated(src)) + Stop + UsageLine(70, 30) + Done);
                if (src.Contains("Alpha ", StringComparison.Ordinal))
                {
                    docAChunk2Started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                if (src.Contains("Edited words", StringComparison.Ordinal))
                {
                    v2FallbackStarted.TrySetResult();
                    await Task.Delay(100, ct); // lets the first delta be shown at once past StreamSingleAsync's 60ms coalesce window
                    return HangingSse(Delta("de Paragraph 36."));
                }
                return SseAnswer(Delta(Translated(src)) + Stop + UsageLine(10, 5) + Done);
            },
            async (vm, _, history, _) =>
            {
                await Translate(vm, v1);

                // Start translating unrelated long doc A; supersede it while chunk 2 is in flight so lastLongRun stays A with unsaved chunk 1
                vm.InputText = docA;
                var runA = vm.TranslateAsync();
                await WithTimeout(docAChunk2Started.Task, "doc A chunk 2 start");

                // Start translating v2 (edit at paragraph 60); await cancelled runA before cancelling v2 so pending order is deterministic
                vm.InputText = v2;
                var runV2 = vm.TranslateAsync();
                await runA;
                await WithTimeout(v2FallbackStarted.Task, "v2 fallback start");
                await UntilTrue(() => vm.OutputText.EndsWith("de Paragraph 36.", StringComparison.Ordinal));
                vm.StopCommand.Execute(null);
                await runV2;
                await vm.WhenIdleAsync();

                Assert.Equal(v2, history.Entries[0].Source);
                Assert.True(history.Entries[0].PromptTokens > 370 && history.Entries[0].CompletionTokens > 140);
                Assert.True(history.Entries[0].UsageEstimated);
                Assert.Equal(docA, history.Entries[1].Source);
                Assert.Equal((0, 0), (history.Entries[1].PromptTokens, history.Entries[1].CompletionTokens)); // must not drain v2's pending usage
                Assert.Equal(v1, history.Entries[2].Source);
            });
    }

    // ---- 12. Regression tests for audit findings F3, F4, F5, F7, F8, F9, prompt conflict, half-threshold removal, Thai/Lao, unfinished cloud bypass ----

    [Fact]
    public void Prompts_EditMode_DoesNotInstructFullDocumentTranslation()
    {
        var opts = new TranslationOptions().WithEditPartMarks("[[abc]]");
        var sys = Prompts.TranslateSystem("en", "ru", opts, QualityTier.Standard, "source_text-123456");

        Assert.DoesNotContain("Translate the record", sys);
        Assert.DoesNotContain("translate only between tags", sys);
        Assert.Contains("omit every unchanged part", sys, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NONE", sys);
        Assert.Contains("Before every translation you output, copy the code line of its part unchanged on its own line. The codes have no order; never invent or repeat one.", sys);
    }

    [Fact]
    public void EditTranslation_BuildSecond_ExplicitlyForbidsEchoingUnchangedParts()
    {
        List<EditDone> basis = [new("Hello world.", "\n\n", "Привет мир."), new("Stay same.", "", "Остаться.")];
        List<EditUnit> units = [new("abc", "Hello earth.", "\n\n", null), new("def", "Stay same.", "", "Остаться.")];
        List<EditDone> afterFirst = [new("Hello earth.", "\n\n", "Привет земля."), new("Stay same.", "", "Остаться.")];

        var req = EditTranslation.BuildSecond("sys", "source_text-123456", basis, units, afterFirst, "ru");

        Assert.Contains("ONLY", req.User);
        Assert.Contains("Never echo", req.User, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task EditFlow_PropagationUpdatingAllUneditedParagraphs_KeptWithoutFallback()
    {
        var p = Enumerable.Range(1, 8).Select(i => NumberedParagraph(i)).ToArray();
        var v1 = ParagraphList(p);
        var v2 = v1.Replace("Paragraph 1. Some words", "Paragraph 1. Edited words");

        return WithMarks(
            EditFlowEcho(
                r4Override: body =>
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    // Update 7 of 7 (100%) unedited paragraphs (e.g., gender or register propagation)
                    var lines = srcUnits.Where(kv => !kv.Value.Contains("Edited words"))
                        .Select(kv => $"[[{kv.Key}]]\nPROPAGATED " + Translated(kv.Value));
                    return string.Join("\n\n", lines);
                }),
            async (vm, http, _, _) =>
            {
                await Translate(vm, v1);
                await Translate(vm, v2);

                Assert.Equal(3, http.Bodies.Count); // whole + B1 + R4 (NO 4th fallback request!)
                for (var i = 2; i <= 8; i++)
                    Assert.Contains($"PROPAGATED de Paragraph {i}.", vm.OutputText);
            });
    }

    [Fact]
    public void EditFlow_StandingStopWordAndMultipleChanges_DoNotBlockValidR4Fixes()
    {
        // F3 reproducer: "Priya" -> "Rohan" AND "a" -> "the"
        List<EditDone> basis =
        [
            new("Priya works on a project for the northern site.", "\n\n", "Прия работает над проектом для северного участка."),
            new("Yesterday she signed a handover sheet for the manager.", "\n\n", "Вчера она подписала акт передачи для менеджера."),
            new("Later the director met a contractor who reports to Priya.", "", "Позже директор встретился с подрядчиком, который отчитывается перед Прией."),
        ];
        List<EditUnit> units =
        [
            new("aaa", "Rohan works on the project for the northern site.", "\n\n", null),
            new("bbb", "Yesterday she signed a handover sheet for the manager.", "\n\n", basis[1].Translation),
            new("ccc", "Later the director met a contractor who reports to Priya.", "", basis[2].Translation),
        ];
        List<EditDone> afterFirst =
        [
            new(units[0].Source, units[0].Separator, "Рохан работает над проектом для северного участка."),
            basis[1],
            basis[2],
        ];

        var r4Req = EditTranslation.BuildSecond("sys", "source_text-123456", basis, units, afterFirst, "ru");
        Assert.DoesNotContain("bbb", r4Req.StandingCodes);
        Assert.Contains("ccc", r4Req.StandingCodes); // ccc still literally says "Priya"

        var r4Out = "[[bbb]]\nВчера он подписал акт передачи для менеджера.\n\n[[ccc]]\nПозже директор встретился с подрядчиком, который отчитывается перед Роханом.";
        var parsed = EditTranslation.ReadAnswer(r4Out, units, []);
        var outcome = EditTranslation.TryApplySecond(parsed, false, units, afterFirst, r4Req.StandingCodes);
        Assert.False(outcome.Fallback);
        Assert.Contains("подписал", outcome.Final![1].Translation);
        Assert.Contains("Прией", outcome.Final![2].Translation);

        // Case-insensitive Standing: "She" matches lowercase "she"
        List<EditDone> caseBasis =
        [
            new("She told me to lock the harbour gate.", "\n\n", "Она сказала мне запереть ворота."),
            new("Later she checked the ledger inside.", "", "Позже она проверила книгу."),
        ];
        List<EditUnit> caseUnits =
        [
            new("aaa", "He told me to lock the harbour gate.", "\n\n", null),
            new("bbb", "Later she checked the ledger inside.", "", caseBasis[1].Translation),
        ];
        var caseLines = EditChanges.Lines(caseBasis, caseUnits, inContext: true, standing: true, unquoted: true);
        Assert.Contains(caseLines, l => l.StandsIn.Contains("bbb"));

        // Two non-trivial edits: unit standing for only one of them must NOT be blocked in R4
        List<EditDone> twoBasis =
        [
            new("Priya manages the Vault server.", "\n\n", "Прия управляет сервером Vault."),
            new("Yesterday she restarted the Vault service.", "", "Вчера она перезапустила сервис Vault."),
        ];
        List<EditUnit> twoUnits =
        [
            new("aaa", "Rohan manages the Keyring server.", "\n\n", null),
            new("bbb", "Yesterday she restarted the Vault service.", "", twoBasis[1].Translation),
        ];
        var twoReq = EditTranslation.BuildSecond("sys", "source_text-123456", twoBasis, twoUnits,
            [new(twoUnits[0].Source, twoUnits[0].Separator, "Рохан управляет сервером Keyring."), twoBasis[1]], "ru");
        Assert.DoesNotContain("bbb", twoReq.StandingCodes);
    }

    [Fact]
    public void EditTranslation_ReadAnswer_UnwrapsOuterFenceAndTagAndRejectsStrayClosings()
    {
        List<EditUnit> units = [new("abc", "Hello world.", "", null)];
        List<EditDone> afterFirst = [new("Hello world.", "", "Старый.")];
        List<EditUnit> r4Units = [new("abc", "Hello world.", "", "Старый.")];

        // Outer markdown fence unwrapped cleanly
        var pFence = EditTranslation.ReadAnswer("```\n[[abc]]\nПривет мир.\n```", units, ["abc"]);
        var oFence = EditTranslation.TryApplyFirst(pFence, false, units);
        Assert.NotNull(oFence.Merged);
        Assert.Equal("Привет мир.", oFence.Merged![0].Translation);

        // Outer <translation-nonce> tag unwrapped cleanly
        var pTag = EditTranslation.ReadAnswer("<translation-a1b2c3>\n[[abc]]\nПривет мир.\n</translation-a1b2c3>", units, ["abc"]);
        var oTag = EditTranslation.TryApplyFirst(pTag, false, units);
        Assert.NotNull(oTag.Merged);
        Assert.Equal("Привет мир.", oTag.Merged![0].Translation);

        // Stray closing </translation-nonce> without opener must be rejected
        var pStrayTag = EditTranslation.ReadAnswer("[[abc]]\nПривет мир.\n</translation-a1b2c3>", units, ["abc"]);
        Assert.Null(EditTranslation.TryApplyFirst(pStrayTag, false, units).Merged);
        var oR4StrayTag = EditTranslation.TryApplySecond(EditTranslation.ReadAnswer("[[abc]]\nПривет мир.\n</translation-a1b2c3>", r4Units, []),
            false, r4Units, afterFirst, new HashSet<string>());
        Assert.Equal("Старый.", oR4StrayTag.Final![0].Translation);

        // Stray closing markdown fence when source has none must be rejected
        var pStrayFence = EditTranslation.ReadAnswer("[[abc]]\nПривет мир.\n```", units, ["abc"]);
        Assert.Null(EditTranslation.TryApplyFirst(pStrayFence, false, units).Merged);

        // Source legitimately containing a markdown code fence must be preserved
        List<EditUnit> codeUnits = [new("abc", "Code:\n```\nfoo()\n```", "", null)];
        var pCode = EditTranslation.ReadAnswer("[[abc]]\nКод:\n```\nfoo()\n```", codeUnits, ["abc"]);
        var oCode = EditTranslation.TryApplyFirst(pCode, false, codeUnits);
        Assert.NotNull(oCode.Merged);
        Assert.Equal("Код:\n```\nfoo()\n```", oCode.Merged![0].Translation);
    }

    [Fact]
    public void EditTranslation_ReadAnswer_AllowsTranslatedInlineBracketsAndRejectsStandaloneUnknown()
    {
        var u1 = new EditUnit("abc", "The [[Katze]] sat on the mat.", "\n\n", null);
        var u2 = new EditUnit("def", "She saw the [[Katze]] again.", "", "Она снова увидела [[cat]].");

        // B1: translated inline [[cat]] when source contains [[
        var pB1 = EditTranslation.ReadAnswer("[[abc]]\n[[cat]] сидела на коврике.", [u1, u2], ["abc"]);
        var oB1 = EditTranslation.TryApplyFirst(pB1, false, [u1, u2]);
        Assert.Null(oB1.FailureReason);
        Assert.NotNull(oB1.Merged);
        Assert.Equal("[[cat]] сидела на коврике.", oB1.Merged![0].Translation);

        // R4: [[cat]] present in u2.Previous and inline
        var afterFirst = new List<EditDone> { new(u1.Source, u1.Separator, oB1.Merged[0].Translation), new(u2.Source, u2.Separator, u2.Previous!) };
        var pR4 = EditTranslation.ReadAnswer("[[def]]\nОн снова увидел [[cat]].", [u1, u2], []);
        Assert.Empty(pR4.TruncatedByUnknown);
        var oR4 = EditTranslation.TryApplySecond(pR4, false, [u1, u2], afterFirst, new HashSet<string>());
        Assert.Equal("Он снова увидел [[cat]].", oR4.Final![1].Translation);

        // Standalone unknown code line must STILL be flagged as unknown even when source contains [[
        var pStandaloneUnknown = EditTranslation.ReadAnswer("[[abc]]\n[[cat]] сидела.\n\n[[zzz]]\nExtra", [u1, u2], ["abc"]);
        Assert.Contains("zzz", pStandaloneUnknown.Unknown);
        Assert.Null(EditTranslation.TryApplyFirst(pStandaloneUnknown, false, [u1, u2]).Merged);

        // Multiline [[ \n abc \n ]] must not match as a code line
        var pMultiline = EditTranslation.ReadAnswer("[[\nabc\n]]\nПривет.", [u1], ["abc"]);
        Assert.Contains("abc", pMultiline.Missing);
    }

    [Fact]
    public void EditTranslation_ReadAnswer_AcceptsDialogueDashesAndCjkNumberedLists()
    {
        var uDash = new EditUnit("abc", "- Hello, she said.", "\n\n", null);
        var uCjk = new EditUnit("def", "1. First item", "", null);

        Assert.Empty(EditTranslation.ReadAnswer("[[abc]]\n— Привет, сказала она.", [uDash], ["abc"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[abc]]\n– Привет, сказала она.", [uDash], ["abc"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[abc]]\n― こんにちは。", [uDash], ["abc"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[def]]\n1、第一项", [uCjk], ["def"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[def]]\n1．第一项", [uCjk], ["def"]).WrongMarkers);

        // Dropping marker or changing list number must STILL fail
        Assert.Contains("abc", EditTranslation.ReadAnswer("[[abc]]\nПривет, сказала она.", [uDash], ["abc"]).WrongMarkers);
        Assert.Contains("def", EditTranslation.ReadAnswer("[[def]]\n2、第一项", [uCjk], ["def"]).WrongMarkers);
    }

    [Fact]
    public void EditChanges_LongCjkParagraphWithMidEdit_EmitsSpecificDiff()
    {
        var cjkOld = new string('中', 525) + "他" + new string('文', 525);
        var cjkNew = new string('中', 525) + "她" + new string('文', 525);
        var lines = EditChanges.Lines([new EditDone(cjkOld, "", "He")], [new EditUnit("abc", cjkNew, "", null)],
            inContext: true, standing: true, unquoted: true);

        var single = Assert.Single(lines);
        Assert.Contains("\"他\" is now \"她\"", single.Text);
    }

    [Fact]
    public void EditChanges_Words_TokenizesThaiLaoKhmerMyanmarPerCluster()
    {
        // Thai: "สวัสดีครับโลก" vs "สวัสดีค่ะโลก"
        var thaiWords = EditChanges.Words("สวัสดีครับโลก");
        Assert.True(thaiWords.Count > 5, $"Expected per-cluster Thai tokenization, got {thaiWords.Count}");
        var thaiLines = EditChanges.Lines(
            [new EditDone("วันนี้สวัสดีครับเพื่อนทุกคนในห้องนี้", "", "Old")],
            [new EditUnit("aaa", "วันนี้สวัสดีค่ะเพื่อนทุกคนในห้องนี้", "", null)],
            inContext: true, standing: true, unquoted: true);
        Assert.DoesNotContain("new or rewritten", Assert.Single(thaiLines).Text);

        // Lao, Khmer, Myanmar each tokenize into multiple clusters
        Assert.True(EditChanges.Words("ສະບາຍດີໂລກ").Count > 3);
        Assert.True(EditChanges.Words("សួស្តីពិភពលោក").Count > 3);
        Assert.True(EditChanges.Words("မင်္ဂလာပါကမ္ဘာ").Count > 3);
    }

    [Fact]
    public void EditChanges_Match_CapsLargeUnmatchedInputsWithoutOom()
    {
        var oldItems = Enumerable.Range(0, 1_500).Select(i => $"old_{i}").ToList();
        var newItems = Enumerable.Range(0, 1_500).Select(i => $"new_{i}").ToList();
        // Put one equal item in the middle: without the MaxLcsCells cap, DP would match index 750
        oldItems[750] = "MIDDLE_ONLY";
        newItems[750] = "MIDDLE_ONLY";
        // 1500 * 1500 = 2,250,000 > MaxLcsCells (1,000,000) -> DP skipped, returns all-null
        var match = EditChanges.Match(oldItems, newItems);
        Assert.Equal(1_500, match.Length);
        Assert.All(match, m => Assert.Null(m));

        // Common prefix/suffix with small middle still matches all equal items even above 1,500!
        var shared = Enumerable.Range(0, 1_500).Select(i => $"same_{i}").ToList();
        var edited = shared.ToList();
        edited[750] = "changed_750";
        var matchShared = EditChanges.Match(shared, edited);
        Assert.Equal(1_499, matchShared.Count(m => m is not null));
        Assert.Null(matchShared[750]);
    }

    [Fact]
    public void EditChanges_Places_UsesExplicitBasisIndexWhenProvided()
    {
        // Long paragraph moved across two repeated short lines "Да.":
        // count-weighted Match would match ["Да.", "Да."], while char-weighted AlignDocument matches longPara (BasisIndex = 0)
        var longPara = "Long anchor paragraph with many words to outweigh short lines.";
        List<EditDone> basis =
        [
            new(longPara, "\n\n", "T_long"),
            new("Да.", "\n\n", "Yes1."),
            new("Да.", "", "Yes2."),
        ];
        List<EditUnit> units =
        [
            new("aaa", "Да.", "\n\n", null, BasisIndex: null),
            new("bbb", "Да.", "\n\n", null, BasisIndex: null),
            new("ccc", longPara, "", "T_long", BasisIndex: 0),
        ];

        var places = EditChanges.Places(basis, units);

        // With explicit BasisIndex=0, ccc is matched (unchanged) and aaa/bbb + gone Yes1/Yes2 are the changed places
        Assert.DoesNotContain(places, p => p.Now.Any(u => u.Code == "ccc"));
        Assert.Contains(places, p => p.Now.Any(u => u.Code == "aaa"));
        Assert.Contains(places, p => p.Gone.Any(g => g.Source == "Да."));
    }

    [Fact]
    public void EditTranslation_TryCodes_ReturnsNullWhenCodeSpaceExhausted()
    {
        // 4-char checksummed space has 31^3 = 29,791 codes; requesting 29,792 must return null cleanly
        Assert.Null(EditTranslation.TryCodes(29_792, ""));
        Assert.Throws<InvalidOperationException>(() => EditTranslation.Codes(29_792, ""));
    }

    [Fact]
    public void EditTranslation_AlignReadAnswerAndChanges_PropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_ALIGN_READ_SEEDS"), out var wanted) ? wanted : 10_000;
        var vocab = new[]
        {
            "Priya", "Rohan", "she", "he", "a", "the", "Vault", "Keyring", "[[Katze]]",
            "- Hello", "1. Item", "他", "她", "สวัสดี", "مرحبا", "😀", "\u200Bword",
        };

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var nl = rng.Next(4) == 0 ? "\r\n" : "\n";
            var sep = nl + nl;
            var oldCount = rng.Next(3, 9);
            var oldParas = Enumerable.Range(0, oldCount).Select(i =>
                $"{(rng.Next(4) == 0 ? "- " : rng.Next(4) == 0 ? $"{i + 1}. " : "")}{vocab[rng.Next(vocab.Length)]} {vocab[rng.Next(vocab.Length)]} {i}.").ToList();
            var basis = oldParas.Select((s, i) => new EditDone(s, i < oldCount - 1 ? sep : "", "T:" + s.Replace("[[Katze]]", "[[cat]]"))).ToList();

            var newParas = new List<string>(oldParas);
            var editAt = rng.Next(newParas.Count);
            newParas[editAt] = newParas[editAt] + " " + vocab[rng.Next(vocab.Length)];
            if (rng.Next(3) == 0 && newParas.Count > 2)
                newParas.RemoveAt(rng.Next(newParas.Count));
            var newSource = (rng.Next(5) == 0 ? nl : "") + string.Join(sep, newParas) + (rng.Next(5) == 0 ? nl : "");

            var (aligned, nonBlankBasis) = EditTranslation.AlignDocument(newSource, basis, maxChunkChars: 12_000, mustSplit: false);
            Assert.True(newSource == string.Concat(aligned.Select(u => u.Text + u.SeparatorAfter)),
                $"seed {seed}: AlignDocument reconstruction failed");

            var nonBlank = aligned.Where(u => !u.IsBlank).ToList();
            if (nonBlank.Count == 0) continue;
            var codes = EditTranslation.Codes(nonBlank.Count, newSource);
            var units = nonBlank.Select((u, k) => new EditUnit(codes[k], u.Text, k < nonBlank.Count - 1 ? u.SeparatorAfter : "", u.PreviousTranslation, u.BasisIndex)).ToList();
            var required = units.Where(u => u.Previous is null).Select(u => u.Code).ToList();

            // Build B1 answer with occasional outer markdown fence, outer tag, dialogue dash, CJK list, and [[cat]]
            var b1Segs = new List<string>();
            foreach (var u in units.Where(u => u.Previous is null))
            {
                var tr = u.Source.Replace("[[Katze]]", "[[cat]]");
                if (tr.StartsWith("- ", StringComparison.Ordinal))
                    tr = (rng.Next(2) == 0 ? "— " : "- ") + "T:" + tr[2..];
                else if (Regex.IsMatch(tr, @"^\d+\. "))
                    tr = Regex.Replace(tr, @"^(\d+)\. ", rng.Next(2) == 0 ? "$1、T:" : "$1. T:");
                else
                    tr = "T:" + tr;
                b1Segs.Add($"[[{u.Code}]]\n{tr}");
            }
            var rawB1 = b1Segs.Count == 0 ? "NONE" : string.Join("\n\n", b1Segs);
            if (rng.Next(4) == 0) rawB1 = "```\n" + rawB1 + "\n```";
            else if (rng.Next(4) == 0) rawB1 = "<translation-a1b2c3>\n" + rawB1 + "\n</translation-a1b2c3>";

            var parsed = EditTranslation.ReadAnswer(rawB1, units, required);
            var outcome = EditTranslation.TryApplyFirst(parsed, isCut: false, units);
            Assert.True(outcome.Merged is not null, $"seed {seed}: B1 rejected: {outcome.FailureReason}");
            Assert.Empty(parsed.LeakedWrapper);
            Assert.All(outcome.Merged!, d =>
            {
                Assert.DoesNotContain("</translation-a1b2c3>", d.Translation);
                Assert.DoesNotContain("```", d.Translation);
            });

            var lines = EditChanges.Lines(nonBlankBasis, units, inContext: true, standing: true, unquoted: true);
            foreach (var line in lines)
                Assert.False(string.IsNullOrWhiteSpace(line.Text), $"seed {seed}: empty change line");
        }
    }

    [Fact]
    public Task EditFlow_Over20k_Window0FirstRequestFailure_ThrowsRawExceptionNotChunkException() => WithMarks(
        (body, _) =>
        {
            if (IsEditFirstRequest(body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
        },
        async (_, _, history, coordinator) =>
        {
            var v1 = ManyParagraphs(120);
            var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");
            await coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { });

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { }));
            Assert.IsNotType<ChunkTranslationException>(ex);
            Assert.Single(history.Entries);
            Assert.Equal(v1, history.Entries[0].Source);
        });

    [Fact]
    public Task EditFlow_UnfinishedCloudPartMarksRun_EditDoesNotBlindReuseWithoutR4()
    {
        var failSecondChunk = true;
        return WithMarks(
            (body, _) =>
            {
                if (IsEditFirstRequest(body) || IsEditSecondRequest(body))
                    throw new InvalidOperationException("Unfinished basis must not run B1/R4");
                var src = SourceOf(body);
                if (failSecondChunk && src.Contains("Paragraph 65.", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                return Task.FromResult(TextAnswer(Translated(src)));
            },
            async (_, http, _, coordinator) =>
            {
                var v1 = ManyParagraphs(120); // ~24k -> 2 chunks
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await Assert.ThrowsAsync<ChunkTranslationException>(() =>
                    coordinator.TranslateAsync(v1, "en", "de", QualityTier.Standard, _ => { }));
                failSecondChunk = false;
                var beforeV2 = http.Bodies.Count;

                var outcome = await coordinator.TranslateAsync(v2, "en", "de", QualityTier.Standard, _ => { });

                // Must re-translate full v2 (including Paragraph 1) rather than blindly reusing Chunk 0 paragraphs without R4!
                var sentV2 = string.Join("\n", http.Bodies.Skip(beforeV2).Select(SourceOf));
                Assert.Contains("Paragraph 1. Some words", sentV2);
                Assert.Contains("Paragraph 5. Edited words", sentV2);
                Assert.Equal(Translated(v2), outcome.Entry.Output);
            });
    }

    [Fact]
    public void EditTranslation_ReadAnswer_AndPartMarks_AllowEmDashDialogueTranslatedToQuotesAndNbsp()
    {
        // RU->EN: em-dash dialogue translated into English quotation marks must NOT fail WrongMarkers in B1/R4 or PartMarks
        var uRuDialogue = new EditUnit("abc", "— Привет, — сказал он.\n— Как дела?", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[abc]]\n\"Hello,\" he said.\n\"How are you?\"", [uRuDialogue], ["abc"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[abc]]\n— Hello, he said.\n— How are you?", [uRuDialogue], ["abc"]).WrongMarkers);

        // PartMarks.Cut must also keep RU->EN em-dash dialogue translated to quotes
        var marksSource = "— Привет, — сказал он. " + new string('а', 800) + "\n\n— Как дела? " + new string('б', 800);
        var marks = PartMarks.For(marksSource)!;
        var markCodes = Regex.Matches(marks.Text, @"\[\[([a-z0-9]+)\]\]").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, markCodes.Count);
        var cut = marks.Cut($"[[{markCodes[0]}]]\n\"Hello,\" he said. " + new string('a', 800) + $"\n\n[[{markCodes[1]}]]\n\"How are you?\" " + new string('b', 800), isCut: false);
        Assert.Equal(markCodes.Count, cut.Count);

        // Mixed dialogue dash + numbered list: dropping dialogue dash is allowed, dropping numbered list is rejected
        var uMixed = new EditUnit("mxd", "— Привет.\n1. Первый пункт", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[mxd]]\n\"Hello.\"\n1. First item", [uMixed], ["mxd"]).WrongMarkers);
        Assert.Contains("mxd", EditTranslation.ReadAnswer("[[mxd]]\n\"Hello.\"\nFirst item", [uMixed], ["mxd"]).WrongMarkers);

        // Horizontal whitespace (NBSP \u00A0, ideographic space \u3000) and full-width CJK closing paren ）
        var uNbsp = new EditUnit("nbs", "- Hello, she said.", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[nbs]]\n—\u00A0Привет, сказала она.", [uNbsp], ["nbs"]).WrongMarkers);
        var uCjkList = new EditUnit("cjk", "1. First item\n2. Second item", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[cjk]]\n1.\u3000第一項\n2）第二项", [uCjkList], ["cjk"]).WrongMarkers);

        // Plain prose inventing a strict list marker (ASCII dash, bullet, or number) must still fail;
        // typographic dialogue dash (—) is optional on both sides so quoted dialogue -> em-dash dialogue passes
        var uPlain = new EditUnit("pln", "Hello world.", "", null);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n- Привет мир.", [uPlain], ["pln"]).WrongMarkers);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n• Привет мир.", [uPlain], ["pln"]).WrongMarkers);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n1. Привет мир.", [uPlain], ["pln"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[pln]]\n— Привет мир.", [uPlain], ["pln"]).WrongMarkers);
    }

    [Fact]
    public void EditTranslation_ReadAnswer_UnwrapsSingleLineNonceTagAndRejectsLeakedOpeningFence()
    {
        List<EditUnit> units = [new("abc", "Hello world.", "", "Старый.")];
        List<EditDone> afterFirst = [new("Hello world.", "", "Старый.")];

        // Single-line <translation-nonce>NONE</translation-nonce> unwraps to NONE
        var pNone = EditTranslation.ReadAnswer("<translation-a1b2c3>NONE</translation-a1b2c3>", units, []);
        Assert.True(pNone.IsNone);
        var oNone = EditTranslation.TryApplySecond(pNone, false, units, afterFirst, new HashSet<string>());
        Assert.False(oNone.Fallback);

        // Leaked opening fence with language tag (no closing bare ```) must be rejected when source has no fences
        var pOpenFence = EditTranslation.ReadAnswer("[[abc]]\n```markdown\nПривет мир.", units, ["abc"]);
        Assert.Contains("abc", pOpenFence.LeakedWrapper);
        Assert.Null(EditTranslation.TryApplyFirst(pOpenFence, false, units).Merged);
        var oR4OpenFence = EditTranslation.TryApplySecond(pOpenFence, false, units, afterFirst, new HashSet<string>());
        Assert.Equal("Старый.", oR4OpenFence.Final![0].Translation);
    }

    [Fact]
    public void EditChanges_LongCjkSplitParagraph_GroupsBothHalvesWithoutRewritten()
    {
        var firstHalf = new string('中', 550);
        var secondHalf = new string('文', 550);
        var oldPara = firstHalf + "他" + secondHalf;
        var basis = new List<EditDone> { new(oldPara, "", "Old") };
        var units = new List<EditUnit>
        {
            new("aaa", firstHalf + "她", "\n\n", null),
            new("bbb", secondHalf, "", null),
        };

        var lines = EditChanges.Lines(basis, units, inContext: true, standing: true, unquoted: true);

        var single = Assert.Single(lines);
        Assert.Contains("[[aaa]], [[bbb]]", single.Text);
        Assert.Contains("他", single.Text);
        Assert.Contains("她", single.Text);
        Assert.DoesNotContain("new", single.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EditChanges_Standing_PreservesSingleLetterPronounsIAndYa()
    {
        // English 1-letter pronoun "I" -> "She" while paragraph 2 still says "I"
        List<EditDone> enBasis =
        [
            new("I opened the gate at dawn.", "\n\n", "Я открыл ворота на рассвете."),
            new("Later I walked back to the dock.", "", "Позже я вернулся к причалу."),
        ];
        List<EditUnit> enUnits =
        [
            new("aaa", "She opened the gate at dawn.", "\n\n", null),
            new("bbb", "Later I walked back to the dock.", "", enBasis[1].Translation),
        ];
        var enLines = EditChanges.Lines(enBasis, enUnits, inContext: true, standing: true, unquoted: true);
        Assert.Contains(enLines, l => l.StandsIn.Contains("bbb"));

        // Russian 1-letter pronoun "Я" -> "Она" while paragraph 2 still says "я"
        List<EditDone> ruBasis =
        [
            new("Я открыл ворота на рассвете.", "\n\n", "I opened the gate at dawn."),
            new("Позже я вернулся к причалу.", "", "Later I walked back to the dock."),
        ];
        List<EditUnit> ruUnits =
        [
            new("aaa", "Она открыл ворота на рассвете.", "\n\n", null),
            new("bbb", "Позже я вернулся к причалу.", "", ruBasis[1].Translation),
        ];
        var ruLines = EditChanges.Lines(ruBasis, ruUnits, inContext: true, standing: true, unquoted: true);
        Assert.Contains(ruLines, l => l.StandsIn.Contains("bbb"));
    }

    [Fact]
    public void EditTranslation_MarkersMatch_QuotedToEmDashDialogue_CjkDecimals_AndUnicodeDigits()
    {
        // Quoted English dialogue translated to Russian/French/Spanish em-dash dialogue must pass MarkersMatch
        var uEnRu = new EditUnit("dlg", "\"Wait,\" said Anna.\n\"Come back!\"", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[dlg]]\n— Подожди, — сказала Анна.\n— Вернись!", [uEnRu], ["dlg"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[dlg]]\n— Attends, dit Anna.\n— Reviens !", [uEnRu], ["dlg"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[dlg]]\n— Espera, dijo Anna.\n— ¡Vuelve!", [uEnRu], ["dlg"]).WrongMarkers);

        // Plain prose inventing ASCII dash, bullet, or numbered list must STILL fail
        var uPlain = new EditUnit("pln", "Hello world.", "", null);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n- Привет мир.", [uPlain], ["pln"]).WrongMarkers);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n• Привет мир.", [uPlain], ["pln"]).WrongMarkers);
        Assert.Contains("pln", EditTranslation.ReadAnswer("[[pln]]\n1. Привет мир.", [uPlain], ["pln"]).WrongMarkers);

        // ASCII dash -> em-dash still matches; ASCII dash dropped still fails
        var uAsciiDash = new EditUnit("dsh", "- First item", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[dsh]]\n— Первый пункт", [uAsciiDash], ["dsh"]).WrongMarkers);
        Assert.Contains("dsh", EditTranslation.ReadAnswer("[[dsh]]\nПервый пункт", [uAsciiDash], ["dsh"]).WrongMarkers);

        // Mixed numbered list + quoted dialogue translated to numbered list + em-dash dialogue passes,
        // while dropping the numbered list fails
        var uMixed = new EditUnit("mix", "1. Intro\n\"Wait,\" said Anna.", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[mix]]\n1. Введение\n— Подожди, — сказала Анна.", [uMixed], ["mix"]).WrongMarkers);
        Assert.Contains("mix", EditTranslation.ReadAnswer("[[mix]]\nВведение\n— Подожди, — сказала Анна.", [uMixed], ["mix"]).WrongMarkers);

        // CJK decimal numbers and ranges at line start must NOT be parsed as numbered list markers
        var uCjkDecimal = new EditUnit("dec", "3．5キロ歩いた。\n3、4日かかる。\n３、４日で終わる。", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[dec]]\nWalked 3.5 km.\nTakes 3 or 4 days.\nFinishes in 3 to 4 days.", [uCjkDecimal], ["dec"]).WrongMarkers);
        var uEnDecimal = new EditUnit("edc", "Walked 3.5 km.\nTakes 3 or 4 days.", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[edc]]\n3．5キロ歩いた。\n3、4日かかる。", [uEnDecimal], ["edc"]).WrongMarkers);

        // Unicode decimal digits (fullwidth Japanese, Arabic-Indic) canonicalize to ASCII digits
        var uNumList = new EditUnit("num", "1. First item\n2. Second item\n12. Twelfth item", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[num]]\n１．第一項\n２．第二項\n１２．第十二項", [uNumList], ["num"]).WrongMarkers);
        Assert.Empty(EditTranslation.ReadAnswer("[[num]]\n١. العنصر الأول\n٢. العنصر الثاني\n١٢. العنصر الثاني عشر", [uNumList], ["num"]).WrongMarkers);
        // Wrong numbering in fullwidth digits must still fail
        Assert.Contains("num", EditTranslation.ReadAnswer("[[num]]\n２．第一項\n１．第二項\n１２．第十二項", [uNumList], ["num"]).WrongMarkers);
        // Fullwidth paren with year/digits after it is still a real list item
        var uYearList = new EditUnit("yr1", "1. 2026 plan", "", null);
        Assert.Empty(EditTranslation.ReadAnswer("[[yr1]]\n１）2026年の予定", [uYearList], ["yr1"]).WrongMarkers);

        // Edge cases: empty, CRLF, mixed optional + invented required marker, optional dialogue on both sides at different lines
        Assert.True(TextChunker.MarkersMatch("", ""));
        Assert.True(TextChunker.MarkersMatch("1. First\r\n2. Second", "１．第一項\r\n２．第二項"));
        Assert.False(TextChunker.MarkersMatch("Plain prose.", "— Dialogue.\n1. Invented list."));
        Assert.True(TextChunker.MarkersMatch("— Привет.\n1. Пункт\n\"Пока.\"", "\"Hello.\"\n1. Item\n— Bye."));
    }

    [Fact]
    public void EditChanges_KoreanSingleSyllable_SingleLetterIdentifiers_AndNegationWords()
    {
        // 1-syllable Korean Hangul words ("나", "너", "그", "집") are NOT trivial and participate in Standing
        List<EditDone> koBasis =
        [
            new("나 는 그 집 으로 갔다.", "\n\n", "I went to that house."),
            new("나 는 문을 열었다.", "", "I opened the door."),
        ];
        List<EditUnit> koUnits =
        [
            new("aaa", "너 는 그 방 으로 갔다.", "\n\n", null),
            new("bbb", "나 는 문을 열었다.", "", koBasis[1].Translation),
        ];
        var koLines = EditChanges.Lines(koBasis, koUnits, inContext: true, standing: true, unquoted: true);
        Assert.DoesNotContain(koLines, l => l.IsTrivial);
        Assert.Contains(koLines, l => l.StandsIn.Contains("bbb"));

        // Single-letter identifiers ("Vitamin C" -> "Vitamin D", "Model X" -> "Model Y") are NOT trivial
        List<EditDone> idBasis =
        [
            new("Take Vitamin C with Model X daily.", "\n\n", "Принимайте витамин C с моделью X ежедневно."),
            new("Keep Vitamin C away from heat.", "", "Держите витамин C вдали от тепла."),
        ];
        List<EditUnit> idUnits =
        [
            new("aaa", "Take Vitamin D with Model Y daily.", "\n\n", null),
            new("bbb", "Keep Vitamin C away from heat.", "", idBasis[1].Translation),
        ];
        var idLines = EditChanges.Lines(idBasis, idUnits, inContext: true, standing: true, unquoted: true);
        Assert.DoesNotContain(idLines, l => l.IsTrivial);
        Assert.Contains(idLines, l => l.StandsIn.Contains("bbb"));

        // Negation words: excluded from Standing (no noisy StandsIn on "not"/"не"),
        // yet NOT trivial (simultaneous name + negation edit must NOT leave a unit blocked in standingCodes)
        List<EditDone> negBasis =
        [
            new("Tom quietly will agree with the plan.", "\n\n", "Том тихо согласится с планом."),
            new("Tom quietly did not leave the room.", "", "Том тихо не вышел из комнаты."),
        ];
        List<EditUnit> negUnits =
        [
            new("aaa", "Anna quietly will not agree with the plan.", "\n\n", null),
            new("bbb", "Tom quietly did not leave the room.", "", negBasis[1].Translation),
        ];
        var negAfterFirst = negUnits.Select(u => new EditDone(u.Source, u.Separator, u.Previous ?? "Анна тихо не согласится с планом.")).ToList();
        var negReq = EditTranslation.BuildSecond("sys", "source_text-123456", negBasis, negUnits, negAfterFirst, "ru");
        // bbb stands for "Tom" in line 1, but line 2 is a non-trivial negation flip ("not") with empty StandsIn -> bbb must NOT be blocked
        Assert.DoesNotContain("bbb", negReq.StandingCodes);
        Assert.Contains(negReq.ChangeLines, l => l.Text.Contains("not", StringComparison.OrdinalIgnoreCase) && !l.IsTrivial && l.StandsIn.Count == 0);

        // Removing a negation ("did not agree" -> "did agree") must NOT cause noisy StandsIn on another unit containing "not"
        List<EditDone> rmNegBasis =
        [
            new("She did not agree with the decision.", "\n\n", "Она не согласилась с решением."),
            new("He did not complain.", "", "Он не жаловался."),
        ];
        List<EditUnit> rmNegUnits =
        [
            new("aaa", "She did agree with the decision.", "\n\n", null),
            new("bbb", "He did not complain.", "", rmNegBasis[1].Translation),
        ];
        var rmNegLines = EditChanges.Lines(rmNegBasis, rmNegUnits, inContext: true, standing: true, unquoted: true);
        var rmLine = Assert.Single(rmNegLines);
        Assert.False(rmLine.IsTrivial);
        Assert.Empty(rmLine.StandsIn);

        // Russian negation "не" behaves identically; German "nicht" and French "pas" likewise
        List<EditDone> ruNegBasis =
        [
            new("Она не согласилась с решением.", "\n\n", "She did not agree with the decision."),
            new("Он не жаловался.", "", "He did not complain."),
        ];
        List<EditUnit> ruNegUnits =
        [
            new("aaa", "Она согласилась с решением.", "\n\n", null),
            new("bbb", "Он не жаловался.", "", ruNegBasis[1].Translation),
        ];
        var ruNegLines = EditChanges.Lines(ruNegBasis, ruNegUnits, inContext: true, standing: true, unquoted: true);
        var ruNegLine = Assert.Single(ruNegLines);
        Assert.False(ruNegLine.IsTrivial);
        Assert.Empty(ruNegLine.StandsIn);

        // Single-letter function words ("a", "в") remain trivial stop words
        List<EditDone> stopBasis =
        [
            new("Saw a bright lantern on the pier.", "\n\n", "Увидел яркий фонарь на пирсе."),
            new("Carried a heavy bag.", "", "Нёс тяжёлую сумку."),
        ];
        List<EditUnit> stopUnits =
        [
            new("aaa", "Saw the bright lantern on the pier.", "\n\n", null),
            new("bbb", "Carried a heavy bag.", "", stopBasis[1].Translation),
        ];
        var stopLine = Assert.Single(EditChanges.Lines(stopBasis, stopUnits, inContext: true, standing: true, unquoted: true));
        Assert.True(stopLine.IsTrivial);
        Assert.Empty(stopLine.StandsIn);
    }

    [Fact]
    public Task EditFlow_Over20k_FallbackCancelledBeforeNewChunkTokens_DoesNotShadowV1AndKeepsB1Spend()
    {
        var fallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v1 = ManyParagraphs(120);
        var v2 = v1.Replace("Paragraph 60. Some words", "Paragraph 60. Edited words");

        return WithMarks(
            async (body, ct) =>
            {
                if (IsEditFirstRequest(body))
                    return SseAnswer(Delta(EditFirstEchoAnswer(body)) + Stop + UsageLine(100, 50) + Done);
                if (IsEditSecondRequest(body))
                    return SseAnswer(Delta("GARBAGE") + Stop + UsageLine(200, 60) + Done);
                var src = SourceOf(body);
                if (src.Contains("Edited words", StringComparison.Ordinal))
                {
                    fallbackStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return SseAnswer(Delta(Translated(src)) + Stop + UsageLine(10, 5) + Done);
            },
            async (vm, _, history, _) =>
            {
                await Translate(vm, v1);
                var spentAfterV1 = history.TotalSpent;
                Assert.Single(history.Entries);

                vm.InputText = v2;
                var runV2 = vm.TranslateAsync();
                await WithTimeout(fallbackStarted.Task, "v2 fallback chunk start");
                vm.StopCommand.Execute(null);
                await runV2;
                await vm.WhenIdleAsync();

                // No partial v2 entry shadowing v1; B1+R4 spend is preserved in history.Pending / TotalSpent
                Assert.Single(history.Entries);
                Assert.Equal(v1, history.Entries[0].Source);
                var (pendingUsage, _) = history.Pending.TakeForSave();
                Assert.Equal((300, 110), (pendingUsage?.PromptTokens, pendingUsage?.CompletionTokens));
                Assert.True(history.TotalSpent > spentAfterV1);
            });
    }

    [Fact]
    public void TextChunker_MarkersMatch_PropertyTest()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("HAKATA_MARKER_SEEDS"), out var wanted) ? wanted : 10_000;
        (string Line, string? Token, bool Optional)[] templates =
        [
            ("- Required dash", "-", false),
            ("  -\tIndented dash", "-", false),
            ("— Russian dialogue", "-", true),
            ("– En-dash dialogue", "-", true),
            ("―\u00A0Nbsp bar dialogue", "-", true),
            ("• Bullet point", "•", false),
            ("* Star bullet", "*", false),
            ("1. First ASCII", "1.", false),
            ("1) Paren ASCII", "1.", false),
            ("１．第一項", "1.", false),
            ("١. الأول", "1.", false),
            ("۱. مورد اول", "1.", false),
            ("2. Second ASCII", "2.", false),
            ("２）2026年の予定", "2.", false),
            ("12. Twelfth", "12.", false),
            ("１２．第十二項", "12.", false),
            ("١٢. الثاني عشر", "12.", false),
            ("3．5キロ歩いた。", null, false),
            ("３．５キロ歩いた。", null, false),
            ("3、4日かかる。", null, false),
            ("３、４日で終わる。", null, false),
            ("\"Quoted dialogue,\" she said.", null, false),
            ("Plain prose line.", null, false),
            ("", null, false),
        ];

        static bool ReferenceMatch(List<(string Token, bool Optional)> src, List<(string Token, bool Optional)> dst)
        {
            var memo = new int[src.Count + 1, dst.Count + 1]; // 0 = unknown, 1 = false, 2 = true
            bool Solve(int i, int j)
            {
                if (memo[i, j] != 0) return memo[i, j] == 2;
                bool ok;
                if (i == src.Count && j == dst.Count) ok = true;
                else
                {
                    ok = false;
                    if (i < src.Count && src[i].Optional && Solve(i + 1, j)) ok = true;
                    else if (j < dst.Count && dst[j].Optional && Solve(i, j + 1)) ok = true;
                    else if (i < src.Count && j < dst.Count && src[i].Token == dst[j].Token && Solve(i + 1, j + 1)) ok = true;
                }
                memo[i, j] = ok ? 2 : 1;
                return ok;
            }
            return Solve(0, 0);
        }

        for (var seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var nl = rng.Next(3) == 0 ? "\r\n" : "\n";
            var srcLines = new List<string>();
            var dstLines = new List<string>();
            var srcExpected = new List<(string Token, bool Optional)>();
            var dstExpected = new List<(string Token, bool Optional)>();

            var srcCount = rng.Next(0, 9);
            for (var k = 0; k < srcCount; k++)
            {
                var t = templates[rng.Next(templates.Length)];
                srcLines.Add(t.Line);
                if (t.Token is not null) srcExpected.Add((t.Token, t.Optional));
            }

            // Half the time derive dst by mutating src (to exercise near-matches heavily), half independent
            if (rng.Next(2) == 0)
            {
                for (var k = 0; k < srcLines.Count; k++)
                {
                    var op = rng.Next(5);
                    if (op == 0)
                    {
                        var t = templates[rng.Next(templates.Length)];
                        dstLines.Add(t.Line);
                        if (t.Token is not null) dstExpected.Add((t.Token, t.Optional));
                    }
                    else if (op == 1)
                    {
                        // drop line
                    }
                    else
                    {
                        dstLines.Add(srcLines[k]);
                        var idx = Array.FindIndex(templates, x => x.Line == srcLines[k]);
                        if (templates[idx].Token is not null) dstExpected.Add((templates[idx].Token!, templates[idx].Optional));
                        if (op == 2)
                        {
                            var extra = templates[rng.Next(templates.Length)];
                            dstLines.Add(extra.Line);
                            if (extra.Token is not null) dstExpected.Add((extra.Token, extra.Optional));
                        }
                    }
                }
            }
            else
            {
                var dstCount = rng.Next(0, 9);
                for (var k = 0; k < dstCount; k++)
                {
                    var t = templates[rng.Next(templates.Length)];
                    dstLines.Add(t.Line);
                    if (t.Token is not null) dstExpected.Add((t.Token, t.Optional));
                }
            }

            var srcText = string.Join(nl, srcLines);
            var dstText = string.Join(nl, dstLines);
            var expected = ReferenceMatch(srcExpected, dstExpected);
            var actual = TextChunker.MarkersMatch(srcText, dstText);
            Assert.True(expected == actual, $"seed {seed}: expected {expected}, actual {actual}\nSRC:\n{srcText}\nDST:\n{dstText}");
        }
    }

    [Fact]
    public void ReadAnswer_UnwrapsAndRejectsReferenceNonceTags()
    {
        var units = new List<EditUnit> { new("abc", "Hello world.", "", null) };

        // Whole answer wrapped in echoed <reference-nonce>...</reference-nonce> unwraps cleanly
        var wrapped = EditTranslation.ReadAnswer("<reference-a1b2c3>\n[[abc]]\nПривет мир.\n</reference-a1b2c3>", units, ["abc"]);
        var wrappedOutcome = EditTranslation.TryApplyFirst(wrapped, false, units);
        Assert.NotNull(wrappedOutcome.Merged);
        Assert.Equal("Привет мир.", wrappedOutcome.Merged![0].Translation);

        // Stray closing </reference-nonce> inside a segment is rejected via LeakedWrapper
        var leaked = EditTranslation.ReadAnswer("[[abc]]\nПривет мир.\n</reference-a1b2c3>", units, ["abc"]);
        Assert.Contains("abc", leaked.LeakedWrapper);
        var leakedOutcome = EditTranslation.TryApplyFirst(leaked, false, units);
        Assert.Null(leakedOutcome.Merged);
    }
}
