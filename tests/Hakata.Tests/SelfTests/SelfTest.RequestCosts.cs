using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hakata;

/// <summary>What the requests cost: none is sent or paid twice, and everything paid is counted.</summary>
public partial class SelfTest
{
    sealed class CostsHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public readonly List<string> Bodies = [];
        public Task CatalogGate = Task.CompletedTask;
        public int CatalogRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post)
            {
                CatalogRequests++;
                await CatalogGate;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (Bodies) Bodies.Add(body);
            return await answer(body, ct);
        }
    }

    // sends the given text, then waits for the gate or for the cancellation
    sealed class HangingStream(string start) : Stream
    {
        readonly byte[] data = Encoding.UTF8.GetBytes(start);
        int pos;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (pos >= data.Length) { await Task.Delay(Timeout.Infinite, ct); return 0; }
            var n = Math.Min(buffer.Length, data.Length - pos);
            data.AsMemory(pos, n).CopyTo(buffer);
            pos += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static string Delta(string text) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }) + "\n\n";
    static string UsageLine(int p, int c) => $"data: {{\"choices\":[],\"usage\":{{\"prompt_tokens\":{p},\"completion_tokens\":{c}}}}}\n\n";
    const string Stop = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";
    const string Done = "data: [DONE]\n\n";
    static HttpResponseMessage SseAnswer(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
    static HttpResponseMessage HangingSse(string text) => new(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(text)) };
    static HttpResponseMessage JsonAnswer(object? content, string finish, int p, int c) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content }, finish_reason = finish } },
            usage = new { prompt_tokens = p, completion_tokens = c },
        }), Encoding.UTF8, "application/json"),
    };

    static async Task WithCosts(Func<string, CancellationToken, Task<HttpResponseMessage>> answer,
        Func<TranslateViewModel, CostsHandler, History, AppSettings, TranslationCoordinator, Task> body, Action<AppSettings>? setup = null,
        bool? isMidnight = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            provider.SetPrice("dear", 100, 100);
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider] };
            setup?.Invoke(settings);
            using var history = new History(dir);
            var handler = new CostsHandler(answer);
            using var http = new HttpClient(handler);
            var api = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(api, settings, history) { MaxChunkChars = 40, IsMidnight = isMidnight };
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, api, new FakeRecorder(), new FakePlayer());
            await body(vm, handler, history, settings, coordinator);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static async Task UntilTrue(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "the expected state did not come");
    }

    const string LongText = "First sentence of the text here.\n\nSecond sentence of the text here.\n\nThird sentence of the text here.";
    static void Chunked(AppSettings s) => s.ChunkThreshold = 40;

    // the text of the message with this role; the body itself escapes quotes and non-ASCII characters
    static string ContentOf(string body, string role)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == role).GetProperty("content").GetString()!;
    }

    // translates from "auto" and returns the text the language detection request carried between its fence lines
    static async Task<string> DetectionSampleOf(string text)
    {
        var sample = "";
        await WithCosts(
            (body, _) => Task.FromResult(body.Contains("is_mixed")
                ? JsonAnswer("{\"iso\":\"fr\"}", "stop", 10, 5)
                : SseAnswer(Delta("Hallo.") + Stop + Done)),
            async (_, http, _, _, coordinator) =>
            {
                await coordinator.TranslateAsync(text, "auto", "de", QualityTier.Standard, _ => { });
                var fenced = ContentOf(http.Bodies[0], "user");
                sample = fenced[(fenced.IndexOf('\n') + 1)..fenced.LastIndexOf('\n')];
            });
        return sample;
    }

    [Fact]
    public async Task Costs_LanguageDetection_SendsPiecesSpreadOverALongText()
    {
        // the same length on both sides puts the middle marker in the middle of the text
        var filler = string.Concat(Enumerable.Repeat("some words of the text ", 200));

        var sample = await DetectionSampleOf($"START-MARKER {filler}MIDDLE-MARKER{filler} END-MARKER");

        Assert.StartsWith("START-MARKER", sample);
        Assert.Contains("MIDDLE-MARKER", sample);
        Assert.EndsWith("END-MARKER", sample);
        Assert.InRange(sample.Length, 1, 504);
    }

    [Fact]
    public async Task Costs_LanguageDetection_DoesNotCutAnEmojiInHalf()
    {
        // behind the single letter, pieces of this text would both begin and end inside a surrogate pair
        var sample = await DetectionSampleOf("x" + string.Concat(Enumerable.Repeat("\U0001F600", 500)));

        // half a pair reads as the replacement character
        Assert.DoesNotContain(Rune.ReplacementChar, sample.EnumerateRunes());
    }

    [Fact]
    public async Task Costs_LanguageDetection_SendsAShortTextWhole()
    {
        var text = new string('a', 250) + " " + new string('b', 249);

        Assert.Equal(text, await DetectionSampleOf(text));
    }

    [Theory]
    [InlineData(false, 2)] // the detection and the translation
    [InlineData(true, 1)]
    public Task Costs_ALanguageThatHistoryHas_NeedsNoPaidDetection(bool isInHistory, int requests) => WithCosts(
        (body, _) => Task.FromResult(body.Contains("is_mixed")
            ? JsonAnswer("{\"iso\":\"cs\"}", "stop", 10, 5)
            : SseAnswer(Delta("Guten Tag, ich habe eine Frage.") + Stop + Done)),
        async (vm, http, history, _, _) =>
        {
            if (isInHistory)
            {
                history.Add(new HistoryEntry { From = "cs", To = "de", Source = "Ahoj", Output = "Hallo" });
                history.Add(new HistoryEntry { From = "cs", To = "de", Source = "Díky", Output = "Danke" });
            }
            vm.InputText = "Dobrý den, mám dotaz";

            await vm.TranslateAsync();

            Assert.Equal(requests, http.Bodies.Count);
        },
        s => s.SourceLang = "auto");

    [Fact]
    public Task Costs_LatinTranslation_IsNotBilledForATransliterationThatWasNotSent() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo Welt, wie geht es dir?") + Stop + UsageLine(1000, 500) + Done)),
        async (vm, http, history, _, _) =>
        {
            vm.InputText = "Hello world, how are you?";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            Assert.Single(http.Bodies);
            var e = history.Entries[0];
            Assert.Equal("1000/500 estimated=False", $"{e.PromptTokens}/{e.CompletionTokens} estimated={e.UsageEstimated}");
        });

    // answers a romanisation request, and a translation with the given text
    static Func<string, CancellationToken, Task<HttpResponseMessage>> Romanising(string translation) => (body, _) =>
        Task.FromResult(body.Contains("Romanise")
            ? JsonAnswer("{\"romanised\":\"one side\"}", "stop", 10, 5)
            : SseAnswer(Delta(translation) + Stop + Done));

    static string[] AnswerFieldsOf(string body)
    {
        using var request = JsonDocument.Parse(body);
        return [.. request.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema")
            .GetProperty("properties").EnumerateObject().Select(p => p.Name)];
    }

    [Theory]
    [InlineData("en", "ja", "Hello.", "こんにちは。", true, "こんにちは。", "Hello.", "", "one side")]
    [InlineData("ja", "en", "こんにちは。", "Hello.", true, "こんにちは。", "Hello.", "one side", "")]
    [InlineData("ja", "ru", "こんにちは。", "Привет.", false, "Привет.", "こんにちは。", "", "one side")]
    public Task Costs_Transliteration_SendsOnlyTheSideThatIsNeeded(string from, string to, string text, string translation,
        bool onSource, string sent, string kept, string sourceLine, string targetLine) => WithCosts(
        Romanising(translation),
        async (vm, http, _, _, _) =>
        {
            vm.InputText = text;
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            Assert.Equal(2, http.Bodies.Count);
            var user = ContentOf(http.Bodies[1], "user");
            Assert.Contains(sent, user);
            Assert.DoesNotContain(kept, user);
            Assert.Equal(["romanised"], AnswerFieldsOf(http.Bodies[1]));
            Assert.Equal((sourceLine, targetLine), (vm.TranslitSource, vm.TranslitTarget));
        }, s => { s.SourceLang = from; s.TargetLang = to; s.TransliterationOnSource = onSource; });

    static HttpResponseMessage Romanised(string text, int p, int c) =>
        JsonAnswer(JsonSerializer.Serialize(new { romanised = text }), "stop", p, c);

    static HttpResponseMessage RussianTranslation() => SseAnswer(Delta("Привет.") + Stop + UsageLine(1000, 500) + Done);

    // every side has its own answer and price, so that swapped sides and a lost request show
    static Task<HttpResponseMessage> RomanisingBothSides(string body, CancellationToken ct) => Task.FromResult(
        !body.Contains("Romanise") ? RussianTranslation()
        : ContentOf(body, "user").Contains("こんにちは") ? Romanised("konnichiwa", 10, 5)
        : Romanised("privet", 20, 7));

    static void JapaneseToRussian(AppSettings s) { s.SourceLang = "ja"; s.TargetLang = "ru"; }

    [Fact]
    public Task Costs_Transliteration_AsksForEachSideOnItsOwn() => WithCosts(
        RomanisingBothSides,
        async (vm, http, _, _, _) =>
        {
            vm.InputText = "こんにちは。";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            Assert.Equal(3, http.Bodies.Count);
            var source = ContentOf(http.Bodies[1], "user");
            var translation = ContentOf(http.Bodies[2], "user");
            Assert.Contains("こんにちは。", source);
            Assert.DoesNotContain("Привет.", source);
            Assert.Contains("Привет.", translation);
            Assert.DoesNotContain("こんにちは。", translation);
            Assert.Equal(["romanised"], AnswerFieldsOf(http.Bodies[1]));
            Assert.Equal(["romanised"], AnswerFieldsOf(http.Bodies[2]));
            Assert.Equal(("konnichiwa", "privet"), (vm.TranslitSource, vm.TranslitTarget));
        }, JapaneseToRussian);

    [Fact]
    public Task Costs_BothRomanisations_AreBilled() => WithCosts(
        RomanisingBothSides,
        async (vm, _, history, _, _) =>
        {
            vm.InputText = "こんにちは。";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            var e = history.Entries[0];
            Assert.Equal((1030, 512), (e.PromptTokens, e.CompletionTokens));
        }, JapaneseToRussian);

    [Fact]
    public Task Costs_RomanisationRepeatedInAnotherFormat_IsBilledOnce()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent switch
            {
                1 => RussianTranslation(),
                2 => JsonAnswer("", "stop", 100, 50), // the blank answer is paid and asked for again
                3 => Romanised("konnichiwa", 10, 5),
                _ => Romanised("privet", 20, 7),
            }),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = "こんにちは。";
                await vm.TranslateAsync();
                await vm.WhenIdleAsync();

                Assert.Equal(4, http.Bodies.Count);
                var e = history.Entries[0];
                Assert.Equal((1130, 562), (e.PromptTokens, e.CompletionTokens));
            }, JapaneseToRussian);
    }

    [Fact]
    public Task Costs_FirstRomanisation_IsBilledWhenTheSecondFails()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent switch
            {
                1 => RussianTranslation(),
                2 => Romanised("konnichiwa", 10, 5),
                _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            }),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = "こんにちは。";
                await vm.TranslateAsync();
                await vm.WhenIdleAsync();

                Assert.Equal(3, http.Bodies.Count);
                var e = history.Entries[0];
                Assert.Equal((1010, 505), (e.PromptTokens, e.CompletionTokens));
                // the source line is paid for, so it is shown and kept
                Assert.Equal(("konnichiwa", ""), (vm.TranslitSource, vm.TranslitTarget));
                Assert.Equal(("konnichiwa", ""), (e.TranslitSource, e.TranslitTarget));
            }, JapaneseToRussian);
    }

    // the source side of こんにちは。 is answered, the request for its translation hangs until it is cancelled
    static async Task<HttpResponseMessage> HangingSecondRomanisation(string body, CancellationToken ct, TaskCompletionSource sent)
    {
        if (!body.Contains("Romanise") || !ContentOf(body, "user").Contains("Привет.")) return await RomanisingBothSides(body, ct);
        sent.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("the request was not cancelled");
    }

    [Fact]
    public Task Costs_FirstRomanisation_IsKeptWhenTheSecondIsStopped()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithCosts((body, ct) => HangingSecondRomanisation(body, ct, sent),
            async (vm, _, history, _, _) =>
            {
                vm.InputText = "こんにちは。";
                await vm.TranslateAsync();
                await WithTimeout(sent.Task, "the second romanisation");
                vm.StopCommand.Execute(null);
                await vm.WhenIdleAsync();

                var e = history.Entries[0];
                Assert.Equal((1010, 505), (e.PromptTokens, e.CompletionTokens));
                Assert.Equal(("konnichiwa", ""), (e.TranslitSource, e.TranslitTarget));
                Assert.Equal(("konnichiwa", ""), (vm.TranslitSource, vm.TranslitTarget));
            }, JapaneseToRussian);
    }

    [Fact]
    public Task Costs_FirstRomanisation_StaysOnItsEntryWhenANewTranslationStarts()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // the new text gets no romanisation, so whatever the panes show afterwards came from the old run
        return WithCosts((body, ct) => body.Contains("Romanise") && ContentOf(body, "user").Contains("さようなら")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))
                : HangingSecondRomanisation(body, ct, sent),
            async (vm, _, history, _, _) =>
            {
                vm.InputText = "こんにちは。";
                await vm.TranslateAsync();
                await WithTimeout(sent.Task, "the second romanisation");
                vm.InputText = "さようなら。";
                await vm.TranslateAsync();
                await vm.WhenIdleAsync();

                var old = history.Entries.Single(e => e.Source == "こんにちは。");
                Assert.Equal(("konnichiwa", ""), (old.TranslitSource, old.TranslitTarget));
                Assert.Equal(("", ""), (vm.TranslitSource, vm.TranslitTarget));
            }, JapaneseToRussian);
    }

    // the Basic tier, which romanises, has its own host, model and price; the translation runs on "cheap"
    static void JapaneseToRussianWithOwnBasicRoute(AppSettings s)
    {
        JapaneseToRussian(s);
        var basic = new ProviderConfig { Name = "basic", BaseUrl = "https://basic.example.com/v1", ApiKey = "k", Model = "dear" };
        basic.SetPrice("dear", 100, 100);
        s.Providers.Add(basic);
        s.BasicProvider = "basic";
        s.StandardProvider = "p";
    }

    static string ModelOf(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("model").GetString()!;
    }

    [Fact]
    public Task Costs_SecondRomanisationFailingOnBasic_DoesNotSendTheFirstAgain() => WithCosts(
        (body, ct) => ModelOf(body) == "dear" && ContentOf(body, "user").Contains("Привет.")
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
            : RomanisingBothSides(body, ct),
        async (vm, http, history, _, _) =>
        {
            vm.InputText = "こんにちは。";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            Assert.Equal(["cheap", "dear", "dear", "cheap"], http.Bodies.Select(ModelOf));
            Assert.Contains("こんにちは。", ContentOf(http.Bodies[1], "user"));
            Assert.Contains("Привет.", ContentOf(http.Bodies[2], "user"));
            Assert.Contains("Привет.", ContentOf(http.Bodies[3], "user"));
            Assert.Equal(("konnichiwa", "privet"), (vm.TranslitSource, vm.TranslitTarget));
            var e = history.Entries[0];
            Assert.Equal((1030, 512), (e.PromptTokens, e.CompletionTokens));
            // translation 1500 tokens at 1, source 15 at 100, its translation 27 at 1, per million
            Assert.Equal(0.003027, e.Cost, 9);
        }, JapaneseToRussianWithOwnBasicRoute);

    [Fact]
    public Task Costs_AfterTheBasicRouteFailed_TheOtherRomanisationSkipsIt() => WithCosts(
        (body, ct) => ModelOf(body) == "dear"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))
            : RomanisingBothSides(body, ct),
        async (vm, http, _, _, _) =>
        {
            vm.InputText = "こんにちは。";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            Assert.Equal(["cheap", "dear", "cheap", "cheap"], http.Bodies.Select(ModelOf));
            Assert.Equal(("konnichiwa", "privet"), (vm.TranslitSource, vm.TranslitTarget));
        }, JapaneseToRussianWithOwnBasicRoute);

    [Fact]
    public Task Costs_BasicRouteChangedBetweenTheRomanisations_BillsTheOneThatAnswered()
    {
        AppSettings? live = null;
        return WithCosts((body, ct) =>
            {
                if (ModelOf(body) == "dear") live!.BasicProvider = "p"; // saved in Settings while the source is in flight
                return RomanisingBothSides(body, ct);
            },
            async (vm, http, history, _, _) =>
            {
                vm.InputText = "こんにちは。";
                await vm.TranslateAsync();
                await vm.WhenIdleAsync();

                Assert.Equal(["cheap", "dear", "cheap"], http.Bodies.Select(ModelOf));
                // translation 1500 tokens at 1, source 15 at 100, its translation 27 at 1, per million
                Assert.Equal(0.003027, history.Entries[0].Cost, 9);
            }, s => { JapaneseToRussianWithOwnBasicRoute(s); live = s; });
    }

    // switching the interface language updates the controls left by other tests, which only their thread may do
    [AvaloniaTheory]
    [InlineData(false, 1)] // the translation alone
    [InlineData(true, 2)]
    public async Task Costs_TextInTheInterfaceLanguage_IsRomanisedOnlyOnRequest(bool onUiLanguage, int requests)
    {
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("ru");
            await WithCosts(
                Romanising("Привет."),
                async (vm, http, _, _, _) =>
                {
                    vm.InputText = "Hello.";
                    await vm.TranslateAsync();
                    await vm.WhenIdleAsync();

                    Assert.Equal(requests, http.Bodies.Count);
                }, s => { s.TargetLang = "ru"; s.TransliterationOnUiLanguage = onUiLanguage; });
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    }

    [Fact]
    public Task Costs_QuickTranslate_DoesNotSendTheSourceForTransliteration() => WithCosts(
        Romanising("Привет."),
        async (_, http, history, settings, coordinator) =>
        {
            using var quick = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
            quick.SourceText = "こんにちは。";
            Assert.True(await quick.TranslateAsync(), quick.Status);
            await coordinator.UntilIdleAsync();

            var romanisation = Assert.Single(http.Bodies, body => body.Contains("Romanise"));
            Assert.DoesNotContain("こんにちは。", ContentOf(romanisation, "user"));
            Assert.Equal(["romanised"], AnswerFieldsOf(romanisation));
            Assert.Equal("one side", quick.TranslitTarget);
        }, s => s.QuickTranslateTargetLang = "ru");

    [Fact]
    public Task Costs_AnswerCutByTheTokenLimit_IsNotPaidThreeTimes() => WithCosts(
        (_, _) => Task.FromResult(JsonAnswer("", "length", 1000, 4000)),
        async (vm, http, history, _, _) =>
        {
            var entry = new HistoryEntry { From = "en", To = "de", Source = "Hello.", Output = "Hallo.", OriginalOutput = "Hallo." };
            history.Add(entry);
            vm.History.SelectedEntry = entry;
            await vm.AlternativesAsync();
            Assert.Equal("requests=1 completion=4000", $"requests={http.Bodies.Count} completion={entry.CompletionTokens}");
        });

    [Fact]
    public Task Costs_PickingAnotherModel_DoesNotRepriceTheFinishedTranslation() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + UsageLine(1000, 500) + Done)),
        async (vm, _, history, settings, _) =>
        {
            vm.InputText = "Hello.";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            var before = vm.Usage.UsageLabel;
            var row = history.Entries[0].CostLabel;
            vm.PickModel(new ModelChoice("p", "dear", "dear", false));
            Assert.Equal($"{before} | {row}", $"{vm.Usage.UsageLabel} | {history.Entries[0].CostLabel}");

            vm.Usage.InputPrice = 200m; // the price of the model chosen now
            Assert.Equal(before, vm.Usage.UsageLabel);
            vm.PickModel(new ModelChoice("p", "cheap", "cheap", false));
            vm.Usage.InputPrice = 2m;
            Assert.Contains("0.0025", vm.Usage.UsageLabel);
        }, s => s.Transliteration = false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Costs_PaidChunksOfACancelledTranslation_AreCounted(bool isNew)
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3
                ? HangingSse(Delta("Dritter"))
                : SseAnswer(Delta("Satz. ") + Stop + UsageLine(10_000, 5_000) + Done)),
            async (vm, _, history, _, coordinator) =>
            {
                vm.InputText = LongText;
                var run = vm.TranslateAsync();
                await UntilTrue(() => sent == 3);
                if (isNew) vm.ClearInputCommand.Execute(null);
                else vm.StopCommand.Execute(null);
                await run;
                await vm.WhenIdleAsync();
                coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false)); // the next entry takes what is pending
                var prompt = history.Entries.Sum(e => e.PromptTokens);
                Assert.True(prompt >= 20_000, $"two finished chunks cost 20000 prompt tokens, counted {prompt}");
                Assert.Equal(isNew ? 1 : 2, history.Entries.Count);
                Assert.True(isNew || history.Entries[1].PromptTokens >= 20_000);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_RetryAfterAFailedChunk_DoesNotPayForTheFinishedChunksAgain()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : SseAnswer(Delta("Satz. ") + Stop + UsageLine(10_000, 5_000) + Done)),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                Assert.True(vm.CanRetry);
                Assert.Equal(3, http.Bodies.Count);
                await vm.TranslateAsync(); // what the Retry button runs
                Assert.Equal(4, http.Bodies.Count);
                Assert.False(vm.IsError);
                Assert.Equal("Satz.|Satz.|Satz.", string.Join("|", vm.OutputText.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries)));
                var entry = Assert.Single(history.Entries); // the unfinished one is replaced
                Assert.Equal((30_000, 15_000), (entry.PromptTokens, entry.CompletionTokens));
                Assert.Equal(0.045, entry.Cost, 9);
                Assert.Equal(0.045, history.TotalSpent, 9);

                await vm.TranslateAsync(); // a finished translation starts over
                Assert.Equal(7, http.Bodies.Count);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_PartialTextOfAFailedChunk_IsKeptInTheHistory()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : SseAnswer(Delta("Satz. ") + Stop + UsageLine(10_000, 5_000) + Done)),
            async (vm, _, history, _, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                Assert.Contains("Satz", vm.OutputText);
                var partial = Assert.Single(history.Entries);
                Assert.Same(partial, vm.History.Current);
                Assert.Equal(vm.OutputText, partial.Output);
                Assert.Equal(20_000, partial.PromptTokens);

                partial.Favorite = true;
                await vm.TranslateAsync();
                Assert.Equal(2, history.Entries.Count); // the user has kept it
                Assert.Equal(0.045, history.TotalSpent, 9);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Theory]
    [InlineData("stop", "Onboarding_Sample_EmptyResponse")]
    [InlineData("length", "Errors_ProviderCutBeforeText")] // e.g. a reasoning model that spent the whole limit on thinking
    public Task EmptyAnswer_IsAFailedTranslation(string finish, string reasonKey) => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Stop.Replace("stop", finish) + UsageLine(1000, 1) + Done)),
        async (vm, http, history, _, coordinator) =>
        {
            vm.InputText = "Hello.";
            await vm.TranslateAsync();
            Assert.True(vm.IsError);
            Assert.True(vm.CanRetry);
            Assert.Contains(Loc.T(reasonKey), vm.Status);
            Assert.Single(http.Bodies);
            Assert.Empty(history.Entries);
            var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
            Assert.Equal((1000, 1), (next.PromptTokens, next.CompletionTokens));
        }, s => s.Transliteration = false);

    [Fact]
    public Task EmptyAnswerToOnePart_StopsTheLongTranslation_AndRetryGoesOn()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 2
                ? SseAnswer(Stop + UsageLine(10_000, 1) + Done)
                : SseAnswer(Delta("Satz. ") + Stop + UsageLine(10_000, 5_000) + Done)),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                Assert.True(vm.IsError);
                Assert.True(vm.CanRetry);
                Assert.Contains("2/3", vm.Status);
                Assert.Equal("Satz.", vm.OutputText.Trim());
                Assert.Equal(2, http.Bodies.Count);

                await vm.TranslateAsync(); // what the Retry button runs
                Assert.Equal(4, http.Bodies.Count);
                Assert.False(vm.IsError);
                Assert.Equal("Satz.|Satz.|Satz.", string.Join("|", vm.OutputText.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries)));
                Assert.Single(history.Entries);
                Assert.Equal(0.055001, history.TotalSpent, 9); // the empty answer is paid too
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    const string LongParagraph = "The licenses for most software and other practical works are designed to take away your freedom to share and change the works. " +
        "By contrast, our General Public Licenses are intended to guarantee your freedom to share and change all versions of a program. " +
        "When we speak of free software, we are referring to freedom, not price, and this is what our licenses are designed to protect.";

    [Theory]
    [InlineData("你好。", true)]
    [InlineData("大多数软件和其他实用作品的许可证旨在剥夺您分享和修改作品的自由。相比之下，我们的通用公共许可证旨在保证您分享和修改程序所有版本的自由。" +
        "当我们谈论自由软件时，我们指的是自由，而不是价格，这正是我们的许可证所要保护的。", false)]
    [InlineData("Die Lizenzen für die meisten Programme sollen Ihnen die Freiheit nehmen.", true)]
    public void TooShortTranslation_IsRecognizedInAnyScript(string translation, bool isTooShort)
    {
        Assert.Equal(isTooShort, TextRules.IsTooShort(LongParagraph, translation));
        Assert.False(TextRules.IsTooShort("Hello, my dear friend!", "Hi"), "a short text is not judged");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TooShortTranslation_IsNamedInTheStatus(bool isMasked) => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Die Lizenzen.") + Stop + UsageLine(1000, 5) + Done)),
        async (vm, _, history, settings, coordinator) =>
        {
            var text = isMasked ? LongParagraph + " sk-1234567890abcdef1234567890abcdef" : LongParagraph;
            vm.InputText = text;
            await (isMasked ? vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null) : vm.TranslateAsync());
            Assert.Contains("much shorter than the source", vm.Status);
            Assert.False(vm.IsError);

            using var quick = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history) { AutoRetranslateDelayMs = 0 };
            quick.SourceText = text;
            await (isMasked ? quick.MaskAndTranslateCommand.ExecuteAsync(null) : quick.TranslateAsync());
            Assert.Contains("Possibly incomplete", quick.Status);

            quick.ContextText = LongParagraph;
            await quick.TranslateContextAsync();
            Assert.Contains("Possibly incomplete", quick.ContextTranslationError);
        }, s => s.Transliteration = false);

    [Fact]
    public Task TooShortPartOfALongTranslation_IsNamedInTheStatus()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(SseAnswer(Delta(++sent == 2 ? "Die Lizenzen." : LongParagraph) + Stop + UsageLine(1000, 500) + Done)),
            async (vm, _, _, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 500;
                vm.InputText = $"{LongParagraph}\n\n{LongParagraph}\n\n{LongParagraph}";
                await vm.TranslateAsync();
                Assert.Equal(3, sent);
                Assert.Contains("much shorter than the source", vm.Status);

                await vm.TranslateAsync(); // every part is whole this time
                Assert.Equal(6, sent);
                Assert.DoesNotContain("much shorter than the source", vm.Status);
            }, s => { s.Transliteration = false; s.ChunkThreshold = 500; });
    }

    [Fact]
    public Task Costs_DroppedStreamBeforeAContinuation_IsCounted()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 1
                ? SseAnswer(Delta(new string('a', 4000)))   // the connection ends without finish_reason, usage and [DONE]
                : SseAnswer(Delta(" Ende.") + Stop + UsageLine(1000, 2) + Done)),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = "Hello.";
                await vm.TranslateAsync();
                Assert.Equal(2, http.Bodies.Count);
                Assert.True(history.Entries[0].CompletionTokens >= 1000, $"about 1000 tokens came in the first answer, counted {history.Entries[0].CompletionTokens}");
            }, s => s.Transliteration = false);
    }

    [Fact]
    public Task Costs_StreamThatFailsMidway_IsCounted() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta(new string('a', 4000)) + UsageLine(1000, 1000) + "data: {\"error\":{\"message\":\"overloaded\"}}\n\n")),
        async (vm, _, history, _, coordinator) =>
        {
            vm.InputText = "Hello.";
            await vm.TranslateAsync();
            Assert.True(vm.IsError);
            var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
            Assert.Equal(1000, next.PromptTokens);
        }, s => s.Transliteration = false);

    [Fact]
    public Task Costs_AnswerWithoutContent_IsCounted() => WithCosts(
        (_, _) => Task.FromResult(JsonAnswer(null, "length", 1000, 4000)),
        async (vm, http, history, _, coordinator) =>
        {
            var entry = new HistoryEntry { From = "en", To = "de", Source = "Hello.", Output = "Hallo.", OriginalOutput = "Hallo." };
            history.Add(entry);
            vm.History.SelectedEntry = entry;
            await vm.AlternativesAsync();
            var next = coordinator.Commit("x", "y", "en", "de", new TokenUsage(0, 0, false));
            Assert.Equal("requests=1 completion=4000", $"requests={http.Bodies.Count} completion={entry.CompletionTokens + next.CompletionTokens}");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Costs_WordLookupDuringTheAutoScan_DoesNotThrowThePaidScanAway(bool leavesAndReturns)
    {
        const string scanned = "{\"insights\":[{\"word\":\"Hello\",\"current\":\"Hallo\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Tag\",\"explanation\":\"e\"}]}," +
            "{\"word\":\"world\",\"current\":\"Welt\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Erde\",\"explanation\":\"e\"}]}]}";
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var scanCancelled = false;
        var jsonSent = 0;
        const string insight = "{\"insights\":[{\"word\":\"Hello\",\"current\":\"Hallo\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Servus\",\"explanation\":\"e\"}]}]}";
        return WithCosts(async (body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return SseAnswer(Delta("Hallo Welt.") + Stop + UsageLine(10, 5) + Done);
            if (++jsonSent > 1) return JsonAnswer(insight, "stop", 10, 5);
            try { return await scan.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { scanCancelled = true; throw; }
        }, async (vm, _, history, _, _) =>
        {
            vm.InputText = "Hello world.";
            await vm.TranslateAsync();
            await UntilTrue(() => jsonSent == 1);
            await vm.InsightsForPhraseAsync("Hallo", fromOutput: true);
            Assert.Equal("Servus", vm.PopoverInsight!.Alternatives[0].Text);
            Assert.False(scanCancelled, "the scan was sent and is dropped");

            if (leavesAndReturns)
            {
                vm.ClearInputCommand.Execute(null);
                vm.History.SelectedEntry = history.Entries[0];
            }
            scan.SetResult(JsonAnswer(scanned, "stop", 10, 5));
            await vm.WhenIdleAsync();
            Assert.Equal(["Hello", "world"], vm.Insights.Select(i => i.Word).Order());
            Assert.Equal(["Hello", "world"], history.Entries[0].Insights.Select(i => i.Word).Order());
            Assert.Contains(vm.Insights.Single(i => i.Word == "Hello").Alternatives, a => a.Text == "Servus");

            await vm.InsightsAsync(); // the button shows or hides the scan without another request
            Assert.Equal(2, jsonSent);
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    [Fact]
    public Task Costs_EstimateOfATranslation_CoversTheInstructionsThatWereSent() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + Done)),
        async (vm, http, history, _, _) =>
        {
            vm.InputText = "Hello.";
            await vm.TranslateAsync();
            using var doc = JsonDocument.Parse(http.Bodies[0]);
            var chars = doc.RootElement.GetProperty("messages").EnumerateArray().Sum(m => m.GetProperty("content").GetString()!.Length);
            Assert.True(history.Entries[0].PromptTokens >= chars / 4 - 2, $"sent about {chars / 4} tokens, counted {history.Entries[0].PromptTokens}");
        }, s => s.Transliteration = false);

    [Fact]
    public async Task Costs_SoundStoppedWhileThePriceIsLookedUp_IsCounted()
    {
        using var cts = new CancellationTokenSource();
        var settings = new AppSettings
        {
            PersistenceDisabled = true, SoundModel = "m",
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
        };
        using var http = new HttpClient(new PriceLookupHandler(cts));
        var (audio, _, cost) = await new OpenAiCompatibleProvider(http, settings).SpeakAsync(new string('a', 1000), cts.Token);
        Assert.NotEmpty(audio);
        Assert.True(cost > 0, $"the audio was rendered and paid, counted {cost}");
    }

    sealed class PriceLookupHandler(CancellationTokenSource cts) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                var audio = new ByteArrayContent([1, 2, 3]);
                audio.Headers.ContentType = new("audio/mpeg");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = audio };
            }
            cts.CancelAfter(50);
            await Task.Delay(300, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[{\"id\":\"m\",\"pricing\":{\"price_per_m_chars\":15}}]}") };
        }
    }

    [Fact]
    public Task Costs_DeletingAnEntry_KeepsTheSpentAmount() => WithCosts(
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
        (vm, _, history, _, _) =>
        {
            history.Add(new HistoryEntry { Source = "a", Output = "b", Cost = 0.5 });
            vm.History.Refresh();
            var before = vm.History.SpendLabel;
            history.Remove([history.Entries[0]]);
            vm.History.Refresh();
            Assert.Equal(before, vm.History.SpendLabel);
            return Task.CompletedTask;
        });

    [Fact]
    public void Costs_OnePartWithoutAReportedPrice_IsCountedByTheTokens()
    {
        var sum = new TokenUsage(0, 0, false, ReportedCost: 0.01).Add(new TokenUsage(1_000_000, 0, false));
        Assert.Equal(1.01, Pricing.Cost(sum, 1, 1)!.Value, 6);
    }

    [Theory]
    [InlineData("lemon", "I like lemon tea.", true)]
    [InlineData("API Key", "Paste the api key here.", true)]
    [InlineData("C++", "He writes C++ daily.", true)]
    [InlineData("рекомендация", "Я дал ему рекомендацию.", true)]
    [InlineData("東京", "私は東京に住んでいます。", true)]
    [InlineData("счёт", "Оплатите счет.", true)]
    [InlineData("ёлка", "Купили елку.", true)]
    [InlineData("AI模型", "这个 AI 模型很好", true)]
    [InlineData("AI 模型", "这个AI模型很好", true)]
    [InlineData("東京都", "東京\n都", true)]
    [InlineData("Haus", "Zwei Häuser.", true)]
    [InlineData("email", "Send an e-mail.", true)]
    [InlineData("e-mail", "Send an email.", true)]
    [InlineData("état", "L'e\u0301tat civil.", true)] // the text is decomposed (NFD)
    [InlineData("iphone", "This is myIPhone.", true)]
    [InlineData("ως", "ΩΣ ΤΩΡΑ", true)]
    [InlineData("banana", "I like green tea.", false)]
    public Task Costs_GlossaryRule_IsSentOnlyWithItsTerm(string term, string text, bool isSent) => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + Done)),
        async (_, http, _, settings, coordinator) =>
        {
            settings.Options.Glossary =
            [
                new GlossaryEntry { Source = term, Target = "Ziel" },
                new GlossaryEntry { Source = "zebra", Target = "Zebra" },
            ];
            await coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, _ => { });
            var system = ContentOf(http.Bodies[0], "system");
            Assert.Equal(isSent, system.Contains($"translate \"{term}\" as \"Ziel\""));
            Assert.Equal(isSent, system.Contains("Glossary"));
            Assert.DoesNotContain("zebra", system);
        });

    // A rule is left out only when the term is proven not to be in the text. go, gehen, machen, сон, мыть and Ада are not in
    // the dictionaries: their rows guard against treating them as known.
    [Theory]
    [InlineData("en", "go", "He went home.", true)]
    [InlineData("en_us", "go", "He went home.", true)]
    [InlineData("ru", "человек", "Пришли люди.", true)]
    [InlineData("ru", "сон", "Он не помнит сна.", true)] // Wikidata has another "сон" (соны)
    [InlineData("ru", "мыть", "Он моет посуду.", true)]
    [InlineData("ru", "день", "С того дня.", true)]
    [InlineData("en", "mouse", "Two mice ran.", true)]
    [InlineData("ru", "Ада", "Он написал Аде.", true)]
    [InlineData("de", "gehen", "Er ging nach Hause.", true)]
    [InlineData("de", "machen", "Das hat er gemacht.", true)]
    [InlineData("fr", "aller", "Il va au marché.", true)]
    [InlineData("en", "banana", "I like green tea.", false)]
    [InlineData("en_us", "banana", "I like green tea.", false)]
    [InlineData("nb", "sitron", "Jeg liker grønn te.", false)]
    [InlineData("no", "sitron", "Jeg liker grønn te.", false)]
    [InlineData("en", "flurbix", "I like green tea.", true)] // not in the dictionary
    [InlineData("en", "green banana", "I like green tea.", false)]
    [InlineData("en", "flurbix tea", "I like green tea.", true)]
    [InlineData("sw", "banana", "I like green tea.", true)] // no dictionary of this language
    [InlineData("auto", "banana", "I like green tea.", true)]
    [InlineData("zh_cn", "东京", "我住在东京。", true)]
    [InlineData("zh_cn", "东京", "我住在北京。", false)]
    [InlineData("ja", "東京", "私は大阪に住んでいます。", false)]
    [InlineData("ja", "食べる", "昨日寿司を食べた。", true)]
    [InlineData("ja", "する", "昨日寿司を食べた。", true)] // nothing but hiragana
    [InlineData("ja", "サーバー", "サーバを再起動した。", true)]
    // full-width and half-width letters, ligatures and letters that Unicode does not decompose
    [InlineData("ja", "AI", "最新のＡＩ技術を使う。", true)]
    [InlineData("ja", "サーバー", "ｻｰﾊﾞｰを再起動した。", true)]
    [InlineData("en", "file", "Open the ﬁle now.", true)]
    [InlineData("fr", "cœur", "Une maladie du coeur.", true)]
    [InlineData("de", "Straße", "HAUPTSTRASSE 5", true)]
    // function words prove nothing
    [InlineData("en", "the Client", "A Client may cancel.", true)]
    [InlineData("da", "at købe", "Jeg købte bogen.", true)]
    [InlineData("de", "Forschung und Entwicklung", "Forschung & Entwicklung", true)]
    // texts without umlauts
    [InlineData("de", "Prüfung", "PRUEFUNG BESTANDEN", true)]
    [InlineData("de", "Überweisung", "Ihre Ueberweisung ist da.", true)]
    [InlineData("de", "Einstellung", "Die Kameraeinstellung prüfen.", true)]
    [InlineData("no", "bønne", "En boenne.", true)]
    [InlineData("da", "ærlig", "Vær aerlig.", true)]
    // foreign words inflect in every language; Vietnamese writes i or y
    [InlineData("zh", "policy", "请更新这些 policies", true)]
    [InlineData("ja", "mouse", "mice の実験", true)]
    [InlineData("th", "mouse", "พบ mice", true)]
    [InlineData("vi", "bác sĩ", "Tôi gặp bác sỹ hôm nay.", true)]
    [InlineData("vi", "kỹ thuật", "Phòng kĩ thuật.", true)]
    [InlineData("vi", "bác sĩ", "Tôi gặp y tá hôm nay.", false)]
    public void Costs_GlossaryRule_IsLeftOutOnlyWhenTheTermIsProvenAbsent(string from, string term, string text, bool isSent)
    {
        var options = new TranslationOptions { Glossary = [new GlossaryEntry { Source = term, Target = "Ziel" }] };
        var system = Prompts.TranslateSystem(from, "es", options, QualityTier.Standard, text: text);
        Assert.Equal(isSent, system.Contains($"translate \"{term}\" as \"Ziel\""));
    }

    [Fact]
    public Task Costs_CaseSensitiveGlossaryRule_IsSentForTheTermInAnotherCase() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + Done)),
        async (_, http, _, settings, coordinator) =>
        {
            settings.Options.Glossary =
                [new GlossaryEntry { Source = "Hakata", Kind = GlossaryRuleKind.DoNotTranslate, CaseSensitive = true }];
            await coordinator.TranslateAsync("We met in hakata.", "en", "de", QualityTier.Standard, _ => { });
            Assert.Contains("keep \"Hakata\" untranslated (exact case)", ContentOf(http.Bodies[0], "system"));
        });

    // a text cut inside an emoji has a lone surrogate, which Unicode normalization refuses, as it does U+FFFE
    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    [InlineData(0xFFFE)]
    public Task Costs_GlossaryAndATextWithAnInvalidCharacter_IsStillTranslated(int invalid) => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + Done)),
        async (_, http, _, settings, coordinator) =>
        {
            settings.Options.Glossary = [new GlossaryEntry { Source = "état", Target = "Ziel" }];
            await coordinator.TranslateAsync($"état {(char)invalid} civil", "en", "de", QualityTier.Standard, _ => { });
            Assert.Contains("translate \"état\"", ContentOf(http.Bodies[0], "system"));
        });

    [Fact]
    public Task Costs_ChunkOfASplitText_CarriesOnlyTheGlossaryRulesOfItsTerms() => WithCosts(
        (_, _) => Task.FromResult(ChunkOk()),
        async (vm, http, _, settings, _) =>
        {
            string[] terms = ["apple", "banana", "pear"];
            settings.Options.Glossary = [.. terms.Select(t => new GlossaryEntry { Source = t, Target = "x" })];
            vm.InputText = string.Join("\n\n", terms.Select(t => $"A sentence with one {t} in it."));
            await vm.TranslateAsync();
            Assert.Equal(3, http.Bodies.Count);
            for (var i = 0; i < terms.Length; i++)
            {
                var system = ContentOf(http.Bodies[i], "system");
                Assert.Equal([terms[i]], terms.Where(t => system.Contains($"\"{t}\"")));
            }
        }, s => { s.Transliteration = false; Chunked(s); });

    [Theory]
    [InlineData(null)]
    [InlineData("sentence")]
    [InlineData("zebra")] // not in the text: no request carries the rule, the run still starts over
    public Task Costs_AnotherModelOrGlossaryAfterAFailedChunk_StartsOver(string? glossaryTerm)
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : SseAnswer(Delta("Satz. ") + Stop + UsageLine(10_000, 5_000) + Done)),
            async (vm, http, _, settings, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                if (glossaryTerm is not null) settings.Options.Glossary = [new GlossaryEntry { Source = glossaryTerm, Target = "Satz" }];
                else vm.PickModel(new ModelChoice("p", "dear", "dear", false));
                await vm.TranslateAsync();
                Assert.Equal(6, http.Bodies.Count);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_PriceReportedByTheProvider_StaysWhenThePriceListChanges() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500,\"cost\":0.0042}}\n\n" + Done)),
        async (vm, _, _, _, _) =>
        {
            vm.InputText = "Hello.";
            await vm.TranslateAsync();
            vm.Usage.InputPrice = 50m;
            Assert.Contains("0.0042", vm.Usage.UsageLabel);
        }, s => s.Transliteration = false);

    [Fact]
    public async Task Costs_TotalSpent_SurvivesDeletingClearingOverflowAndRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var route = new ProviderRoute("p", "https://api.example.com/v1", "k", "m", "", 1, 1);
            using (var history = new History(dir))
            {
                for (var i = 0; i < 202; i++) history.Entries.Add(new HistoryEntry { Source = "a", Output = "b", Cost = 0.01 });
                history.Add(new HistoryEntry { Source = "a", Output = "b", Cost = 0.01 });
                Assert.Equal(200, history.Entries.Count);
                Assert.Equal(2.03, history.TotalSpent, 9);
                history.Remove([history.Entries[0], history.Entries[1]]);
                Assert.Equal(2.03, history.TotalSpent, 9);
                history.Clear();
                history.AddUnlistedCost(0.1);
                history.Pending.AddUsage(new TokenUsage(1_000_000, 0, true), route);
                history.SavePending();
                Assert.Equal(3.13, history.TotalSpent, 9);
            }
            using (var history = new History(dir))
            {
                history.Load();
                Assert.Null(history.RecoveryNotice);
                Assert.Empty(history.Entries);
                Assert.Equal(3.13, history.TotalSpent, 9);
                using var http = new HttpClient();
                var settings = new AppSettings { PersistenceDisabled = true };
                using var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history);
                var entry = coordinator.Commit("x", "y", "en", "de", new TokenUsage(5, 0, false), route: route);
                Assert.Equal((1_000_005, true), (entry.PromptTokens, entry.UsageEstimated));
                Assert.Equal(3.130005, history.TotalSpent, 9);
            }
            using (var history = new History(dir))
            {
                history.Load();
                Assert.Equal(3.130005, history.TotalSpent, 9);
                Assert.Equal(0, history.Pending.Cost);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        await Task.CompletedTask;
    }

    [Fact]
    public Task Costs_TranslationWithASecret_IsInTheTotalOnly() => WithCosts(
        (_, _) => Task.FromResult(SseAnswer(Delta("Hallo.") + Stop + UsageLine(1000, 500) + Done)),
        async (_, _, history, _, coordinator) =>
        {
            await coordinator.TranslateAsync("Hello.", "en", "de", QualityTier.Standard, _ => { }, saveToHistory: false);
            Assert.Empty(history.Entries);
            Assert.Equal(0.0015, history.TotalSpent, 9);
        });

    const string OkChunk = "Satz. ";
    static HttpResponseMessage ChunkOk() => SseAnswer(Delta(OkChunk) + Stop + UsageLine(10_000, 5_000) + Done);

    [Fact]
    public Task Costs_StoppedRetry_DoesNotPayFinishedChunksAgain()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent switch
            {
                3 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                4 => HangingSse(""),
                _ => ChunkOk(),
            }),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                var retry = vm.TranslateAsync();
                await UntilTrue(() => sent == 4);
                vm.StopCommand.Execute(null);
                await retry;
                await vm.WhenIdleAsync();
                var shownAfterStop = vm.OutputText;
                await vm.TranslateAsync();
                Assert.Contains("Satz", shownAfterStop);
                Assert.Equal(5, http.Bodies.Count);
                Assert.Single(history.Entries);
                Assert.Equal(0.045, history.TotalSpent, 9);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_PartialOnScreenDuringRetry_StaysAttached()
    {
        var sent = 0;
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        return WithCosts((_, _) => ++sent switch
            {
                3 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)),
                4 => gate.Task,
                _ => Task.FromResult(ChunkOk()),
            },
            async (vm, _, history, _, _) =>
            {
                vm.InputText = LongText;
                await vm.TranslateAsync();
                var partial = history.Entries[0];
                var retry = vm.TranslateAsync();
                await UntilTrue(() => sent == 4);
                vm.History.SelectedEntry = partial; // reads the finished part while the rest is on its way
                gate.SetResult(ChunkOk());
                await retry;
                await vm.WhenIdleAsync();
                Assert.Same(partial, vm.History.Current);
                vm.OutputText = "my correction of the text";
                vm.CommitOutputEdit();
                vm.History.ToggleCurrentFavoriteCommand.Execute(null);
                Assert.True(history.Entries.Any(e => e.Output == "my correction of the text" && e.Favorite),
                    $"the edit and the star are gone: entries={history.Entries.Count} status={vm.Status}");
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Costs_VariantAppliedDuringScan_InsightsButtonStillWorks(bool press)
    {
        const string two = "{\"insights\":[{\"word\":\"Hello\",\"current\":\"Hallo\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Tag\",\"explanation\":\"e\"}]}," +
            "{\"word\":\"world\",\"current\":\"Welt\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Erde\",\"explanation\":\"e\"}]}]}";
        const string one = "{\"insights\":[{\"word\":\"Hello\",\"current\":\"Hallo\",\"kind\":\"g\",\"note\":\"n\",\"alternatives\":[{\"text\":\"Servus\",\"explanation\":\"e\"}]}]}";
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(SseAnswer(Delta("Hallo Welt.") + Stop + UsageLine(10, 5) + Done));
            return ++json == 1 ? scan.Task.WaitAsync(ct) : Task.FromResult(JsonAnswer(one, "stop", 10, 5));
        }, async (vm, _, history, _, _) =>
        {
            vm.InputText = "Hello world.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Hallo", fromOutput: true, openCard: false);
            Assert.True(vm.ApplyInsightVariant(vm.PopoverInsight, "Servus", 0, 5, fromPopover: true) >= 0);
            Assert.Equal("Servus Welt.", vm.OutputText);
            if (press) await vm.InsightsAsync();
            scan.SetResult(JsonAnswer(two, "stop", 10, 5));
            await vm.WhenIdleAsync();
            await Task.Delay(50);
            Assert.Single(vm.Insights, i => i.Word == "Hello" && i.CanRevertWord);
            Assert.True(vm.Insights.Any(i => i.Word == "world"),
                $"paid scan dropped: words={string.Join(",", vm.Insights.Select(i => i.Word))} visible={vm.InsightsVisible} status='{vm.Status}' desc='{vm.InsightsDescription}' error={vm.IsError} busy={vm.IsExtraBusy} saved={string.Join(",", history.Entries[0].Insights.Select(i => i.Word))}");
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    [Fact]
    public Task Costs_AlternativesForAPartialThatQuickTranslateCompletes_AreKept()
    {
        var sent = 0;
        var alt = new TaskCompletionSource<HttpResponseMessage>();
        return WithCosts((body, ct) =>
            {
                if (!body.Contains("\"stream\":true")) return alt.Task.WaitAsync(ct);
                return Task.FromResult(++sent == 3 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : ChunkOk());
            },
            async (vm, _, history, settings, _) =>
            {
                using var http2 = new HttpClient(new CostsHandler((_, _) => Task.FromResult(++sent == 3 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : ChunkOk())));
                using var quick = new TranslationCoordinator(new OpenAiCompatibleProvider(http2, settings), settings, history) { MaxChunkChars = 40 };
                await Assert.ThrowsAsync<ChunkTranslationException>(() => quick.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { }));
                vm.History.SelectedEntry = history.Entries[0];
                var asking = vm.AlternativesAsync();
                await quick.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
                alt.SetResult(JsonAnswer("{\"original_description\":\"d\",\"alternatives\":[{\"text\":\"Andere\",\"explanation\":\"e\"}]}", "stop", 10, 5));
                await asking;
                Assert.True(history.Entries.Any(e => e.Alternatives.Count > 0), $"paid alternatives are in no entry: entries={history.Entries.Count} pending={history.Pending.Cost} onscreen={vm.Alternatives.Count}");
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_RepeatedFailures_KeepOneEntryAndTheRightTotal()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent is 2 or 3 or 5
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : ChunkOk()),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText;
                for (var i = 0; i < 4; i++) await vm.TranslateAsync();
                Assert.Equal(6, http.Bodies.Count);
                Assert.Single(history.Entries);
                Assert.Equal(0.045, history.TotalSpent, 9);
                Assert.Equal(0.045, history.Entries[0].Cost, 9);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public void Costs_HistoryFileOfAnOlderVersion_IsReadAndCounted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var h = new History(dir)) h.Add(new HistoryEntry { Source = "a", Output = "b", Cost = 0.5 });
            var file = Path.Combine(dir, "history.db");
            var key = HistoryCrypto.LoadKey(dir)!;
            var plain = Path.Combine(dir, "plain.db");
            File.WriteAllBytes(plain, HistoryCrypto.Decrypt(key, File.ReadAllBytes(file), HistoryCrypto.HistoryAad));
            using (var c = new SqliteConnection($"Data Source={plain};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DROP TABLE SpendTotals";
                cmd.ExecuteNonQuery();
            }
            File.WriteAllBytes(file, HistoryCrypto.Encrypt(key, File.ReadAllBytes(plain), HistoryCrypto.HistoryAad));
            using (var h = new History(dir))
            {
                h.Load();
                Assert.Null(h.RecoveryNotice);
                h.Remove([h.Entries[0]]);
                Assert.Null(h.SaveNotice);
            }
            using (var h = new History(dir))
            {
                h.Load();
                Assert.Equal(0.5, h.TotalSpent, 9);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    sealed class QueueContext : SynchronizationContext
    {
        readonly ConcurrentQueue<(SendOrPostCallback, object?)> queue = new();
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue((d, state));
        public void Pump() { while (queue.TryDequeue(out var w)) w.Item1(w.Item2); }
    }

    [Fact]
    public void Costs_QuitDuringALongTranslation_KeepsThePaidAmount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var old = SynchronizationContext.Current;
        var ui = new QueueContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            var settings = new AppSettings { PersistenceDisabled = true, Providers = [provider], ChunkThreshold = 40 };
            var sent = 0;
            var http = new HttpClient(new CostsHandler((_, _) => Task.FromResult(++sent == 3 ? HangingSse(Delta("Dritter")) : ChunkOk())));
            var history = new History(dir);
            var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history) { MaxChunkChars = 40 };
            _ = coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
            for (var i = 0; i < 300 && sent < 3; i++) { ui.Pump(); Thread.Sleep(10); }
            Assert.Equal(3, sent);
            // desktop.Exit: services.Dispose(), the dispatcher does not run any more
            coordinator.Dispose();
            history.Dispose();
            Thread.Sleep(200);
            ui.Pump();
            using var reopened = new History(dir);
            reopened.Load();
            Assert.True(reopened.TotalSpent >= 0.03, $"two finished chunks cost 0.03, counted {reopened.TotalSpent}, entries {reopened.Entries.Count}");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(old);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Costs_FailedSave_IsRepeatedWithThePendingCost()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var blocker = Path.Combine(dir, "history.db");
            using (var h = new History(dir))
            {
                Directory.CreateDirectory(blocker);
                h.Pending.AddCost(0.25);
                h.SavePending();
                Assert.NotNull(h.SaveNotice);
                Directory.Delete(blocker);
                h.SavePending();
                Assert.Null(h.SaveNotice);
            }
            using (var h = new History(dir)) { h.Load(); Assert.Equal(0.25, h.TotalSpent, 9); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }


    [Fact]
    public Task Costs_MaskedLongText_RetryGoesOn()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : ChunkOk()),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText + "\n\nThe key is ghp_16C7e42F292c6912E7710c838347Ae178B4a here.";
                await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
                Assert.Equal(3, http.Bodies.Count);
                Assert.True(vm.CanRetry || vm.CanRunSecretAction, vm.Status);
                await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
                Assert.True(http.Bodies.Count <= 5, $"requests={http.Bodies.Count} total={history.TotalSpent} status={vm.Status}");
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_StoppedLongTranslation_GoesOnFromItsFinishedChunks()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 3 ? HangingSse(Delta("Dritter")) : ChunkOk()),
            async (vm, http, history, _, _) =>
            {
                vm.InputText = LongText;
                var run = vm.TranslateAsync();
                await UntilTrue(() => sent == 3);
                vm.StopCommand.Execute(null);
                await run;
                Assert.Contains("Satz", vm.OutputText);
                await vm.TranslateAsync();
                Assert.Equal(4, http.Bodies.Count);
                var entry = Assert.Single(history.Entries);
                Assert.DoesNotContain("Dritter", entry.Output);
                Assert.True(history.TotalSpent >= 0.045);
                Assert.Equal(entry.Cost, history.TotalSpent, 9);
            }, s => { s.Transliteration = false; Chunked(s); });
    }

    [Fact]
    public Task Costs_StoppedWhileThePriceIsLookedUp_StopsAtOnceAndIsCountedLater()
    {
        var gate = new TaskCompletionSource();
        return WithCosts((_, _) =>
            {
                var audio = new ByteArrayContent([1, 2, 3]);
                audio.Headers.ContentType = new("audio/mpeg");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = audio });
            },
            async (vm, http, history, _, coordinator) =>
            {
                history.Add(new HistoryEntry { From = "en", To = "de", Source = "Hello.", Output = "Hallo.", OriginalOutput = "Hallo." });
                vm.History.SelectedEntry = history.Entries[0];
                var lookupsBefore = http.CatalogRequests;
                http.CatalogGate = gate.Task;
                var speaking = vm.Speak.ToggleCommand.ExecuteAsync(null);
                await UntilTrue(() => http.CatalogRequests > lookupsBefore);
                await vm.Speak.ToggleCommand.ExecuteAsync(null); // stops
                await speaking.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(vm.Speak.IsSpeaking);
                Assert.Equal(0, history.TotalSpent);

                gate.SetResult(); // no price list: the price typed by the user is used
                await coordinator.WhenIdleAsync();
                Assert.True(history.Entries[0].Cost > 0);
            }, s => { s.SoundModel = "m"; s.SoundPricePerMChars = 1_000_000; s.CacheSound = false; });
    }

    static HttpResponseMessage TextAnswer(string text, string finish = "stop") => SseAnswer(
        Delta(text) + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"" + finish + "\"}]}\n\n" + UsageLine(10_000, 5_000) + Done);

    static HttpResponseMessage InsightAnswer(params (string Word, string Current, string Variant)[] items) => JsonAnswer(
        JsonSerializer.Serialize(new
        {
            insights = items.Select(i => new
            {
                word = i.Word, current = i.Current, kind = "g", note = "n",
                alternatives = new[] { new { text = i.Variant, explanation = "e" } },
            }),
        }), "stop", 10, 5);

    [Fact]
    public Task Costs_ScanLandsDuringAnAiRewrite_TheWordCanStillBeReverted()
    {
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var rewrite = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(TextAnswer("Hallo Welt."));
            return ++json switch
            {
                1 => scan.Task.WaitAsync(ct),
                2 => Task.FromResult(InsightAnswer(("Hello", "Hallo", "Servus"))),
                _ => rewrite.Task.WaitAsync(ct),
            };
        }, async (vm, _, history, _, _) =>
        {
            vm.InputText = "Hello world.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Hallo", fromOutput: true, openCard: false);
            var applying = vm.ApplyInsightVariantAsync(vm.PopoverInsight, "Servus", useAi: true, fromPopover: true);
            await UntilTrue(() => json == 3);
            scan.SetResult(InsightAnswer(("Hello", "Hallo", "Tag"), ("world", "Welt", "Erde")));
            await UntilTrue(() => vm.Insights.Count == 2);
            rewrite.SetResult(JsonAnswer("Servus Welt.", "stop", 10, 5));
            Assert.True(await applying, vm.Status);
            await vm.WhenIdleAsync();
            Assert.Equal("Servus Welt.", vm.OutputText);
            Assert.Single(vm.Insights, i => i.Word == "Hello" && i.CanRevertWord && !i.IsMissing);
            Assert.True(vm.PopoverInsight!.CanRevertWord);
            Assert.Single(history.Entries[0].Insights, i => i.Word == "Hello" && i.CanRevertWord);
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    [Fact]
    public Task Costs_ScanLandsWhileTheUserPicksAWord_TheQuestionStays()
    {
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(TextAnswer("Hallo Welt, hallo Freund."));
            return ++json == 1 ? scan.Task.WaitAsync(ct) : Task.FromResult(InsightAnswer(("Hello", "Hallo", "Servus")));
        }, async (vm, _, _, _, _) =>
        {
            vm.InputText = "Hello world, hello friend.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Hello", fromOutput: false, openCard: true);
            await vm.ApplyInsightVariantAsync(vm.Insights[0], "Servus");
            Assert.NotNull(vm.InsightPick);
            scan.SetResult(InsightAnswer(("Hello", "Hallo", "Tag"), ("world", "Welt", "Erde")));
            await vm.WhenIdleAsync();
            Assert.Equal(2, vm.Insights.Count);
            Assert.True(await vm.PickInsightPlaceAsync(vm.InsightPick!.Places[1]));
            Assert.Equal("Hallo Welt, servus Freund.", vm.OutputText, ignoreCase: true);
            Assert.Single(vm.Insights, i => i.Word == "Hello" && i.CanRevertWord);
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    [Fact]
    public Task Costs_ListenStopListen_PaysForTheClipOnce()
    {
        var gate = new TaskCompletionSource();
        return WithCosts((_, _) =>
        {
            var audio = new ByteArrayContent([1, 2, 3]);
            audio.Headers.ContentType = new("audio/mpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = audio });
        }, async (vm, http, history, _, coordinator) =>
        {
            history.Add(new HistoryEntry { From = "en", To = "de", Source = "Hello.", Output = "Hallo.", OriginalOutput = "Hallo." });
            vm.History.SelectedEntry = history.Entries[0];
            var lookupsBefore = http.CatalogRequests;
            http.CatalogGate = gate.Task;
            var first = vm.Speak.ToggleCommand.ExecuteAsync(null);
            await UntilTrue(() => http.CatalogRequests > lookupsBefore);
            await vm.Speak.ToggleCommand.ExecuteAsync(null); // stops
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            var second = vm.Speak.ToggleCommand.ExecuteAsync(null);
            await Task.Delay(100);
            gate.SetResult();
            await second.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.WhenIdleAsync();
            Assert.Single(http.Bodies);
        }, s => { s.SoundModel = "m"; s.SoundPricePerMChars = 1_000_000; s.CacheSound = true; s.SoundCacheEntries = 10; });
    }

    [Fact]
    public Task Costs_RaisedTokenLimit_DoesNotReuseACutChunk()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent switch
        {
            <= 4 => TextAnswer("Ers", "length"), // the chunk and its continuations
            5 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            _ => TextAnswer("Ganzer Satz."),
        }), async (vm, _, _, settings, _) =>
        {
            vm.InputText = LongText;
            await vm.TranslateAsync();
            Assert.True(vm.IsError);
            settings.MaxTokens = 8000;
            await vm.TranslateAsync();
            Assert.DoesNotContain("Ers", vm.OutputText);
        }, s => { s.Transliteration = false; s.MaxTokens = 10; Chunked(s); });
    }

    [Fact]
    public Task Costs_SecondRunOfTheSameText_TakesTheFinishedChunksOfTheFirst()
    {
        var sent = 0;
        return WithCosts(async (_, ct) =>
        {
            var number = ++sent;
            if (number == 3) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{number}.");
        }, async (vm, _, history, _, coordinator) =>
        {
            vm.Dispose(); // there is no UI thread here, and two runs would refresh its list at once
            var first = coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => sent == 3);
            var second = await coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Equal(4, sent);
            Assert.Equal("Satz1.\n\nSatz2.\n\nSatz4.", second.Entry.Output);
            Assert.Equal(0.045, history.TotalSpent, 9);
        }, Chunked);
    }

    [Fact]
    public Task Costs_StoppedMaskedText_GoesOnAndRestoresTheSecret()
    {
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var sent = 0;
        return WithCosts(async (body, ct) =>
        {
            Assert.DoesNotContain(secret, body);
            var number = ++sent;
            if (number == 3) await Task.Delay(Timeout.Infinite, ct);
            using var doc = JsonDocument.Parse(body);
            var user = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
            var at = number == 1 ? user.LastIndexOf('⟪') : -1;
            return TextAnswer(at >= 0 ? "Der " + user[at..(user.IndexOf('⟫', at) + 1)] : "Satz.");
        }, async (vm, _, history, _, _) =>
        {
            vm.InputText = $"The key {secret} is here.\n\nSecond sentence of the text here.\n\nThird sentence of the text here.";
            var run = vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            await UntilTrue(() => sent == 3);
            vm.StopCommand.Execute(null);
            await run;
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            Assert.Contains(secret, vm.OutputText);
            Assert.DoesNotContain("SECRET_", vm.OutputText);
            Assert.Empty(history.Entries);
        }, s => { s.Transliteration = false; s.ChunkThreshold = 60; });
    }

    [Fact]
    public void Costs_MaskPlaceholders_StayWhenTheTextChanges()
    {
        const string text = "The key is ghp_16C7e42F292c6912E7710c838347Ae178B4a here.";
        var guard = new SecretGuardViewModel(new AppSettings { PersistenceDisabled = true });
        string Mask(string value)
        {
            guard.RefreshSecretDetection(value, isQuickTranslate: false, "https://api.example.com/v1", mayUseBasic: false);
            return guard.CreateRoundTripSession(value)!.MaskedText;
        }

        var first = Mask(text);
        Assert.Equal(first, Mask(text));
        Assert.Equal("Now. " + first, Mask("Now. " + text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Costs_ScanNamesALongerFragment_EditedWordStaysRevertable(bool useAi)
    {
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var rewrite = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(TextAnswer("Schau nach dem Hund."));
            return ++json switch
            {
                1 => scan.Task.WaitAsync(ct),
                2 => Task.FromResult(InsightAnswer(("Look", "Schau", "Blick"))),
                _ => rewrite.Task.WaitAsync(ct),
            };
        }, async (vm, _, history, _, _) =>
        {
            vm.InputText = "Look after the dog.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Schau", fromOutput: true, openCard: false);
            Task<bool>? applying = null;
            if (useAi)
            {
                applying = vm.ApplyInsightVariantAsync(vm.PopoverInsight, "Blick", useAi: true, fromPopover: true);
                await UntilTrue(() => json == 3);
            }
            scan.SetResult(InsightAnswer(("Look", "Schau nach", "Achte auf"), ("dog", "Hund", "Koeter")));
            await UntilTrue(() => vm.Insights.Count(i => i.Word == "dog") == 1);
            var paidVariantInList = vm.Insights.Any(i => i.Alternatives.Any(a => a.Text == "Blick"));
            if (useAi)
            {
                rewrite.SetResult(JsonAnswer("Blick nach dem Hund.", "stop", 10, 5));
                await applying!;
            }
            else await vm.ApplyInsightVariantAsync(vm.PopoverInsight, "Blick", fromPopover: true);
            await vm.WhenIdleAsync();
            Assert.Equal("Blick nach dem Hund.", vm.OutputText);
            Assert.True(vm.Insights.Any(i => i.CanRevertWord) && history.Entries[0].Insights.Any(i => i.CanRevertWord),
                $"paidVariantInList={paidVariantInList} list={string.Join(";", vm.Insights.Select(i => $"{i.Word}/{i.Current}/missing={i.IsMissing}/revert={i.CanRevertWord}"))} popoverRevert={vm.PopoverInsight?.CanRevertWord} saved={string.Join(";", history.Entries[0].Insights.Select(i => $"{i.Word}/{i.Current}/{i.CanRevertWord}"))}");
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Costs_FailedPick_AsksAgain(bool scanLands)
    {
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var rewrite = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(TextAnswer("Hallo Welt, hallo Freund."));
            return ++json switch
            {
                1 => scan.Task.WaitAsync(ct),
                2 => Task.FromResult(InsightAnswer(("Hello", "Hallo", "Servus"))),
                _ => rewrite.Task.WaitAsync(ct),
            };
        }, async (vm, _, _, _, _) =>
        {
            vm.InputText = "Hello world, hello friend.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Hello", fromOutput: false, openCard: true);
            await vm.ApplyInsightVariantAsync(vm.Insights[0], "Servus", useAi: true);
            Assert.NotNull(vm.InsightPick);
            var picking = vm.PickInsightPlaceAsync(vm.InsightPick!.Places[1]);
            await UntilTrue(() => json == 3);
            if (scanLands)
            {
                scan.SetResult(InsightAnswer(("Hello", "Hallo", "Tag"), ("world", "Welt", "Erde")));
                await UntilTrue(() => vm.Insights.Count == 2);
            }
            rewrite.SetResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            Assert.False(await picking);
            await vm.ApplyInsightVariantAsync(vm.Insights.Single(i => i.Word == "Hello"), "Servus");
            Assert.True(vm.InsightPick is not null, $"no question, text='{vm.OutputText}'");
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    // every answer is different, so that the output shows which part came from which request
    static Func<string, CancellationToken, Task<HttpResponseMessage>> Numbered()
    {
        var sent = 0;
        return (_, _) => Task.FromResult(TextAnswer($"Satz{++sent}."));
    }

    static void LongTranslations(AppSettings s) { s.Transliteration = false; Chunked(s); s.TranslateOnlyChangedCloud = true; }

    static async Task Translate(TranslateViewModel vm, string text)
    {
        vm.InputText = text;
        await vm.TranslateAsync();
    }

    static readonly string EditedSecondPart = LongText.Replace("Second sentence", "Another sentence");

    [Fact]
    public Task Costs_EditedPartOfALongText_IsTheOnlyOneSent() => WithCosts(
        Numbered(),
        async (vm, http, history, _, _) =>
        {
            await Translate(vm, LongText);
            await Translate(vm, EditedSecondPart);

            Assert.Equal(4, http.Bodies.Count);
            var user = ContentOf(http.Bodies[3], "user");
            Assert.Contains("Another sentence of the text here.", user);
            Assert.Contains("Previous source tail: First sentence of the text here.", user);
            Assert.Contains("Previous translation tail: Satz1.", user);
            Assert.DoesNotContain("Third sentence", user);
            Assert.Equal("Satz1.\n\nSatz4.\n\nSatz3.", vm.OutputText);
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(0.015, history.Entries[0].Cost, 9);
            Assert.Equal(0.06, history.TotalSpent, 9);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_ParagraphInsertedIntoALongText_IsTheOnlyOneSent() => WithCosts(
        Numbered(),
        async (vm, http, _, _, _) =>
        {
            await Translate(vm, LongText);
            await Translate(vm, "A new first sentence of the text.\n\n" + LongText);

            Assert.Equal(4, http.Bodies.Count);
            var user = ContentOf(http.Bodies[3], "user");
            Assert.Contains("A new first sentence of the text.", user);
            Assert.DoesNotContain("sentence of the text here.", user);
            Assert.Equal("Satz4.\n\nSatz1.\n\nSatz2.\n\nSatz3.", vm.OutputText);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_PartDeletedFromALongText_SendsNothing() => WithCosts(
        Numbered(),
        async (vm, http, history, _, _) =>
        {
            await Translate(vm, LongText);
            await Translate(vm, LongText.Replace("Second sentence of the text here.\n\n", ""));

            Assert.Equal(3, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz3.", vm.OutputText);
            Assert.False(vm.IsError);
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(0, history.Entries[0].Cost);
            Assert.Equal(0.045, history.TotalSpent, 9);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_RetryOfAnEditedLongText_DoesNotSendTheFinishedPartsBehindTheFailedOne()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 4
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer($"Satz{sent}.")),
            async (vm, http, history, _, _) =>
            {
                await Translate(vm, LongText);
                await Translate(vm, LongText.Replace("First sentence", "Another sentence"));
                Assert.True(vm.IsError);
                await vm.TranslateAsync(); // what the Retry button runs

                Assert.Equal(5, http.Bodies.Count);
                Assert.Contains("Another sentence of the text here.", ContentOf(http.Bodies[4], "user"));
                Assert.DoesNotContain("Second sentence", ContentOf(http.Bodies[4], "user"));
                Assert.Equal("Satz5.\n\nSatz2.\n\nSatz3.", vm.OutputText);
                Assert.Equal(0.06, history.TotalSpent, 9);
            }, LongTranslations, isMidnight: true);
    }

    [Fact]
    public Task Costs_AnotherVersionThatFailsAtOnce_KeepsThePaidParts()
    {
        var sent = 0;
        return WithCosts((_, _) => Task.FromResult(++sent == 4
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer($"Satz{sent}.")),
            async (vm, http, _, _, _) =>
            {
                await Translate(vm, LongText);
                await vm.TranslateAsync(); // another version of the same text
                Assert.True(vm.IsError);

                await Translate(vm, EditedSecondPart);

                Assert.Equal(5, http.Bodies.Count);
                Assert.Equal("Satz1.\n\nSatz5.\n\nSatz3.", vm.OutputText);
            }, LongTranslations, isMidnight: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the short translation is stopped while it streams
    public Task Costs_ShortTranslationBetweenLongOnes_KeepsTheParts(bool isStopped)
    {
        var sent = 0;
        return WithCosts(async (_, ct) =>
            {
                if (++sent != 4 || !isStopped) return TextAnswer($"Satz{sent}.");
                await Task.Delay(100, ct); // lets the first delta be shown at once
                return HangingSse(Delta("Halb"));
            },
            async (vm, http, history, _, _) =>
            {
                await Translate(vm, LongText);
                var longEntry = history.Entries[0];
                var longOutput = longEntry.Output;

                vm.InputText = "Hello.";
                var shortRun = vm.TranslateAsync();
                if (isStopped)
                {
                    await UntilTrue(() => vm.OutputText == "Halb");
                    vm.StopCommand.Execute(null);
                }
                await shortRun;
                await vm.WhenIdleAsync();
                Assert.Equal(2, history.Entries.Count);
                Assert.Same(longEntry, history.Entries[1]);
                Assert.Equal(longOutput, longEntry.Output);

                await Translate(vm, EditedSecondPart);
                Assert.Equal(5, http.Bodies.Count);
                Assert.Equal("Satz1.\n\nSatz5.\n\nSatz3.", vm.OutputText);
            }, LongTranslations, isMidnight: true);
    }

    [Theory]
    [InlineData(true)] // cut by the output limit
    [InlineData(false)] // much shorter than its source
    public Task Costs_IncompletePart_IsSentAgainAfterAnEditElsewhere(bool isCut)
    {
        var isSecondPartIncomplete = true;
        return WithCosts((body, _) => Task.FromResult(
                !isSecondPartIncomplete || !body.Contains("Two.") || body.Contains("Three.") ? TextAnswer(LongParagraph)
                : isCut ? TextAnswer(LongParagraph, "length")
                : TextAnswer("Die Lizenzen.")),
            async (vm, http, _, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 500;
                var text = $"One. {LongParagraph}\n\nTwo. {LongParagraph}\n\nThree. {LongParagraph}";
                await Translate(vm, text);
                var before = http.Bodies.Count;
                isSecondPartIncomplete = false;

                await Translate(vm, text.Replace("One.", "Edited."));

                Assert.Equal(before + 2, http.Bodies.Count);
                Assert.Contains("Edited.", ContentOf(http.Bodies[before], "user"));
                Assert.Contains("Two.", ContentOf(http.Bodies[before + 1], "user"));
                Assert.DoesNotContain("Three.", ContentOf(http.Bodies[before + 1], "user"));
            }, s => { s.Transliteration = false; s.ChunkThreshold = 500; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Theory]
    [InlineData(null)] // another model
    [InlineData("zebra")] // a new glossary rule, even one whose term is not in the text
    public Task Costs_AnotherModelOrGlossaryWithAnEdit_SendsEveryPart(string? glossaryTerm) => WithCosts(
        Numbered(),
        async (vm, http, _, settings, _) =>
        {
            await Translate(vm, LongText);
            if (glossaryTerm is not null) settings.Options.Glossary = [new GlossaryEntry { Source = glossaryTerm, Target = "Satz" }];
            else vm.PickModel(new ModelChoice("p", "dear", "dear", false));
            await Translate(vm, EditedSecondPart);

            Assert.Equal(6, http.Bodies.Count);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_EditedMaskedText_SendsOnlyTheEditedPart()
    {
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var sent = 0;
        return WithCosts((body, _) =>
        {
            var number = ++sent;
            var user = ContentOf(body, "user");
            var at = user.LastIndexOf('⟪');
            var isMaskedPart = at >= 0 && !user.Contains("Second");
            return Task.FromResult(TextAnswer(isMaskedPart ? "Der " + user[at..(user.IndexOf('⟫', at) + 1)] : $"Satz{number}."));
        }, async (vm, http, _, _, _) =>
        {
            var text = $"The key {secret} is here.\n\nSecond sentence of the text here.\n\nThird sentence of the text here.";
            vm.InputText = text;
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            var before = http.Bodies.Count;

            vm.InputText = text.Replace("Third sentence", "Another sentence");
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);

            // the secret keeps its placeholder, so the part that holds it has not changed
            Assert.Equal(before + 1, http.Bodies.Count);
            Assert.Contains("Another sentence", ContentOf(http.Bodies[before], "user"));
            Assert.All(http.Bodies, body => Assert.DoesNotContain(secret, body));
            Assert.Contains(secret, vm.OutputText);
            Assert.DoesNotContain("SECRET_", vm.OutputText);
        }, s => { s.Transliteration = false; s.ChunkThreshold = 60; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Theory]
    [InlineData("control")]
    [InlineData("fragment")]
    public Task Costs_LookedUpWord_IsNotAskedForAgain_AndPickStays(string kind)
    {
        var scan = new TaskCompletionSource<HttpResponseMessage>();
        var json = 0;
        return WithCosts((body, ct) =>
        {
            if (body.Contains("\"stream\":true")) return Task.FromResult(TextAnswer("Schau hin und schau nach dem Hund."));
            return ++json == 1 ? scan.Task.WaitAsync(ct) : Task.FromResult(InsightAnswer(("Look", "Schau", "Blick")));
        }, async (vm, _, _, _, _) =>
        {
            vm.InputText = "Look there and look after the dog.";
            await vm.TranslateAsync();
            await UntilTrue(() => json == 1);
            await vm.InsightsForPhraseAsync("Look", fromOutput: false, openCard: false);
            await vm.ApplyInsightVariantAsync(vm.PopoverInsight, "Blick", fromPopover: true);
            Assert.NotNull(vm.InsightPick);
            if (kind == "fragment")
            {
                scan.SetResult(InsightAnswer(("Look", "Schau hin", "Achte"), ("dog", "Hund", "Koeter")));
                await UntilTrue(() => vm.Insights.Any(i => i.Word == "dog"));
            }
            var pickKept = vm.InsightPick is not null;
            var again = await vm.InsightsForPhraseAsync("Schau", fromOutput: true, openCard: false, outputStart: 0);
            Assert.True(pickKept && json == 2 && again!.Alternatives.Any(a => a.Text == "Blick"),
                $"pickKept={pickKept} requests={json} status='{vm.Status}' variants={string.Join(",", again?.Alternatives.Select(a => a.Text) ?? [])}");
        }, s => { s.Transliteration = false; s.AutoInsights = true; });
    }

    // ---- the parts of a long translation stay in the history ---------------------

    sealed record Launch(TranslateViewModel Vm, History History, TranslationCoordinator Coordinator) : IDisposable
    {
        public void Dispose()
        {
            Vm.Dispose();
            Coordinator.Dispose();
            History.Dispose();
        }
    }

    // every call of start exits the running program, if any, and starts it again on the same data directory
    static async Task WithRestarts(Func<string, CancellationToken, Task<HttpResponseMessage>> answer,
        Func<Func<Launch>, CostsHandler, AppSettings, Task> body, bool? isMidnight = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        Launch? running = null;
        try
        {
            var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
            provider.SetPrice("cheap", 1, 1);
            provider.SetPrice("dear", 100, 100);
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider] };
            LongTranslations(settings);
            var handler = new CostsHandler(answer);
            using var http = new HttpClient(handler);
            var api = new OpenAiCompatibleProvider(http, settings);
            await body(() =>
            {
                running?.Dispose();
                var history = new History(dir);
                history.Load();
                var coordinator = new TranslationCoordinator(api, settings, history) { MaxChunkChars = 40, IsMidnight = isMidnight };
                var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, api, new FakeRecorder(), new FakePlayer());
                return running = new Launch(vm, history, coordinator);
            }, handler, settings);
        }
        finally
        {
            running?.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // like Numbered, with the whitespace that models put around their answers
    static Func<string, CancellationToken, Task<HttpResponseMessage>> NumberedLines()
    {
        var sent = 0;
        return (_, _) => Task.FromResult(TextAnswer($" Satz{++sent}.\n"));
    }

    const string OtherLongText = "A dog runs in the park this morning.\n\nThe cat sleeps on the warm roof.\n\nBirds sing in the garden at dawn.";

    [Fact]
    public Task Costs_EditAfterARestart_SendsOnlyTheEditedPart() => WithRestarts(
        NumberedLines(),
        async (start, http, _) =>
        {
            await Translate(start().Vm, LongText);
            var vm = start().Vm;
            await Translate(vm, EditedSecondPart);

            Assert.Equal(4, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz4.\n\nSatz3.", vm.OutputText.Trim());
        });

    [Theory]
    [InlineData(false)] // a part failed
    [InlineData(true)] // stopped by the user
    public Task Costs_UnfinishedLongText_GoesOnAfterARestart(bool isStopped)
    {
        var sent = 0;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent != 3) return TextAnswer($"Satz{sent}.\n");
            if (!isStopped) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("only the stop ends this request");
        }, async (start, http, _) =>
        {
            var first = start().Vm;
            first.InputText = LongText;
            var run = first.TranslateAsync();
            if (isStopped)
            {
                await UntilTrue(() => sent == 3);
                first.StopCommand.Execute(null);
            }
            await run;

            var second = start();
            Assert.Single(second.History.Entries);
            await Translate(second.Vm, LongText);

            Assert.Equal(4, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz2.\n\nSatz4.", second.Vm.OutputText.Trim());
            var entry = Assert.Single(second.History.Entries);
            Assert.Equal(0.045, entry.Cost, 9);
            Assert.Equal(0.045, second.History.TotalSpent, 9);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // with a restart before the retry
    public Task Costs_RetryOfAnotherVersion_DoesNotTakeThePartsOfTheFirstOne(bool isRestarted)
    {
        var sent = 0;
        return WithRestarts((_, _) => Task.FromResult(++sent == 5
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer($"Satz{sent}.")),
            async (start, http, _) =>
            {
                var launch = start();
                await Translate(launch.Vm, LongText);
                await launch.Vm.TranslateAsync(); // another version, fails on its second part
                if (isRestarted) launch = start();
                await Translate(launch.Vm, LongText);

                Assert.Equal(7, http.Bodies.Count);
                Assert.Equal("Satz4.\n\nSatz6.\n\nSatz7.", launch.Vm.OutputText);
            });
    }

    [Fact]
    public Task Costs_EditedTextAfterAnotherLongOne_SendsOnlyTheEditedPart() => WithCosts(
        Numbered(),
        async (vm, http, _, _, _) =>
        {
            await Translate(vm, LongText);
            await Translate(vm, OtherLongText);
            await Translate(vm, EditedSecondPart);

            Assert.Equal(7, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz7.\n\nSatz3.", vm.OutputText);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_CompletedTextAfterARestart_IsSentWhole() => WithRestarts(
        NumberedLines(),
        async (start, http, _) =>
        {
            await Translate(start().Vm, LongText);
            await Translate(start().Vm, LongText);

            Assert.Equal(6, http.Bodies.Count);
        });

    [Theory]
    [InlineData(null)] // another model
    [InlineData("zebra")] // a new glossary rule
    public Task Costs_AnotherModelOrGlossaryAfterARestart_SendsEveryPart(string? glossaryTerm) => WithRestarts(
        NumberedLines(),
        async (start, http, settings) =>
        {
            await Translate(start().Vm, LongText);
            var vm = start().Vm;
            if (glossaryTerm is not null) settings.Options.Glossary = [new GlossaryEntry { Source = glossaryTerm, Target = "Satz" }];
            else vm.PickModel(new ModelChoice("p", "dear", "dear", false));
            await Translate(vm, EditedSecondPart);

            Assert.Equal(6, http.Bodies.Count);
        });

    [Fact]
    public Task Costs_TranslationEditedByTheUser_StillGivesTheOriginalParts() => WithRestarts(
        NumberedLines(),
        async (start, http, _) =>
        {
            var first = start();
            await Translate(first.Vm, LongText);
            first.History.SaveOutput(first.History.Entries[0], "Changed by hand.");
            var vm = start().Vm;
            await Translate(vm, EditedSecondPart);

            Assert.Equal(4, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz4.\n\nSatz3.", vm.OutputText.Trim());
        });

    [Fact]
    public Task Costs_CutPart_IsSentAgainAfterARestartAndAnEdit()
    {
        var sent = 0;
        return WithRestarts((_, _) => Task.FromResult(++sent is >= 2 and <= 5 // the second part and its continuations
                ? TextAnswer("Halb", "length")
                : TextAnswer($"Satz{sent}.")),
            async (start, http, _) =>
            {
                await Translate(start().Vm, LongText);
                Assert.Equal(6, http.Bodies.Count);

                await Translate(start().Vm, LongText.Replace("First sentence", "Another sentence"));

                Assert.Equal(8, http.Bodies.Count);
                Assert.Contains("Second sentence", ContentOf(http.Bodies[7], "user"));
            });
    }

    [Fact]
    public Task Costs_MaskedText_LeavesNothingInTheHistory() => WithRestarts(
        NumberedLines(),
        async (start, http, _) =>
        {
            var vm = start().Vm;
            vm.InputText = "The key is ghp_16C7e42F292c6912E7710c838347Ae178B4a.\n\n" + LongText;
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);

            Assert.True(http.Bodies.Count > 1);
            Assert.Empty(start().History.Entries);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // with a restart before the text comes back
    public Task Costs_CompletedTextAfterAnotherLongOne_IsSentWhole(bool isRestarted) => WithRestarts(
        NumberedLines(),
        async (start, http, _) =>
        {
            var launch = start();
            await Translate(launch.Vm, LongText);
            await Translate(launch.Vm, OtherLongText);
            if (isRestarted) launch = start();
            await Translate(launch.Vm, LongText);

            Assert.Equal(9, http.Bodies.Count);
            Assert.Equal("Satz7.\n\nSatz8.\n\nSatz9.", launch.Vm.OutputText.Trim());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Costs_UnfinishedTextAfterAnotherLongOne_GoesOn(bool isRestarted)
    {
        var sent = 0;
        return WithRestarts((_, _) => Task.FromResult(++sent == 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer($"Satz{sent}.")),
            async (start, http, _) =>
            {
                var launch = start();
                await Translate(launch.Vm, LongText);
                await Translate(launch.Vm, OtherLongText);
                if (isRestarted) launch = start();
                await Translate(launch.Vm, LongText);

                Assert.Equal(7, http.Bodies.Count);
                Assert.Equal("Satz1.\n\nSatz2.\n\nSatz7.", launch.Vm.OutputText);
                Assert.Equal(2, launch.History.Entries.Count);
                var entry = Assert.Single(launch.History.Entries, e => e.Source == LongText);
                Assert.Equal(0.045, entry.Cost, 9);
            });
    }

    // going back to a text is an edit of the last version, its parts are all still there
    [Fact]
    public Task Costs_EditTakenBack_SendsNothing() => WithCosts(
        Numbered(),
        async (vm, http, _, _, _) =>
        {
            await Translate(vm, LongText);
            await Translate(vm, EditedSecondPart);
            await Translate(vm, LongText);

            Assert.Equal(4, http.Bodies.Count);
            Assert.Equal("Satz1.\n\nSatz2.\n\nSatz3.", vm.OutputText);
        }, LongTranslations, isMidnight: true);

    [Fact]
    public Task Costs_DeletedParagraphAboveAZeroWidthLine_SendsNothing()
    {
        var sent = 0;
        // a model has nothing to answer to a zero-width space, what it returns is stripped
        return WithCosts((body, _) => Task.FromResult(ContentOf(body, "user").Contains(">\n\u200B\n</")
                ? TextAnswer("\u200B")
                : TextAnswer($"Satz{++sent}.")),
            async (vm, http, _, _, _) =>
            {
                const string above = "First sentence of the text here.";
                const string below = "Second sentence of the text here.";
                await Translate(vm, $"{above}\n\nShort one.\n\n\u200B\n\n{below}");
                var before = http.Bodies.Count;

                await Translate(vm, $"{above}\n\n\u200B\n\n{below}");

                Assert.False(vm.IsError, vm.Status);
                Assert.Equal(before, http.Bodies.Count);
                Assert.Equal("Satz1.\n\n\n\nSatz3.", vm.OutputText);
            }, LongTranslations, isMidnight: true);
    }

    // the main window and Quick Translate each have a coordinator, and both write to one history
    [Fact]
    public Task Costs_TextCompletedByTheOtherWindow_IsSentWhole() => WithCosts(
        Numbered(),
        async (vm, http, history, settings, _) =>
        {
            using var client = new HttpClient(http, disposeHandler: false);
            using var other = new TranslationCoordinator(new OpenAiCompatibleProvider(client, settings), settings, history) { MaxChunkChars = 40, IsMidnight = true };
            await Translate(vm, LongText);
            await other.TranslateAsync(EditedSecondPart, "en", "de", QualityTier.Standard, _ => { });
            await Translate(vm, EditedSecondPart);

            Assert.Equal(7, http.Bodies.Count);
            Assert.Equal("Satz5.\n\nSatz6.\n\nSatz7.", vm.OutputText);
        }, LongTranslations, isMidnight: true);

    [Theory]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData("""{"KeyHash":"x","IsCompleted":true,"Places":[null]}""")]
    [InlineData("""{"KeyHash":"x","IsCompleted":true,"Places":[{"SourceStart":0,"SourceLength":4,"OutputStart":1,"OutputLength":2147483647}]}""")]
    public void Costs_UnreadableParts_AreNoParts(string json)
    {
        var entry = new HistoryEntry { Source = "Source", OriginalOutput = "Output", PartsJson = json };

        Assert.Null(entry.Parts);
    }

    [Fact]
    public void Costs_HistoryWithoutThePartsColumn_Opens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "old.db");
            using (var db = new HistoryDbContext(path)) db.Database.EnsureCreated();
            using (var raw = new SqliteConnection(HistoryDbContext.ConnectionString(path)))
            {
                raw.Open();
                using var drop = raw.CreateCommand();
                drop.CommandText = "ALTER TABLE \"Entries\" DROP COLUMN \"PartsJson\";";
                drop.ExecuteNonQuery();
            }
            using (var db = new HistoryDbContext(path))
            {
                History.EnsureColumns(db);
                Assert.Empty(db.Entries.ToList());
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("tone")]
    [InlineData("context")]
    [InlineData("preset")]
    [InlineData("new rule")]
    [InlineData("edited rule")]
    public Task Costs_OptionChangedDuringARun_AppliesFromTheNextRun(string what)
    {
        TranslateViewModel? vm = null;
        AppSettings? settings = null;
        var rule = new GlossaryEntry { Source = "sentence", Target = "Satz" };
        var preset = new TranslationPreset { Name = "p", Context = "an old letter" };
        void Change()
        {
            if (what == "tone") vm!.Chrome.FormalityIndex = (int)Formality.Formal;
            else if (what == "context") vm!.Presets.Context = "a CHANGED text";
            else if (what == "preset") preset.Context = "a CHANGED text";
            else if (what == "new rule") settings!.Options.Glossary.Add(new GlossaryEntry { Source = "text", Target = "CHANGED" });
            else rule.Target = "CHANGED";
        }
        var sent = 0;
        return WithRestarts((_, _) =>
        {
            if (++sent == 1) Change();
            return Task.FromResult(TextAnswer($"Satz{sent}."));
        }, async (start, http, s) =>
        {
            settings = s;
            if (what == "edited rule") s.Options.Glossary.Add(rule);
            if (what == "preset") { s.Options.Presets.Add(preset); s.Options.Preset = preset.Id; }
            vm = start().Vm;
            await Translate(vm, LongText);

            Assert.Equal(3, http.Bodies.Count);
            Assert.All(http.Bodies, body => Assert.DoesNotContain(what == "tone" ? "formal register" : "CHANGED", ContentOf(body, "system")));
            // the window's notice does not follow the glossary
            Assert.Equal(!what.EndsWith("rule"), vm.IsStale);
            // the stored parts are those of the options at the start, so the changed ones send every part again
            await Translate(vm, EditedSecondPart);
            Assert.Equal(6, http.Bodies.Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the text is edited before it is translated again
    public Task Costs_ExitDuringARun_KeepsTheFinishedParts(bool isEdited)
    {
        var sent = 0;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent == 3) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{sent}.");
        }, async (start, http, _) =>
        {
            var vm = start().Vm;
            vm.InputText = LongText;
            var run = vm.TranslateAsync();
            await UntilTrue(() => sent == 3);

            var second = start();
            await run;

            var saved = Assert.Single(second.History.Entries);
            Assert.Equal("Satz1.\n\nSatz2.", saved.Output.Trim());
            Assert.Equal(0.03, second.History.TotalSpent, 9);
            await Translate(second.Vm, isEdited ? LongText.Replace("First sentence", "Another sentence") : LongText);
            Assert.Equal(isEdited ? 5 : 4, http.Bodies.Count);
            Assert.Equal(isEdited ? "Satz4.\n\nSatz2.\n\nSatz5." : "Satz1.\n\nSatz2.\n\nSatz4.", second.Vm.OutputText.Trim());
        });
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("nothing")] // closed while the run goes on
    [InlineData("stop, then a short text")]
    public Task Costs_QuickClosedDuringARun_KeepsTheFinishedParts(string before)
    {
        var sent = 0;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent == 3) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{sent}.");
        }, async (start, http, settings) =>
        {
            var history = start().History;
            using var client = new HttpClient(http, disposeHandler: false);
            var api = new OpenAiCompatibleProvider(client, settings);
            QuickTranslateViewModel Popup() => new(new SettingsService(settings),
                new TranslationCoordinator(api, settings, history) { MaxChunkChars = 40 }, history, ownsCoordinator: true);
            settings.QuickTranslateTargetLang = "de";
            var first = Popup();
            first.SourceText = LongText;
            var run = first.TranslateAsync();
            await UntilTrue(() => sent == 3);
            if (before != "nothing")
            {
                first.CancelCommand.Execute(null);
                await run;
            }
            if (before == "stop, then a short text")
            {
                first.SourceText = "A dog runs in the park this morning.";
                Assert.True(await first.TranslateAsync(), first.Status);
            }
            first.Dispose();
            await run;

            var saved = Assert.Single(history.Entries, e => e.Source == LongText);
            Assert.Equal("Satz1.\n\nSatz2.", saved.Output.Trim());
            var requests = http.Bodies.Count;
            using var second = Popup();
            second.SourceText = LongText;
            Assert.True(await second.TranslateAsync(), second.Status);
            Assert.Equal(requests + 1, http.Bodies.Count);
        });
    }

    [Theory]
    [InlineData("stopped")] // and so saved already
    [InlineData("failed")] // and so saved already
    [InlineData("no part yet")]
    [InlineData("private")]
    public Task Costs_ExitAfterARunWithNothingToStore_AddsNoEntry(string run)
    {
        var sent = 0;
        var last = run == "no part yet" ? 1 : 3;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent != last) return TextAnswer($"Satz{sent}.");
            if (run == "failed") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("only a cancel ends this request");
        }, async (start, _, _) =>
        {
            var vm = start().Vm;
            vm.InputText = run == "private" ? "The key is ghp_16C7e42F292c6912E7710c838347Ae178B4a.\n\n" + LongText : LongText;
            var translating = run == "private" ? vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null) : vm.TranslateAsync();
            await UntilTrue(() => sent == last);
            if (run == "stopped") vm.StopCommand.Execute(null);
            if (run is "stopped" or "failed") await translating;

            var second = start();
            await translating;

            Assert.Equal(run is "stopped" or "failed" ? 1 : 0, second.History.Entries.Count);
            Assert.Equal((last - 1) * 0.015, second.History.TotalSpent, 9);
        });
    }

    [Fact]
    public async Task Costs_RunThatEndsAfterTheExit_IsStoredOnce()
    {
        var sent = 0;
        var release = new TaskCompletionSource();
        await WithRestarts(async (_, _) =>
        {
            if (++sent != 3) return TextAnswer($"Satz{sent}.");
            await release.Task;
            throw new HttpRequestException("the connection broke");
        }, async (start, _, _) =>
        {
            var launch = start();
            var run = Task.Run(() => launch.Coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { }));
            await UntilTrue(() => sent == 3);

            var second = start();
            release.SetResult();
            await Assert.ThrowsAnyAsync<Exception>(() => run);

            Assert.Single(second.History.Entries);
            Assert.Equal(0.03, second.History.TotalSpent, 9);
            var third = start();
            Assert.Single(third.History.Entries);
            Assert.Equal(0.03, third.History.TotalSpent, 9);
        });
    }

    [Theory]
    [InlineData("popup")] // the history is cleared between Stop and closing Quick Translate
    [InlineData("exit")] // the history is cleared, then the app exits
    [InlineData("entry")] // the entry of a failed run, which was continued and stopped, is deleted
    public Task Costs_DeletedFromTheHistory_DoesNotComeBack(string how)
    {
        var sent = 0;
        var last = how == "entry" ? 4 : 3;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent == 2 && how == "entry") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (sent == last) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{sent}.");
        }, async (start, _, _) =>
        {
            var (_, history, coordinator) = start();
            Task Run() => coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
            if (how == "entry") await Assert.ThrowsAsync<ChunkTranslationException>(Run);
            var run = Run();
            await UntilTrue(() => sent == last);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            if (how == "entry") history.Remove([.. history.Entries]);
            else history.Clear();
            if (how == "popup") coordinator.Dispose();
            var after = start().History;

            Assert.Empty(after.Entries);
            Assert.Equal(0.03, after.TotalSpent, 9);
        });
    }

    [Fact]
    public Task Costs_RunStartedAfterADeletion_IsStoredAtExit()
    {
        var sent = 0;
        return WithRestarts(async (_, ct) =>
        {
            if (++sent == 3) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{sent}.");
        }, async (start, _, _) =>
        {
            var launch = start();
            launch.History.Clear();
            var run = launch.Coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => sent == 3);

            var after = start().History;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Single(after.Entries);
        });
    }

    // ---- an unfinished run that leaves memory is stored ---------------------

    static readonly string EightParts = string.Join("\n\n", Enumerable.Range(1, 8).Select(i => $"Sentence number {i} of the long text."));

    static string Satz(params int[] numbers) => string.Join("\n\n", numbers.Select(i => $"Satz{i}."));

    // the fourth request hangs, so a run of EightParts has three parts when it is stopped
    static Func<string, CancellationToken, Task<HttpResponseMessage>> HangingFourth(Action onRequest)
    {
        var sent = 0;
        return async (_, ct) =>
        {
            var number = ++sent;
            onRequest();
            if (number == 4) await Task.Delay(Timeout.Infinite, ct);
            return TextAnswer($"Satz{number}.");
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // with a restart before the text comes back
    public Task Costs_PinnedQuickWithAnotherLongText_KeepsThePartsOfAStoppedRun(bool isRestarted)
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, http, settings) =>
        {
            using var client = new HttpClient(http, disposeHandler: false);
            var api = new OpenAiCompatibleProvider(client, settings);
            var history = start().History;
            QuickTranslateViewModel Popup() => new(new SettingsService(settings),
                new TranslationCoordinator(api, settings, history) { MaxChunkChars = 40 }, history, ownsCoordinator: true);
            settings.QuickTranslateTargetLang = "de";
            var popup = Popup();
            popup.SourceText = EightParts;
            var run = popup.TranslateAsync();
            await UntilTrue(() => sent == 4);
            popup.CancelCommand.Execute(null);
            await run;

            popup.LoadTrigger(OtherLongText, IntPtr.Zero);
            await UntilTrue(() => history.Entries.Any(e => e.Source == OtherLongText));

            // the newest translation stays on top
            Assert.Equal([OtherLongText, EightParts], history.Entries.Select(e => e.Source));
            Assert.Equal(Satz(1, 2, 3), history.Entries[1].Output.Trim());
            Assert.Equal(0.045, history.Entries[1].Cost, 9);
            if (isRestarted)
            {
                popup.Dispose();
                history = start().History;
                popup = Popup();
            }
            var before = http.Bodies.Count;
            popup.LoadTrigger(EightParts, IntPtr.Zero);
            await UntilTrue(() => popup.OutputText.Contains("Satz12."));

            Assert.Equal(before + 5, http.Bodies.Count);
            Assert.Equal(Satz(1, 2, 3, 8, 9, 10, 11, 12), popup.OutputText);
            await UntilTrue(() => history.Entries.Count == 2 && history.Entries[0].Source == EightParts);
            Assert.Equal(8 * 0.015, history.Entries[0].Cost, 9);
            Assert.Equal(11 * 0.015, history.TotalSpent, 9);
            popup.Dispose();
        });
    }

    [Fact]
    public Task Costs_TargetChangedAndBack_KeepsThePartsOfAStoppedRun()
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, http, _) =>
        {
            var (_, history, coordinator) = start();
            Task<TranslationOutcome> Run(string to) => coordinator.TranslateAsync(EightParts, "en", to, QualityTier.Standard, _ => { });
            var run = Run("de");
            await UntilTrue(() => sent == 4);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await Run("fr");
            var before = http.Bodies.Count;

            var back = await Run("de");

            Assert.Equal(before + 5, http.Bodies.Count);
            Assert.Equal(Satz(1, 2, 3, 13, 14, 15, 16, 17), back.Entry.Output);
            Assert.Equal(["de", "fr"], history.Entries.Select(e => e.To));
            Assert.Equal(16 * 0.015, history.TotalSpent, 9);
        });
    }

    [Fact]
    public Task Costs_ClearedInputThenAnotherLongText_KeepsThePartsOfAStoppedRun()
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, http, _) =>
        {
            var (vm, history, _) = start();
            vm.InputText = EightParts;
            var run = vm.TranslateAsync();
            await UntilTrue(() => sent == 4);
            vm.ClearAllCommand.Execute(null);
            await run;
            await Translate(vm, OtherLongText);
            var before = http.Bodies.Count;

            await Translate(vm, EightParts);

            Assert.Equal(before + 5, http.Bodies.Count);
            Assert.Equal(Satz(1, 2, 3, 8, 9, 10, 11, 12), vm.OutputText);
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(11 * 0.015, history.TotalSpent, 9);
        });
    }

    [Fact]
    public Task Costs_TextEditedDuringARun_AddsNoEntryForTheOlderVersion()
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, _, _) =>
        {
            var (_, history, coordinator) = start();
            Task<TranslationOutcome> Run(string text) => coordinator.TranslateAsync(text, "en", "de", QualityTier.Standard, _ => { });
            var older = Run(EightParts);
            await UntilTrue(() => sent == 4);
            var edited = EightParts.Replace("number 2", "number two");

            await Run(edited);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older);
            Assert.Equal(edited, Assert.Single(history.Entries).Source);
            Assert.Equal(9 * 0.015, history.TotalSpent, 9);
        });
    }

    [Fact]
    public Task Costs_AnotherTextWithOneSharedParagraph_KeepsThePartsOfAStoppedRun()
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, _, _) =>
        {
            var (_, history, coordinator) = start();
            var run = coordinator.TranslateAsync(EightParts, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => sent == 4);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            var other = "Sentence number 1 of the long text.\n\n" + OtherLongText;

            await coordinator.TranslateAsync(other, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal([other, EightParts], history.Entries.Select(e => e.Source));
        });
    }

    [Theory]
    [InlineData("cleared")] // the history is cleared between Stop and the other text
    [InlineData("private")]
    public Task Costs_StoppedRunThatMustNotBeStored_LeavesOnlyItsCost(string why)
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, _, _) =>
        {
            var (_, history, coordinator) = start();
            var run = coordinator.TranslateAsync(EightParts, "en", "de", QualityTier.Standard, _ => { }, saveToHistory: why != "private");
            await UntilTrue(() => sent == 4);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            if (why == "cleared") history.Clear();

            await coordinator.TranslateAsync(OtherLongText, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal(OtherLongText, Assert.Single(history.Entries).Source);
            Assert.Equal(6 * 0.015, history.TotalSpent, 9);
        });
    }

    [Fact]
    public Task Costs_SameTextRetry_RetranslatesIncompleteChunk()
    {
        var attempt = 0;
        return WithCosts(
            (body, _) =>
            {
                var n = ++attempt;
                if (n == 1) return Task.FromResult(TextAnswer("short.")); // chunk 0 is too short (>300c source)!
                if (n == 2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                return Task.FromResult(TextAnswer(LongParagraph));
            },
            async (vm, http, _, _, coordinator) =>
            {
                coordinator.MaxChunkChars = 500;
                var text = $"One. {LongParagraph}\n\nTwo. {LongParagraph}\n\nThree. {LongParagraph}";
                await Translate(vm, text);
                Assert.True(vm.IsError);
                var beforeRetry = http.Bodies.Count;

                await Translate(vm, text);

                Assert.False(vm.IsError);
                // Chunk 0 was too short so it must be re-translated (all 3 chunks sent, not just 2)!
                Assert.Equal(beforeRetry + 3, http.Bodies.Count);
                Assert.Contains("One.", SourceOf(http.Bodies[beforeRetry]));
                Assert.DoesNotContain("short.", vm.OutputText);
            }, s => { s.Transliteration = false; s.ChunkThreshold = 500; });
    }

    [Fact]
    public Task Costs_MidRunTemperatureAndMaxTokensChange_DoesNotLeakIntoRemainingChunks()
    {
        AppSettings? live = null;
        var sent = 0;
        return WithCosts(
            (body, _) =>
            {
                if (++sent == 1)
                {
                    live!.Temperature = 0.9;
                    live!.MaxTokens = 999;
                }
                return Task.FromResult(TextAnswer($"Satz{sent}."));
            },
            async (vm, http, _, _, _) =>
            {
                await Translate(vm, LongText);
                Assert.Equal(3, http.Bodies.Count);
                foreach (var body in http.Bodies)
                {
                    using var doc = JsonDocument.Parse(body);
                    Assert.Equal(0.2, doc.RootElement.GetProperty("temperature").GetDouble(), 3);
                    Assert.Equal(1234, doc.RootElement.GetProperty("max_tokens").GetInt32());
                }
            },
            s =>
            {
                live = s;
                s.Transliteration = false;
                Chunked(s);
                s.Temperature = 0.2;
                s.MaxTokens = 1234;
            });
    }

    [Fact]
    public Task Costs_DeletingUnrelatedEntryDuringLongRun_StillSavesPaidPartsOnLeaving()
    {
        var sent = 0;
        return WithRestarts(HangingFourth(() => sent++), async (start, _, _) =>
        {
            var (_, history, coordinator) = start();
            var unrelated = new HistoryEntry { From = "en", To = "de", Source = "Unrelated", Output = "Unverbunden", OriginalOutput = "Unverbunden" };
            history.Add(unrelated);

            var run = coordinator.TranslateAsync(EightParts, "en", "de", QualityTier.Standard, _ => { });
            await UntilTrue(() => sent == 4);
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            // Deleting an unrelated history entry must NOT prevent EightParts's paid parts from being saved
            history.Remove([unrelated]);

            await coordinator.TranslateAsync(OtherLongText, "en", "de", QualityTier.Standard, _ => { });

            Assert.Equal([OtherLongText, EightParts], history.Entries.Select(e => e.Source));
        });
    }

    [Fact]
    public async Task Costs_ConcurrentDisposeAndCancel_NeverDoubleCountsSpend()
    {
        for (var iter = 0; iter < 25; iter++)
        {
            var sent = 0;
            var hitThird = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dir = Path.Combine(Path.GetTempPath(), "hakata-race-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(dir);
            try
            {
                var provider = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "cheap" };
                provider.SetPrice("cheap", 1, 1);
                var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de", Providers = [provider], Transliteration = false, ChunkThreshold = 40 };
                using var history = new History(dir);
                using var handler = new CostsHandler(async (_, ct) =>
                {
                    var n = Interlocked.Increment(ref sent);
                    if (n == 3)
                    {
                        hitThird.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return SseAnswer(Delta($"Satz{n}.") + Stop + UsageLine(10_000, 5_000) + Done);
                });
                using var http = new HttpClient(handler);
                var api = new OpenAiCompatibleProvider(http, settings);
                using var coordinator = new TranslationCoordinator(api, settings, history) { MaxChunkChars = 40 };

                var run = coordinator.TranslateAsync(LongText, "en", "de", QualityTier.Standard, _ => { });
                await WithTimeout(hitThird.Task, "chunk 3");
                // Race Dispose() concurrently with cancel/unwind
                var disposeTask = Task.Run(coordinator.Dispose, TestContext.Current.CancellationToken);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                await disposeTask;

                // Exactly 2 chunks completed: 2 * (10,000 + 5,000) tokens at $1/M = $0.030
                Assert.Equal(0.03, history.TotalSpent, 9);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
