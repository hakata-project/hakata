using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    [Fact]
    public void ViewModelCases()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            TargetLang = "de",
            Options = new TranslationOptions { Complexity = Complexity.Complex, Style = Style.Creative },
        };
        var history = new History(dir);
        using var http = new HttpClient();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history);
        var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
            new OpenAiCompatibleProvider(http, settings), new MicrophoneRecorder(), new FakePlayer());

        vm.InputText = "hello";
        Assert.True(vm.CharCount == "5 characters" && !vm.InputHintVisible, "viewmodel: char count follows the input");
        vm.InputText = "a";
        Assert.True(vm.CharCount == "1 character", "viewmodel: one character stays singular");
        vm.InputText = "";
        Assert.True(vm.CharCount == "0 characters" && vm.InputHintVisible, "viewmodel: empty input shows the hint");

        Assert.True(vm.Chrome.ComplexityIndex == (int)Complexity.Complex && vm.Chrome.StyleIndex == (int)Style.Creative,
            "viewmodel: options initialise from the stored settings");
        vm.Chrome.ComplexityIndex = (int)Complexity.Simple;
        Assert.True(settings.Options.Complexity == Complexity.Simple, "viewmodel: option change is persisted");

        // a plain-HTTP speech/sound endpoint carries the bearer key in the clear: the hint says so
        var svm = new SettingsViewModel(new SettingsService(new AppSettings()));
        svm.SpeechUrl = "http://gateway.internal/v1/audio";
        Assert.True(svm.SpeechUrlHint.Contains("unencrypted"), "settings: a plain-HTTP speech URL warns about the key");
        svm.SoundUrl = "https://gateway.internal/v1/audio";
        Assert.True(!svm.SoundUrlHint.Contains("unencrypted"), "settings: an HTTPS sound URL stays unwarned");

        history.Add(new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" });
        history.Add(new HistoryEntry { From = "auto", To = "fr", Source = "world", Output = "monde", Favorite = true });
        vm.History.Refresh();
        Assert.True(vm.History.Entries.Count == 2 && !vm.History.IsEmpty, "viewmodel: history lists every entry");
        vm.History.ShowFavoritesCommand.Execute(null);
        Assert.True(vm.History.Entries.Count == 1 && vm.History.Entries[0].Favorite && vm.History.IsFavoritesFilter,
            "viewmodel: favorites filter drops the rest");
        vm.History.ShowAllCommand.Execute(null);
        Assert.True(vm.History.Entries.Count == 2 && vm.History.IsAllFilter, "viewmodel: all-entries filter restores the list");

        Assert.True(!vm.ExtrasEnabled, "viewmodel: extras disabled before a translation");
        vm.OutputText = "hallo";
        Assert.True(vm.ExtrasEnabled, "viewmodel: extras enabled once there is output");
        vm.Detected = "Detected (German)";
        vm.InputText = "new text";
        Assert.True(vm.Detected.Length == 0, "viewmodel: editing the source drops the stale detection");
        Assert.True(vm.IsStale && !vm.ExtrasEnabled, "viewmodel: editing the source marks the output stale and disables extras");
        Assert.True(vm.StatusDisplay.Contains("Ctrl+Enter"), "viewmodel: the status line points at retranslation while stale");
        vm.IsStale = false;
        vm.InputText = new string('a', 20001);
        Assert.True(vm.IsLongInput, "viewmodel: long input is flagged");
        vm.InputText = new string('a', 4001);
        Assert.False(vm.IsLongInput, "viewmodel: a cloud model takes this text whole");
        settings.Providers = [new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", Model = "m" }];
        Assert.True(vm.IsLongInput, "viewmodel: a local model gets it in parts");

        var partial = coordinator.Commit("hi", "halb", "en", "de");
        Assert.True(history.Entries[0] == partial && partial.Output == "halb", "viewmodel: cancelled run keeps its partial output");
        try { Directory.Delete(dir, true); } catch (Exception) { }

        // a key travels as a bearer header: an http endpoint sends it in the clear, and the row says so (except localhost)
        var dialog = new SettingsViewModel(new SettingsService(new AppSettings()), http);
        var row = dialog.Providers.Rows[0];
        row.BaseUrl = "http://api.example/v1";
        Assert.True(row.HttpWarn.Length > 0, "settings: an http provider is flagged");
        row.BaseUrl = "http://localhost:11434/v1";
        Assert.True(row.HttpWarn.Length == 0, "settings: a local http provider is exempt");
        row.BaseUrl = "https://api.example/v1";
        Assert.True(row.HttpWarn.Length == 0, "settings: an https provider is not flagged");
    }

    [Fact]
    public async Task PricedRun()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n",
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n",
                "data: [DONE]\n\n");
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history);
        try
        {
            var outcome = await coordinator.TranslateAsync("Hello", "en", "de", QualityTier.Standard, _ => { });
            Assert.True(outcome.Usage is { PromptTokens: 1000, CompletionTokens: 500 }, "priced run: reported usage is kept");
            Assert.True(Math.Abs(outcome.Entry.Cost - 0.0105) < 0.000001, $"priced run: cost is 1000×3 + 500×15 per 1M ({outcome.Entry.Cost})");
            Assert.True(outcome.Entry.CostLabel == "~$0.0105", "priced run: the history row carries its own cost");
            Assert.True(history.Entries[0].PromptTokens == 1000 && history.Entries[0].CompletionTokens == 500,
                "priced run: token counts are stored with the entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>A provider that states its own bill (usage.cost) wins over the token×price math,
    /// streamed and non-streamed alike.</summary>
    [Fact]
    public async Task ReportedCostWins()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                string req;
                using (var sr = new StreamReader(ctx.Request.InputStream)) req = await sr.ReadToEndAsync();
                if (req.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500,\"cost\":0.0042}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    w.Close();
                }
                else
                {
                    ctx.Response.ContentType = "application/json";
                    var body = "{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"de\\\"}\"}}],\"usage\":{" +
                               "\"prompt_tokens\":10,\"completion_tokens\":2,\"cost\":0.0042}}";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                    ctx.Response.Close();
                }
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var coordinator = new TranslationCoordinator(provider, settings, history);
        try
        {
            var outcome = await coordinator.TranslateAsync("Hello", "en", "de", QualityTier.Standard, _ => { });
            Assert.True(Math.Abs(outcome.Entry.Cost - 0.0042) < 1e-9,
                $"reported cost: the streamed usage.cost beats the token math ({outcome.Entry.Cost})");
            Assert.True(outcome.Entry.CostLabel == "~$0.0042", "reported cost: the history row carries the reported money");
            Assert.True(outcome.Usage.PromptTokens == 1000 && outcome.Usage.CompletionTokens == 500,
                "reported cost: the reported counters are kept beside the cost");

            TokenUsage? seen = null;
            await provider.DetectAsync("こんにちは", TestContext.Current.CancellationToken, u => seen = u);
            Assert.True(seen is { ReportedCost: 0.0042 }, $"reported cost: a non-streaming usage.cost rides the usage ({seen})");
            Assert.True(seen is not null && Pricing.Cost(seen, 3, 15) == 0.0042,
                "reported cost: pricing uses the reported amount over the token math");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>#0033: the label renders the stored Cost (authoritative - it includes speech and
    /// reported usage.cost), never a tokens×prices recomputation; the cost shows iff Cost > 0.</summary>
    [Fact]
    public void UsageLabelFallback()
    {
        var old = new HistoryEntry { PromptTokens = 1000, CompletionTokens = 500, Cost = 0.0105 };
        Assert.True(old.UsageLabel == "↑1000 ↓500 tokens · ~$0.0105",
            $"usage label: an old entry shows its frozen cost ('{old.UsageLabel}')");

        // the stored cost wins even when prices are recorded; the prices stay persisted for the record
        var priced = new HistoryEntry { PromptTokens = 1000, CompletionTokens = 500, Cost = 0.5, InputPricePerMTok = 3, OutputPricePerMTok = 15 };
        Assert.True(priced.UsageLabel.EndsWith("~$0.5000"),
            $"usage label: a priced entry shows its frozen cost, not the token math ('{priced.UsageLabel}')");

        var tokens = new HistoryEntry { PromptTokens = 12, CompletionTokens = 7 };
        Assert.True(tokens.UsageLabel == "↑12 ↓7 tokens" && !tokens.UsageLabel.Contains('$'),
            $"usage label: no cost, tokens only ('{tokens.UsageLabel}')");
    }

    /// <summary>Detect, alternatives, insights and transliteration are requests too: they land on the bill.</summary>
    [Fact]
    public async Task ExtraCosts()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        // the romanisation starts by itself after the translation; its answer waits until the cost without it is checked
        var romanisationMayAnswer = new TaskCompletionSource();

        // streams answer the translation; everything else gets a JSON body that carries its own usage
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var ctx = await listener.GetContextAsync();
                string body;
                using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
                if (body.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                    continue;
                }
                var usage = "\"prompt_tokens\":10,\"completion_tokens\":2";
                string content;
                if (body.Contains("Identify the language"))
                    content = "{\\\"iso\\\":\\\"ja\\\",\\\"label\\\":\\\"Japanese\\\",\\\"is_mixed\\\":false}";
                else if (body.Contains("alternative translations"))
                {
                    usage = "\"prompt_tokens\":200,\"completion_tokens\":100";
                    content = "{\\\"original_description\\\":\\\"plain\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"Hi\\\",\\\"explanation\\\":\\\"shorter\\\"}]}";
                }
                else if (body.Contains("carry nuance"))
                {
                    usage = "\"prompt_tokens\":300,\"completion_tokens\":200";
                    content = "{\\\"insights\\\":[{\\\"word\\\":\\\"こんにちは\\\",\\\"kind\\\":\\\"greeting\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"hi\\\",\\\"explanation\\\":\\\"casual\\\"}]}]}";
                }
                else // the romanisation answer
                {
                    await romanisationMayAnswer.Task;
                    usage = "\"prompt_tokens\":50,\"completion_tokens\":30";
                    content = "{\\\"source\\\":\\\"konnichiwa\\\",\\\"translation\\\":\\\"hello\\\"}";
                }
                ctx.Response.ContentType = "application/json";
                var json = "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}],\"usage\":{" + usage + "}}";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
            SourceLang = "auto",
            TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            // provider level: a complete answer reports the provider's own counters, not an estimate
            TokenUsage? seen = null;
            await provider.DetectAsync("こんにちは", TestContext.Current.CancellationToken, u => seen = u);
            Assert.True(seen is { PromptTokens: 10, CompletionTokens: 2, Estimated: false },
                $"extras: a body with usage reports those tokens ({seen})");

            // a body without usage bills an estimate instead
            var (plainListener, plainUrl, _) = await StartMock("de");
            var plain = new OpenAiCompatibleProvider(new HttpClient(),
                new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = plainUrl, Model = "mock" }] });
            TokenUsage? est = null;
            await plain.DetectAsync("Hello", TestContext.Current.CancellationToken, u => est = u);
            Assert.True(est is { Estimated: true, PromptTokens: > 0, CompletionTokens: > 0 },
                $"extras: a body without usage is estimated ({est})");
            plainListener.Stop();

            // VM level: detect + run + all three extras land on the same entry's bill
            var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
            // Use an ambiguous 2-letter non-Latin input so DetectAsync runs (local detector defers) and transliteration still applies.
            vm.InputText = "йц";
            await vm.TranslateAsync();
            var entry = vm.History.Current;
            Assert.True(!vm.IsStale, "stale: a finished run is fresh");
            vm.InputText = "йц!";
            Assert.True(vm.IsStale && !vm.ExtrasEnabled, "stale: adding a letter marks the output stale");
            vm.InputText = "йц";
            Assert.True(!vm.IsStale && vm.ExtrasEnabled && vm.StatusDisplay.Contains("Done"),
                "stale: deleting the letter back to the translated source clears the flag");
            // detect 10/2 (0.00006) rides the entry that also carries the run's 1000/500 (0.0105)
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01056) < 0.000001,
                $"extras: the detect cost rides the new entry ({entry?.Cost})");
            romanisationMayAnswer.SetResult();
            // #0033: the footer re-renders from the entry after every paid action; the fire-and-forget
            // transliteration may land in between, so wait for every tracked request and then poll
            await vm.WhenIdleAsync(); // the transliteration is tracked too, so the entry's bill is settled here
            for (var i = 0; i < 50 && entry is not null && vm.Usage.UsageLabel != entry.UsageLabel; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel,
                $"extras: the footer mirrors the current entry after the run ('{vm.Usage.UsageLabel}')");
            // transliteration is fire-and-forget and may already have landed (the poll above can take
            // a second), so assert against the entry's current cost, not the run-only ~$0.0106 - the
            // exact post-transliteration numbers are pinned by the checks below
            Assert.True(entry is not null && vm.Usage.UsageLabel.Contains(Pricing.CostLabel(entry.Cost)),
                $"extras: the footer carries the entry's cost ('{vm.Usage.UsageLabel}')");

            // the transliteration runs beside the finished run: wait for it before the stepwise extras
            for (var i = 0; i < 60 && !vm.HasTranslitTarget; i++) await Task.Delay(50, TestContext.Current.CancellationToken); // 50/30 = 0.0006
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01116) < 0.000001,
                $"extras: transliteration adds its cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0112"),
                $"extras: the footer follows the entry after transliteration ('{vm.Usage.UsageLabel}')");
            // detect 10/2 rode the run's 1000/500, translit added 50/30 - both at the run's frozen prices
            Assert.True(entry is { PromptTokens: 1060, CompletionTokens: 532, InputPricePerMTok: 3, OutputPricePerMTok: 15, UsageEstimated: false },
                $"extras: detect and transliteration tokens ride the entry, at the run's prices ({entry?.PromptTokens}/{entry?.CompletionTokens})");

            await vm.AlternativesAsync(); // 200/100 = 0.0021
            Assert.True(entry is not null && entry.AlternativesDescription == "plain"
                && entry.Alternatives is [{ Text: "Hi", Explanation: "shorter" }],
                "extras: alternatives are stored on the entry");
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01326) < 0.000001,
                $"extras: alternatives add their cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0133"),
                $"extras: the footer follows the entry after alternatives ('{vm.Usage.UsageLabel}')");
            Assert.True(entry is { PromptTokens: 1260, CompletionTokens: 632 },
                $"extras: alternatives add their tokens ({entry?.PromptTokens}/{entry?.CompletionTokens})");
            await vm.InsightsAsync(); // 300/200 = 0.0039
            Assert.True(entry is not null && entry.Insights is [{ Word: "こんにちは", Kind: "greeting" }]
                && entry.Insights[0].Alternatives is [{ Text: "hi" }],
                "extras: insights are stored on the entry");
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01716) < 0.000001,
                $"extras: insights add their cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0172"),
                $"extras: the footer follows the entry after insights ('{vm.Usage.UsageLabel}')");
            Assert.True(entry is { PromptTokens: 1560, CompletionTokens: 832 },
                $"extras: insights add their tokens ({entry?.PromptTokens}/{entry?.CompletionTokens})");
            Assert.True(entry is not null && entry.UsageLabel.EndsWith(entry.CostLabel),
                $"extras: the entry's usage label ends with its own frozen cost ('{entry?.UsageLabel}')");
            Assert.True(vm.History.SpendLabel.Contains("0.0172"),
                $"extras: the spend label carries the total ('{vm.History.SpendLabel}')");

            // the stored extras survive a reload and a restore shows them without a new request
            var reloaded = new History(dir);
            reloaded.Load();
            var persisted = reloaded.Entries.FirstOrDefault(e => e.Id == entry?.Id);
            Assert.True(persisted is { Alternatives.Count: 1, Insights.Count: 1 }
                && persisted.Alternatives[0].Text == "Hi" && persisted.Insights[0].Word == "こんにちは",
                "extras: stored alternatives and insights survive a reload");
            vm.History.SelectedEntry = persisted; // restore fires on selection change
            Assert.True(vm.AlternativesVisible && vm.Alternatives.Count == 1 && vm.AlternativesDescription == "plain",
                $"extras: a restore shows the stored alternatives ('{vm.AlternativesDescription}')");
            Assert.True(!vm.InsightsVisible && vm.HasCachedInsightsIndicator && vm.Insights.Count == 1 && vm.Insights[0].Alternatives[0].Text == "hi",
                "extras: a restore quietly loads stored insights for inline underlines without auto-opening the card");

            // closing a panel hides it locally while keeping paid extras stored on the entry and in SQLite
            vm.History.Current = entry; // reference-compared: the reloaded copy must not swallow the switch
            vm.CloseAlternativesCommand.Execute(null);
            Assert.True(!vm.AlternativesVisible && entry is { Alternatives.Count: 1, AlternativesDescription: "plain" },
                "extras: closing the alternatives panel hides it without erasing saved alternatives");
            vm.InsightsVisible = true;
            vm.CloseInsightsCommand.Execute(null);
            Assert.True(!vm.InsightsVisible && entry is { Insights.Count: 1 },
                "extras: closing the insights panel hides it without erasing saved insights");
            var again = new History(dir);
            again.Load();
            Assert.True(again.Entries.FirstOrDefault(e => e.Id == entry?.Id) is { Alternatives.Count: 1, Insights.Count: 1 },
                "extras: closed panels stay stored in history");

            // the setting keeps new extras off the history entirely while still showing them
            settings.SaveExtras = false;
            var vm2 = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
            vm2.InputText = "こんにちは";
            await vm2.TranslateAsync();
            var entry2 = vm2.History.Current;
            await vm2.AlternativesAsync();
            await vm2.InsightsAsync();
            Assert.True(entry2 is { Alternatives.Count: 0, Insights.Count: 0 } && vm2.AlternativesVisible && vm2.InsightsVisible,
                "extras: with keeping off, extras show on screen but stay off the entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>An extras request started for one entry bills that entry even when another entry is
    /// restored while the request is in flight; the restored entry keeps its own bill and its panes.</summary>
    [Fact]
    public async Task ExtrasBillTheCapturedEntry()
    {
        var prefix = LocalPrefix();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (true)
            {
                var ctx = await listener.GetContextAsync();
                string body;
                using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
                if (body.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"hallo\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                    continue;
                }
                string usage;
                string content;
                if (body.Contains("alternative translations"))
                {
                    await gate.Task; // hold the request until the test has restored another entry
                    usage = "\"prompt_tokens\":200,\"completion_tokens\":100";
                    content = "{\\\"original_description\\\":\\\"plain\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"Hi\\\",\\\"explanation\\\":\\\"shorter\\\"}]}";
                }
                else // the romanisation answer, nothing to bill
                {
                    usage = "\"prompt_tokens\":0,\"completion_tokens\":0";
                    content = "{\\\"source\\\":\\\"\\\",\\\"translation\\\":\\\"\\\"}";
                }
                ctx.Response.ContentType = "application/json";
                var json = "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}],\"usage\":{" + usage + "}}";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
            SourceLang = "en",
            TargetLang = "de",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var coordinator = new TranslationCoordinator(provider, settings, history);
        try
        {
            var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, provider, new FakeRecorder(), new FakePlayer());
            vm.InputText = "hello";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync(); // the fire-and-forget transliteration is tracked too
            var entry = vm.History.Current;
            Assert.True(entry is not null && entry.Cost > 0.0105 - 0.000001,
                $"extras entry: the run's own bill ({entry?.Cost})");
            var other = coordinator.Commit("bye", "tschuess", "en", "de");
            vm.History.Refresh();
            var runCost = entry!.Cost;
            var otherCost = other.Cost;

            var request = vm.AlternativesAsync(); // 200/100 = 0.0021 at the run's frozen prices
            await Task.Delay(150, TestContext.Current.CancellationToken); // the request is in flight, blocked on the mock's gate
            vm.History.SelectedEntry = other; // restore another entry mid-flight
            gate.SetResult();
            await request;

            Assert.True(Math.Abs(entry.Cost - (runCost + 0.0021)) < 0.000001,
                $"extras entry: a mid-flight restore still bills the captured entry ({entry.Cost} vs {runCost}+0.0021)");
            Assert.True(Math.Abs(other.Cost - otherCost) < 0.000001,
                $"extras entry: the restored entry keeps its own bill ({other.Cost})");
            Assert.True(entry.Alternatives is [{ Text: "Hi", Explanation: "shorter" }],
                "extras entry: the alternatives are stored on the captured entry");
            Assert.True(vm.Alternatives.Count == 0 && !vm.AlternativesVisible,
                "extras entry: the restored entry's panes are not overwritten");
            Assert.True(vm.Usage.UsageLabel == other.UsageLabel,
                $"extras entry: the footer still mirrors the restored entry ('{vm.Usage.UsageLabel}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// The eraser empties the source and the translation it produced. A chunk or a romanisation that was
    /// still in flight must not repaint the cleared panes afterwards.
    /// </summary>
    [Fact]
    public async Task ClearDropsResults()
    {
        var prefix = LocalPrefix();


        using var listener = StartMock(prefix, async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
            // a streaming request is a translation, anything else is the romanisation that follows it
            if (body.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                try
                {
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                    await w.FlushAsync();
                    // the slow route holds the last chunk back until after the clear, and keeps the
                    // first two long enough apart for the coalescer to flush them
                    if (path.StartsWith("/slow/", StringComparison.Ordinal))
                    {
                        await Task.Delay(200);
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                        await w.FlushAsync();
                        await Task.Delay(900);
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"!\"}}]}\n\n");
                    }
                    else
                    {
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                    }
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                }
                catch (Exception) { /* the client hung up: the clear dropped the run */ }
                return;
            }

            // the romanisation answer is held back so the clear lands while it is in flight
            await Task.Delay(600);
            ctx.Response.ContentType = "application/json";
            const string answer = "{\\\"source\\\":\\\"konnichiwa sekai\\\",\\\"translation\\\":\\\"hello world\\\"}";
            var json = "{\"choices\":[{\"message\":{\"content\":\"" + answer + "\"}}]}";
            try { await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json)); }
            catch (Exception) { /* the client hung up */ }
            ctx.Response.Close();
        }, "clear: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            // the baseline: a finished run carries its romanisation on both panes
            vm.InputText = "こんにちは世界";
            await vm.TranslateAsync();
            for (var i = 0; i < 60 && !vm.HasTranslitTarget; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "Hallo Welt" && vm.HasTranslitSource && vm.HasTranslitTarget,
                $"clear: a finished run shows its transliteration ('{vm.TranslitSource}' / '{vm.TranslitTarget}')");

            // the entry keeps it: restoring from history brings the line back instead of paying again
            vm.History.SelectedEntry = vm.History.Current;
            Assert.True(vm.HasTranslitSource && vm.TranslitTarget == "hello world",
                $"translit: a restored entry shows its saved romanisation ('{vm.TranslitTarget}')");
            Assert.True(vm.History.Current?.TranslitTarget == "hello world",
                "translit: the finished entry stores its romanisation");

            vm.ClearInputCommand.Execute(null);
            Assert.True(vm.InputText == "" && vm.OutputText == "" && !vm.HasTranslitSource && !vm.HasTranslitTarget,
                $"clear: the eraser empties the source, the translation and both transliterations ('{vm.OutputText}')");

            // the romanisation of the next run is still in flight when the clear lands
            vm.InputText = "こんにちは世界";
            await vm.TranslateAsync();
            vm.ClearInputCommand.Execute(null);
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "" && !vm.HasTranslitSource && !vm.HasTranslitTarget,
                $"clear: a romanisation in flight does not repaint the cleared panes ('{vm.TranslitTarget}')");

            // the same for a run that is still streaming: its remaining chunks belong to the erased text
            settings.Providers[0].BaseUrl = prefix + "slow";
            vm.InputText = "こんにちは世界";
            var running = vm.TranslateAsync();
            // generous budget: the first chunk must survive server delay + coalescer flush on a loaded machine
            for (var i = 0; i < 300 && vm.OutputText.Length == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            // the second chunk is painted only with the next one when both arrive within the coalescing window
            Assert.True(vm.OutputText is "Hallo" or "Hallo Welt", $"clear: the run streams into the pane first ('{vm.OutputText}')");
            vm.ClearInputCommand.Execute(null);
            await running;
            await Task.Delay(1200, TestContext.Current.CancellationToken);
            Assert.True(vm.InputText == "" && vm.OutputText == "" && !vm.IsBusy,
                $"clear: a chunk still in flight stays out of the cleared panes ('{vm.OutputText}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Restoring a history entry while a run is still streaming takes the panes away from it: its
    /// remaining chunks, status and romanisation belong to the replaced text, not the restored one.
    /// </summary>
    [Fact]
    public async Task RestoreKeepsInFlightRun()
    {
        var prefix = LocalPrefix();


        // the stream sends one chunk, then holds the rest until the test releases it
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = StartMock(prefix, async ctx =>
        {
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
            if (!body.Contains("\"stream\":true", StringComparison.Ordinal)) { ctx.Response.Close(); return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
            try
            {
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                await w.FlushAsync();
                // a gap long enough for the coalescer to flush the first chunk into the pane
                await Task.Delay(200);
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                await w.FlushAsync();
                await gate.Task; // the restore lands while the rest of the stream is held back
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"!\"}}]}\n\n");
                await w.WriteAsync("data: [DONE]\n\n");
                await w.FlushAsync();
                w.Close();
            }
            catch (Exception) { /* the client hung up */ }
        }, "restore: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        var pre = new HistoryEntry { Source = "Guten Tag", Output = "Good day", From = "ja", To = "en" };
        history.Add(pre);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http, history);
        try
        {
            vm.InputText = "こんにちは世界";
            var task = vm.TranslateAsync();
            // generous budget: the first chunk must survive server delay + coalescer flush on a loaded machine
            for (var i = 0; i < 300 && vm.OutputText.Length == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            // the second chunk is painted only with the next one when both arrive within the coalescing window
            Assert.True(vm.OutputText is "Hallo" or "Hallo Welt", $"restore: the run streams its first chunks in ('{vm.OutputText}')");

            vm.History.SelectedEntry = pre; // the restore takes the panes, but must not cancel the run
            Assert.True(vm.OutputText == "Good day", "restore: the panes switch to the restored entry");
            Assert.True(vm.IsBusy, "restore: the in-flight run keeps the busy flag set");
            gate.TrySetResult(); // the late chunks and DONE arrive now, after the panes changed hands
            await task;
            Assert.True(!vm.IsBusy, "restore: the finished run leaves the busy flag clear");
            Assert.True(history.Entries.Any(e => e.Source == "こんにちは世界" && e.Output == "Hallo Welt!"),
                "restore: the finished run lands in the history list");
            await Task.Delay(1200, TestContext.Current.CancellationToken); // give any late chunk or romanisation the chance to misfire
            Assert.True(vm.OutputText == "Good day", $"restore: a late chunk does not repaint the restored panes ('{vm.OutputText}')");
            Assert.True(vm.History.Current == pre, "restore: the panel stays on the restored entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Restoring an entry loads its frozen usage (tokens plus the prices of that run) into the footer,
    /// not the prices that are live by now.
    /// </summary>
    [Fact]
    public async Task RestoreLoadsUsageIntoFooter()
    {
        var prefix = LocalPrefix();


        using var listener = StartMock(prefix, async ctx =>
        {
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n",
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n",
                "data: [DONE]\n\n");
        }, "restore usage: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3, OutputPricePerMTok = 15,
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            vm.InputText = "こんにちは";
            await vm.TranslateAsync();
            var entry = vm.History.Current;
            Assert.True(entry is { PromptTokens: 1000, CompletionTokens: 500, Cost: > 0 },
                $"restore usage: the entry carries the run's usage and cost ({entry?.PromptTokens}/{entry?.CompletionTokens}, {entry?.Cost})");

            settings.InputPricePerMTok = 30; // the live price moves after the run: the restore must not follow it
            vm.History.SelectedEntry = entry;
            Assert.True(vm.History.Current == entry, "restore usage: the restored entry is current");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel,
                $"restore usage: the footer shows the entry's frozen usage ('{vm.Usage.UsageLabel}')");
            Assert.True(vm.Usage.UsageLabel.Contains("0.0105"),
                $"restore usage: the footer label carries the frozen cost ('{vm.Usage.UsageLabel}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    // the settings profiles tab VM: the row markers (launch default vs running here) and the
    // delete refusals must carry a reason - "set B as default, still running in A, can't remove A"
    // was a silent dead end before the markers were split

    [Fact]
    public async Task TranslateViewModelErrorResetsOnNormalStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            TargetLang = "de",
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
        };
        var history = new History(dir);
        using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "translate boom"));
        var provider = new OpenAiCompatibleProvider(http, settings);
        var vm = new TranslateViewModel(new SettingsService(settings), history,
            new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
        try
        {
            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.True(vm.IsError, "error reset: failed translation sets IsError");
            Assert.True(!string.IsNullOrEmpty(vm.StatusDetail), "error reset: failed translation sets StatusDetail");

            // a subsequent non-error status must clear IsError and StatusDetail
            vm.InputText = "";
            await vm.TranslateAsync();
            Assert.True(vm.Status == "Nothing to translate", $"error reset: got status '{vm.Status}'");
            Assert.True(!vm.IsError, "error reset: Nothing to translate clears IsError");
            Assert.True(vm.StatusDetail is null, "error reset: Nothing to translate clears StatusDetail");
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task TranslateViewModelEscapeWhenIdleDoesNotHandleKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider,
                new FakeRecorder(), new FakePlayer());

            var handled = await vm.HandleShortcutAsync(ShortcutKey.Escape, ctrl: false, shift: false);

            Assert.False(handled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CanSpeakStaysEnabledWhileSpeakingWhenSourceBecomesStale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;
            Assert.True(vm.ExtrasEnabled);
            Assert.True(vm.CanSpeak);

            vm.Speak.IsSpeaking = true;
            vm.IsStale = true;
            Assert.False(vm.ExtrasEnabled);
            Assert.True(vm.CanSpeak);

            vm.Speak.IsSpeaking = false;
            Assert.False(vm.CanSpeak);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class SlowSpeechProvider(TaskCompletionSource started, TaskCompletionSource release) : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task;
            return ([1, 2, 3], "audio/mpeg", 0);
        }
    }

    [Fact]
    public async Task CancelledSpeakRenderDoesNotPlayAudio()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                SoundUrl = "https://example.test/v1/audio/speech",
                CacheSound = false,
            };
            var history = new History(dir);
            var player = new FakePlayer();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speech = new SlowSpeechProvider(started, release);
            var coordinator = new TranslationCoordinator(new BlockingStub(), settings, history);
            using var speak = new SpeakViewModel(speech, settings, player, history, () => null, () => "hello",
                _ => { }, _ => { }, (_, _) => { }, coordinator);

            var runTask = speak.ToggleCommand.ExecuteAsync(null);
            await started.Task;
            await speak.ToggleCommand.ExecuteAsync(null); // second press = Stop
            release.TrySetResult(); // provider ignores ct and returns audio anyway
            await runTask;

            Assert.Null(player.LastClip);
            Assert.False(speak.IsSpeaking);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DisposedHistoryDoesNotThrowOnLateSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var history = new History(dir);
            history.Dispose();
            history.Add(new HistoryEntry { Source = "hi", Output = "hallo" });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistoryLoadsLegacyDbWithoutOriginalOutputColumn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            using (var seed = new History(dir))
            {
                seed.Add(new HistoryEntry { Source = "hi", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" });
            }
            var dbPath = Path.Combine(dir, "history.db");
            var key = HistoryCrypto.LoadKey(dir)!;
            var plain = HistoryCrypto.Decrypt(key, File.ReadAllBytes(dbPath), HistoryCrypto.HistoryAad);
            var tmp = Path.Combine(dir, "legacy.db");
            File.WriteAllBytes(tmp, plain);
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={tmp};Pooling=false"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE \"Entries\" DROP COLUMN \"OriginalOutput\";";
                cmd.ExecuteNonQuery();
            }
            File.WriteAllBytes(dbPath, HistoryCrypto.Encrypt(key, File.ReadAllBytes(tmp), HistoryCrypto.HistoryAad));
            File.Delete(tmp);

            using var loaded = new History(dir);
            loaded.Load();
            Assert.Null(loaded.RecoveryNotice);
            Assert.Single(loaded.Entries);
            Assert.Equal("hallo", loaded.Entries[0].Output);
            Assert.Equal("", loaded.Entries[0].OriginalOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RevertingOptionsOrLanguagesBackToShownTranslationClearsStale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var preset = new TranslationPreset
            {
                Id = "formal-work",
                Name = "Formal Work",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
                SpeakerGender = Gender.Male,
                AddresseeGender = Gender.Female,
                Context = "Board meeting",
            };
            var settings = new AppSettings
            {
                Tier = QualityTier.Best,
                SourceLang = "ru",
                TargetLang = "en",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            settings.Options.Formality = Formality.Informal;
            settings.Options.Context = "Casual Developer Chat";
            settings.Options.Presets.Add(preset);

            var history = new History(dir);
            var entry = new HistoryEntry { From = "ru", To = "en", Source = "привет", Output = "hey" };
            history.Add(entry);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            // Restore establishes the shown translation snapshot (source + options + languages)
            vm.History.SelectedEntry = entry;
            Assert.False(vm.IsStale);

            // Quality tier: Best -> Basic -> Best
            vm.Chrome.SelectBasicTierCommand.Execute(null);
            Assert.True(vm.IsStale);
            vm.Chrome.SelectBestTierCommand.Execute(null);
            Assert.False(vm.IsStale);

            // Formality: Informal -> Formal -> Informal
            vm.Chrome.SetFormalityCommand.Execute(((int)Formality.Formal).ToString());
            Assert.True(vm.IsStale);
            vm.Chrome.SetFormalityCommand.Execute(((int)Formality.Informal).ToString());
            Assert.False(vm.IsStale);

            // Complexity: Standard -> Simple -> Standard
            vm.Chrome.SetComplexityCommand.Execute(((int)Complexity.Simple).ToString());
            Assert.True(vm.IsStale);
            vm.Chrome.SetComplexityCommand.Execute(((int)Complexity.Standard).ToString());
            Assert.False(vm.IsStale);

            // Style: Natural -> Creative -> Natural
            vm.Chrome.SetStyleCommand.Execute(((int)Style.Creative).ToString());
            Assert.True(vm.IsStale);
            vm.Chrome.SetStyleCommand.Execute(((int)Style.Natural).ToString());
            Assert.False(vm.IsStale);

            // Speaker & Addressee
            vm.Chrome.SpeakerIndex = (int)Gender.Male;
            Assert.True(vm.IsStale);
            vm.Chrome.SpeakerIndex = (int)Gender.Unknown;
            Assert.False(vm.IsStale);

            vm.Chrome.AddresseeIndex = (int)Gender.Female;
            Assert.True(vm.IsStale);
            vm.Chrome.AddresseeIndex = (int)Gender.Unknown;
            Assert.False(vm.IsStale);

            // Context edit and revert
            vm.Presets.Context = "Something else";
            Assert.True(vm.IsStale);
            vm.Presets.Context = "Casual Developer Chat";
            Assert.False(vm.IsStale);

            // Preset select -> clear + restore option values back to shown snapshot
            vm.Presets.SelectedPreset = preset;
            Assert.True(vm.IsStale);
            vm.Presets.ClearPresetCommand.Execute(null);
            vm.Chrome.SetFormalityCommand.Execute(((int)Formality.Informal).ToString());
            vm.Chrome.SetComplexityCommand.Execute(((int)Complexity.Standard).ToString());
            vm.Chrome.SetStyleCommand.Execute(((int)Style.Natural).ToString());
            vm.Chrome.SpeakerIndex = (int)Gender.Unknown;
            vm.Chrome.AddresseeIndex = (int)Gender.Unknown;
            Assert.False(vm.IsStale);

            // Combined: source edited back while an option is still changed must stay stale until option is reverted too
            vm.Chrome.SetFormalityCommand.Execute(((int)Formality.Formal).ToString());
            vm.InputText = "привет!";
            Assert.True(vm.IsStale);
            vm.InputText = "привет";
            Assert.True(vm.IsStale);
            vm.Chrome.SetFormalityCommand.Execute(((int)Formality.Informal).ToString());
            Assert.False(vm.IsStale);

            // Language switch and revert
            var french = vm.TargetLanguages.Find(l => l.Iso == "fr");
            var english = vm.TargetLanguages.Find(l => l.Iso == "en");
            Assert.NotNull(french);
            Assert.NotNull(english);
            vm.TargetSelected = french;
            Assert.True(vm.IsStale);
            vm.TargetSelected = english;
            Assert.False(vm.IsStale);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LockDetectedAfterTargetChangePreservesShownTargetInStaleCheck()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                SourceLang = "auto",
                TargetLang = "en",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            var stub = new EchoTranslationStub();
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(stub, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "Привет, как у тебя сегодня дела?";
            await vm.TranslateAsync();
            Assert.False(vm.IsStale);
            Assert.True(vm.LockDetectedCommand.CanExecute(null));

            // Change target away from shown English translation -> stale.
            var french = vm.TargetLanguages.Find(l => l.Iso == "fr");
            var english = vm.TargetLanguages.Find(l => l.Iso == "en");
            Assert.NotNull(french);
            Assert.NotNull(english);
            vm.TargetSelected = french;
            Assert.True(vm.IsStale);

            // Locking detected source must NOT adopt French as the shown target.
            vm.LockDetectedCommand.Execute(null);
            Assert.Equal("ru", vm.SourceSelected?.Iso);
            Assert.Equal("fr", vm.TargetSelected?.Iso);
            Assert.True(vm.IsStale);

            // Reverting target back to English clears stale; switching back to French marks stale again.
            vm.TargetSelected = english;
            Assert.False(vm.IsStale);
            vm.TargetSelected = french;
            Assert.True(vm.IsStale);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class StaticSseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
    }

    [Fact]
    public async Task SseMultiChunkUsageDoesNotOvercountAndMidStreamErrorsThrow()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
        };

        // Multi-chunk cumulative usage (e.g. Gemini OpenAI-compat): must take latest snapshot per stream, not sum every chunk.
        var multiUsageSse = string.Join("\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":1}}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":2}}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"!\"}}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":3,\"cost\":0.002}}",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":3,\"cost\":0.002}}",
            "data: [DONE]");
        using (var http = new HttpClient(new StaticSseHandler(multiUsageSse)))
        {
            var provider = new OpenAiCompatibleProvider(http, settings);
            TokenUsage? usage = null;
            var sb = new StringBuilder();
            await foreach (var delta in provider.TranslateAsync("Hi", "en", "fr", new TranslationOptions(), QualityTier.Standard,
                TestContext.Current.CancellationToken, u => usage = u))
                sb.Append(delta);
            Assert.Equal("Hello!", sb.ToString());
            Assert.NotNull(usage);
            Assert.Equal(100, usage!.PromptTokens);
            Assert.Equal(3, usage.CompletionTokens);
            Assert.Equal(0.002, usage.ReportedCost!.Value, 6);
        }

        // HTTP 200 mid-stream SSE error envelope must throw HttpRequestException.
        var sseError = "data: {\"error\":{\"message\":\"upstream rate limit exceeded\"}}\n";
        using (var http = new HttpClient(new StaticSseHandler(sseError)))
        {
            var provider = new OpenAiCompatibleProvider(http, settings);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in provider.TranslateAsync("Hi", "en", "fr", new TranslationOptions(), QualityTier.Standard,
                    TestContext.Current.CancellationToken)) { }
            });
            Assert.Contains("upstream rate limit exceeded", ex.Message, StringComparison.Ordinal);
        }

        // HTTP 200 SSE finish_reason: "error" must throw HttpRequestException.
        var finishError = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"error\"}]}\ndata: [DONE]\n";
        using (var http = new HttpClient(new StaticSseHandler(finishError)))
        {
            var provider = new OpenAiCompatibleProvider(http, settings);
            await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in provider.TranslateAsync("Hi", "en", "fr", new TranslationOptions(), QualityTier.Standard,
                    TestContext.Current.CancellationToken)) { }
            });
        }

        // Non-SSE HTTP 200 JSON error body must also throw HttpRequestException.
        var rawJsonError = "{\"error\":{\"message\":\"model overloaded\"}}";
        using (var http = new HttpClient(new StaticSseHandler(rawJsonError)))
        {
            var provider = new OpenAiCompatibleProvider(http, settings);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in provider.TranslateAsync("Hi", "en", "fr", new TranslationOptions(), QualityTier.Standard,
                    TestContext.Current.CancellationToken)) { }
            });
            Assert.Contains("model overloaded", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""Hi \ud83d""", """\ude00!""", "Hi 😀!")]
    [InlineData("""\ud83d""", """\ude00""", "😀")]
    [InlineData("""\"a\"\n\\ \/ \u00e9 \ud83d""", """\uDE00""", "\"a\"\n\\ / é 😀")] // the other escapes next to a half are read too
    [InlineData("""Hi \ud83d""", "", "Hi ")] // the second half never came
    public async Task AnEmojiSplitBetweenChunksIsPutTogether(string first, string second, string expected)
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
        };
        var sse = string.Join("\n",
            $$$"""data: {"choices":[{"delta":{"content":"{{{first}}}"}}]}""",
            $$$"""data: {"choices":[{"delta":{"content":"{{{second}}}"},"finish_reason":"stop"}]}""",
            "data: [DONE]");
        using var http = new HttpClient(new StaticSseHandler(sse));
        var provider = new OpenAiCompatibleProvider(http, settings);
        var text = new StringBuilder();
        await foreach (var delta in provider.TranslateAsync("Hi", "en", "fr", new TranslationOptions(), QualityTier.Standard,
            TestContext.Current.CancellationToken))
        {
            Assert.False(char.IsHighSurrogate(delta[^1]), "half of an emoji must not reach the screen");
            text.Append(delta);
        }
        Assert.Equal(expected, text.ToString());
    }

    [Fact]
    public void InsightMatcherMatchesMidSentenceWordsInUnspacedScripts()
    {
        var jpInsight = new WordInsight { Word = "cat", Current = "猫" };
        Assert.True(InsightMatcher.TryApplyVariant("私は猫が好きです", jpInsight, "犬", 0, 0, out var jpUpdated));
        Assert.Equal("私は犬が好きです", jpUpdated.UpdatedText);

        var thInsight = new WordInsight { Word = "hello", Current = "สวัสดี" };
        Assert.True(InsightMatcher.TryApplyVariant("ครับสวัสดีครับ", thInsight, "หวัดดี", 0, 0, out var thUpdated));
        Assert.Equal("ครับหวัดดีครับ", thUpdated.UpdatedText);

        // Latin word-boundary guard remains intact.
        var enInsight = new WordInsight { Word = "cat", Current = "cat" };
        Assert.False(InsightMatcher.TryApplyVariant("category", enInsight, "dog", 0, 0, out _));
    }

    [Fact]
    public void NeedsRomanisationSkipsVietnameseAndSurrogatePairsStayIntact()
    {
        Assert.False(TextRules.NeedsRomanisation("Tiếng Việt có dấu ế ệ ộ ả ữ"));
        Assert.False(TextRules.NeedsRomanisation("Große Straße"));
        Assert.True(TextRules.NeedsRomanisation("Ελληνικά"));
        Assert.True(TextRules.NeedsRomanisation("日本語"));

        // TextDiff must not split astral emoji sharing a high surrogate into broken lone surrogates.
        var diff = TextDiff.Compute("Hello 😀", "Hello 😁");
        foreach (var seg in diff)
        {
            for (var i = 0; i < seg.Text.Length; i++)
            {
                if (char.IsHighSurrogate(seg.Text[i]))
                    Assert.True(i + 1 < seg.Text.Length && char.IsLowSurrogate(seg.Text[++i]), "Unpaired high surrogate in diff");
                else
                    Assert.False(char.IsLowSurrogate(seg.Text[i]), "Unpaired low surrogate in diff");
            }
        }

        // Hard chunking, Tail, and SafePrefix never leave lone surrogates.
        var emojis = string.Concat(Enumerable.Repeat("😀", 10)); // 20 UTF-16 code units
        var prefix = TextRules.SafePrefix(emojis, 5);
        Assert.Equal(4, prefix.Length);
        var chunks = TextChunker.Split(emojis, maxChunkChars: 5);
        Assert.All(chunks, c => Assert.Equal(0, c.Text.Length % 2));
        var tail = TextChunker.Tail(emojis, maxChars: 5);
        Assert.Equal(4, tail.Length);
    }

    [Fact]
    public async Task ProviderHttpReadLinesEnforcesCapAndCatalogBoundsPricing()
    {
        // Single-buffer line exceeding cap, multi-chunk line whose trailing chunk pushes over cap,
        // and exact-cap CRLF line.
        var singleOver = new string('a', 12) + "\n";
        var exactCrlf = new string('b', 10) + "\r\n";
        var okShort = "ok\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(singleOver + exactCrlf + okShort)))
        using (var reader = new StreamReader(ms, Encoding.UTF8))
        {
            var lines = new List<string?>();
            await foreach (var line in ProviderHttp.ReadLines(reader, cap: 10, TestContext.Current.CancellationToken))
                lines.Add(line);
            Assert.Equal([null, new string('b', 10), "ok"], lines);
        }

        // Line spanning the 8192-char read buffer where pending + tail > cap on the newline chunk.
        var splitOver = new string('x', 8190) + "12345\n" + "after\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(splitOver)))
        using (var reader = new StreamReader(ms, Encoding.UTF8))
        {
            var lines = new List<string?>();
            await foreach (var line in ProviderHttp.ReadLines(reader, cap: 8192, TestContext.Current.CancellationToken))
                lines.Add(line);
            Assert.Equal([null, "after"], lines);
        }

        // CatalogApi.ParseCatalog rejects extreme/overflowing per-token pricing while accepting valid prices.
        var catalog = CatalogApi.ParseCatalog("""
            {
              "data": [
                { "id": "overflow", "pricing": { "prompt": "1e308", "completion": "1e308" } },
                { "id": "huge", "pricing": { "prompt": "5000", "completion": "5000" } },
                { "id": "normal", "pricing": { "prompt": "0.000003", "completion": "0.000015" } }
              ]
            }
            """);
        var overflow = catalog.Single(m => m.Id == "overflow");
        var huge = catalog.Single(m => m.Id == "huge");
        var normal = catalog.Single(m => m.Id == "normal");
        Assert.Null(overflow.PromptPerMTok);
        Assert.Null(overflow.CompletionPerMTok);
        Assert.Null(huge.PromptPerMTok);
        Assert.Null(huge.CompletionPerMTok);
        Assert.Equal(3.0, normal.PromptPerMTok!.Value, 6);
        Assert.Equal(15.0, normal.CompletionPerMTok!.Value, 6);
    }

    sealed class ControllableExtrasStub : ITranslationProvider
    {
        public TaskCompletionSource AlternativesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(string, List<Alternative>)> AlternativesResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StreamChunkEmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StreamWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            yield return "Bon";
            await Task.Delay(80, ct);
            yield return "j";
            StreamChunkEmitted.TrySetResult();
            await StreamWait.Task.WaitAsync(ct);
            yield return "our";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("fr");

        public async Task<(string Description, List<Alternative> Items)> AlternativesAsync(
            string source, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            AlternativesStarted.TrySetResult();
            return await AlternativesResult.Task;
        }

        public Task<List<WordInsight>> InsightsAsync(string source, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(new List<WordInsight>());

        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase,
            string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(existing);

        public Task<string> BackTranslateAsync(string source, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(source);

        public Task<(string Source, string Translation)> TransliterationAsync(string source, string translation,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", ""));
    }

    [Fact]
    public async Task DismissedExtrasDoNotPersistAndCancelledPartialUsesStartedRouteAndDetectedSource()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var providerConfig = new ProviderConfig
            {
                Name = "p",
                BaseUrl = "http://stub/v1",
                ApiKey = "test-key",
                Model = "std-model",
                ExtraModels = ["best-model"],
            };
            providerConfig.SetPrice("std-model", 10.0, 20.0);
            providerConfig.SetPrice("best-model", 1000.0, 2000.0);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SaveExtras = true,
                SourceLang = "auto",
                TargetLang = "en",
                Tier = QualityTier.Standard,
                BestModel = "best-model",
                Providers = [providerConfig],
            };
            using var history = new History(dir);
            var entryA = new HistoryEntry { From = "en", To = "de", Source = "alpha", Output = "alfa" };
            var entryB = new HistoryEntry { From = "en", To = "de", Source = "beta", Output = "beta-de" };
            history.Add(entryA);
            history.Add(entryB);

            var stub = new ControllableExtrasStub();
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(stub, settings, history), provider,
                new FakeRecorder(), new FakePlayer());

            // 1. Start Alternatives on entryA, dismiss panel via X, switch to entryB, then resolve request.
            vm.History.SelectedEntry = entryA;
            var altTask = vm.AlternativesAsync();
            await stub.AlternativesStarted.Task;
            vm.CloseAlternativesCommand.Execute(null);
            vm.History.SelectedEntry = entryB;
            stub.AlternativesResult.TrySetResult(("desc", [new Alternative { Text = "alt-1", Explanation = "exp" }]));
            await altTask;
            Assert.Empty(entryA.Alternatives);
            Assert.Equal("", entryA.AlternativesDescription);

            // 2. Start Translate on Standard tier with auto source (provider detects "fr"),
            // switch tier to Best mid-flight, then cancel: partial entry keeps From="fr" and Standard billing.
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "en");
            vm.InputText = "abc";
            var translateTask = vm.TranslateAsync();
            await stub.StreamChunkEmitted.Task;
            settings.Tier = QualityTier.Best;
            vm.Cancel();
            await translateTask;

            var partial = history.Entries[0];
            Assert.Equal("Bonj", partial.Output);
            Assert.Equal("fr", partial.From);
            Assert.True(partial.Cost < 0.001, $"Expected Standard-tier cost, got {partial.Cost}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TranslateViewModelNotBusyClearInputCommitAndStaleInsightGuard()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(new EchoTranslationStub(), settings, history), provider,
                new FakeRecorder(), new FakePlayer());

            var notBusyNotified = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TranslateViewModel.NotBusy)) notBusyNotified++; };
            var selectionClearedCount = 0;
            vm.History.SelectionCleared += () => selectionClearedCount++;

            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.True(notBusyNotified >= 2);
            Assert.True(vm.NotBusy);
            Assert.True(selectionClearedCount >= 1);

            // Manual post-edit to OutputText must be committed to History on ClearInput before History.Current is nulled.
            var entry = vm.History.Current;
            Assert.NotNull(entry);
            vm.OutputText = "edited output";
            vm.ClearInputCommand.Execute(null);
            Assert.Null(vm.History.Current);
            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Equal("edited output", reloaded.Entries[0].Output);

            // CanApplyInsight is disabled when IsStale is true.
            vm.History.SelectedEntry = entry;
            Assert.False(vm.IsStale);
            Assert.True(vm.CanApplyInsight);
            vm.InputText = "hello changed";
            Assert.True(vm.IsStale);
            Assert.False(vm.CanApplyInsight);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    class StorageProxy : DispatchProxy
    {
        public string ItemName { get; set; } = "";
        public byte[] Bytes { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => ItemName,
            "get_Path" => new Uri($"file:///tmp/{ItemName}"),
            "TryGetLocalPath" => null,
            "OpenReadAsync" => Task.FromResult<Stream>(new MemoryStream(Bytes, writable: false)),
            "Dispose" => null,
            _ => null,
        };
    }

    static IStorageFolder CreateFakeFolder(string name)
    {
        var proxy = DispatchProxy.Create<IStorageFolder, StorageProxy>();
        ((StorageProxy)(object)proxy).ItemName = name;
        return proxy;
    }

    static IStorageFile CreateFakeFile(string name, byte[] bytes)
    {
        var proxy = DispatchProxy.Create<IStorageFile, StorageProxy>();
        var handler = (StorageProxy)(object)proxy;
        handler.ItemName = name;
        handler.Bytes = bytes;
        return proxy;
    }

    [Fact]
    public async Task DropFileLoaderRejectsFolderAndBinary()
    {
        var folderResult = await DropFileLoader.LoadDroppedFileAsync(CreateFakeFolder("docs"));
        Assert.NotNull(folderResult);
        Assert.True(folderResult!.Value.IsError);
        Assert.Null(folderResult.Value.Text);

        var binaryResult = await DropFileLoader.LoadDroppedFileAsync(CreateFakeFile("data.bin", [0x50, 0x00, 0x41]));
        Assert.NotNull(binaryResult);
        Assert.True(binaryResult!.Value.IsError);
        Assert.Null(binaryResult.Value.Text);
    }

    [Fact]
    public void DirectOutputEditClearsStaleAndUpdatesCanSpeakOnWhitespace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
            };
            var history = new History(dir);
            using var client = new HttpClient();
            using var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(client, settings), settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.OutputText = "Hallo";
            Assert.True(vm.CanSpeak);

            var canSpeakChanged = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TranslateViewModel.CanSpeak))
                    canSpeakChanged++;
            };

            vm.OutputText = "   ";
            Assert.False(vm.CanSpeak);
            Assert.True(canSpeakChanged > 0);

            vm.IsStale = true;
            vm.OutputText = "";
            Assert.False(vm.IsStale);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class RecordingTranslateProvider(string applyInsightAnswer = "") : ITranslationProvider
    {
        public string? LastFrom { get; private set; }
        public string? LastTo { get; private set; }
        public int DetectCalls { get; private set; }

        public async IAsyncEnumerable<string> TranslateAsync(
            string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            LastFrom = from;
            LastTo = to;
            await Task.Yield();
            yield return $"{from}->{to}:{text}";
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            DetectCalls++;
            return Task.FromResult("fr");
        }

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
            string source, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", new List<Alternative>()));

        public Task<List<WordInsight>> InsightsAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(new List<WordInsight>());

        public Task<string> ApplyInsightAsync(
            string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(applyInsightAnswer);

        public Task<string> BackTranslateAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(source);

        public Task<(string Source, string Translation)> TransliterationAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", ""));
    }

    [Fact]
    public async Task ExplicitSourceLanguageIsNotHijackedByAutoDetectRouteRules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "fr",
                TargetLang = "de",
                LanguageRulesInMainWindow = true,
                LanguageRouteRules = [new LanguageRouteRule { SourceIso = "*", TargetIso = "ja", Enabled = true }],
                Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
            };
            var history = new History(dir);
            var stub = new RecordingTranslateProvider();
            using var coordinator = new TranslationCoordinator(stub, settings, history);

            // Direct coordinator check: explicit source language must not invoke resolveTarget.
            var resolveTargetCalled = false;
            var direct = await coordinator.TranslateAsync(
                "Bonjour le monde", "fr", "de", QualityTier.Standard,
                _ => { },
                resolveTarget: _ => { resolveTargetCalled = true; return "ja"; },
                saveToHistory: false);
            Assert.False(resolveTargetCalled);
            Assert.Equal("fr", direct.Entry.From);
            Assert.Equal("de", direct.Entry.To);

            // Main ViewModel check: explicit French -> German must stay French -> German despite wildcard * -> ja rule.
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
            vm.InputText = "Bonjour le monde";
            await vm.TranslateCommand.ExecuteAsync(null);

            Assert.Equal("fr", stub.LastFrom);
            Assert.Equal("de", stub.LastTo);
            Assert.Equal("fr", vm.SourceSelected?.Iso);
            Assert.Equal("de", vm.TargetSelected?.Iso);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplyInsightVariantAsyncFallsBackLocallyWhenProviderReturnsEmpty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
            };
            var history = new History(dir);
            var stub = new RecordingTranslateProvider(applyInsightAnswer: "   ");
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "Hello world";
            vm.OutputText = "Hallo Welt";
            var insight = new WordInsight
            {
                Word = "Hello",
                Current = "Hallo",
                Alternatives = [new Alternative { Text = "Servus", Explanation = "colloquial" }],
            };

            var applied = await vm.ApplyInsightVariantAsync(insight, "Servus");

            Assert.True(applied);
            Assert.Equal("Servus Welt", vm.OutputText);
            Assert.NotEqual(Loc.T("VM_Translate_ApplyingVariant"), vm.Status);
            Assert.False(vm.IsExtraBusy);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class CancellableBackTranslateProvider(TaskCompletionSource started, Action<CancellationToken> onToken) : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(
            string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onTruncated = null)
        {
            await Task.Yield();
            yield return text;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(
            string source, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", new List<Alternative>()));

        public Task<List<WordInsight>> InsightsAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(new List<WordInsight>());

        public Task<string> ApplyInsightAsync(
            string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(existing);

        public async Task<string> BackTranslateAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            onToken(ct);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "";
        }

        public Task<(string Source, string Translation)> TransliterationAsync(
            string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", ""));
    }

    [Fact]
    public async Task CloseBackTranslationCancelsInFlightRequestAndLoadFromQuickTranslateResetsUsage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
            };
            var history = new History(dir);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken btCt = default;
            var stub = new CancellableBackTranslateProvider(started, ct => btCt = ct);
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "Hello";
            vm.OutputText = "Hallo";
            var btTask = vm.BackTranslateCommand.ExecuteAsync(null);
            await started.Task;

            vm.CloseBackTranslationCommand.Execute(null);
            Assert.True(btCt.IsCancellationRequested);
            await btTask;
            await coordinator.UntilIdleAsync();
            Assert.False(vm.IsExtraBusy);

            // LoadFromQuickTranslate (unsaved path) must reset stale Usage from a prior entry.
            var prior = new HistoryEntry { Source = "Old", Output = "Alt", From = "en", To = "de", PromptTokens = 100, CompletionTokens = 50 };
            vm.Usage.SetUsage(prior);
            Assert.True(vm.Usage.HasUsage);

            vm.LoadFromQuickTranslate("Quick source", "en", "de", entry: null, outputOverride: "Schnelle Quelle");
            Assert.False(vm.Usage.HasUsage);
            Assert.Equal("Quick source", vm.InputText);
            Assert.Equal("Schnelle Quelle", vm.OutputText);

            // Manually switching Source away from Auto-detect clears the stale Detected badge.
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            vm.InputText = "こんにちは世界";
            await vm.TranslateCommand.ExecuteAsync(null);
            Assert.NotEmpty(vm.Detected);
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "fr");
            Assert.Equal("", vm.Detected);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class AuditTranslationProvider : ITranslationProvider
    {
        public Func<string, string, string, TranslationOptions, QualityTier, CancellationToken, Action<TokenUsage>?, Action<bool>?, IAsyncEnumerable<string>>? OnTranslate { get; init; }
        public Func<string, string, string, TranslationOptions, QualityTier, ChunkContext, CancellationToken, Action<TokenUsage>?, Action<bool>?, IAsyncEnumerable<string>>? OnTranslateChunk { get; init; }
        public Func<string, CancellationToken, Action<TokenUsage>?, Task<string>>? OnDetect { get; init; }
        public Func<string, string, string, string, CancellationToken, Action<TokenUsage>?, Task<(string Source, string Translation)>>? OnTransliterate { get; init; }

        public IAsyncEnumerable<string> TranslateAsync(string text, string from, string to, TranslationOptions options, QualityTier tier,
            CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
            OnTranslate is not null
                ? OnTranslate(text, from, to, options, tier, ct, onUsage, onCut)
                : SingleDelta("translated:" + text, onUsage);

        public IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to, TranslationOptions options, QualityTier tier,
            ChunkContext context, CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null) =>
            OnTranslateChunk is not null
                ? OnTranslateChunk(text, from, to, options, tier, context, ct, onUsage, onCut)
                : TranslateAsync(text, from, to, options, tier, ct, onUsage, onCut);

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            OnDetect is not null ? OnDetect(text, ct, onUsage) : Task.FromResult("en");

        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(("", new List<Alternative>()));

        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(new List<WordInsight>());

        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(existing);

        public Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            OnTransliterate is not null ? OnTransliterate(text, translation, from, to, ct, onUsage) : Task.FromResult(("", ""));

        public Task<string> BackTranslateAsync(string source, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult(source);

        static async IAsyncEnumerable<string> SingleDelta(string delta, Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(100, 50, Estimated: false));
            yield return delta;
        }
    }

    sealed class AuditSpeechProvider(TaskCompletionSource? speakStarted = null, TaskCompletionSource? speakRelease = null) : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("dictated words");

        public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
        {
            speakStarted?.TrySetResult();
            if (speakRelease is not null)
                await speakRelease.Task.WaitAsync(ct);
            return ([1, 2, 3], "audio/mpeg", 0.0);
        }
    }

    sealed class MemoryClipboardHost : TranslateViewModel.IKeyboardHost
    {
        public string? Text { get; set; }
        public void FocusInput() { }
        public Task OpenSettingsAsync() => Task.CompletedTask;
        public Task<string?> GetClipboardTextAsync() => Task.FromResult(Text);
        public Task<bool> SetClipboardTextAsync(string text) { Text = text; return Task.FromResult(true); }
    }

    [Fact]
    public async Task SameLanguagePreflightAndExceptionClearStaleState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "ru",
                InputPricePerMTok = 3,
                OutputPricePerMTok = 15,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            // Use explicit streaming provider so OutputText is populated.
            var streamingStub = new AuditTranslationProvider
            {
                OnTranslate = (text, _, _, _, _, ct, onUsage, _) => StreamParts(["Привет"], onUsage, ct),
                OnDetect = (_, _, _) => Task.FromResult("ru"),
                OnTransliterate = (_, _, _, _, _, _) => Task.FromResult(("hello", "privet")),
            };
            using var coordinator = new TranslationCoordinator(streamingStub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            Assert.Equal("Привет", vm.OutputText);
            Assert.Equal("privet", vm.TranslitTarget);
            Assert.True(vm.Usage.HasUsage);
            Assert.NotNull(vm.History.Current);
            vm.History.SelectedEntry = vm.History.Current;

            // 1. Local preflight detects same-language ("Привет" -> ru) and clears stale workspace state.
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            vm.InputText = "Привет";
            Assert.True(vm.IsStale);
            await vm.TranslateAsync();

            Assert.Equal("", vm.OutputText);
            Assert.Equal("", vm.TranslitSource);
            Assert.Equal("", vm.TranslitTarget);
            Assert.False(vm.Usage.HasUsage);
            Assert.Null(vm.History.Current);
            Assert.Null(vm.History.SelectedEntry);
            Assert.Empty(vm.History.Selection);
            Assert.False(vm.IsStale);
            Assert.False(vm.IsError);
            Assert.Contains("Russian", vm.Status, StringComparison.OrdinalIgnoreCase);

            // 2. Seed previous output/usage/selection again, then trigger remote SameLanguageException
            //    with an ambiguous 2-char input so local detector defers to DetectAsync -> "ru".
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
            vm.InputText = "hello";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();
            vm.History.SelectedEntry = vm.History.Current;
            Assert.True(vm.Usage.HasUsage);

            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            vm.InputText = "ab";
            await vm.TranslateAsync();

            Assert.Equal("", vm.OutputText);
            Assert.False(vm.Usage.HasUsage);
            Assert.Null(vm.History.Current);
            Assert.Null(vm.History.SelectedEntry);
            Assert.False(vm.IsStale);
            Assert.False(vm.LanguageHintIsWarn);
            Assert.Equal(Loc.T("VM_Translate_AlreadyInLanguageHint", LanguageNames.Label("ru")), vm.LanguageHint);
            Assert.False(vm.IsError);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> StreamParts(string[] parts, Action<TokenUsage>? onUsage,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var p in parts)
                yield return p;
            onUsage?.Invoke(new TokenUsage(100, 50, Estimated: false));
        }
    }

    [Fact]
    public async Task FailedOrEmptyCancelledRunResetsUsageAndClearsSelection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var seeded = new HistoryEntry { From = "en", To = "de", Source = "seed", Output = "Saat", PromptTokens = 50, CompletionTokens = 25 };
            history.Add(seeded);

            var fail = true;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, ct, _, _) => fail ? ThrowBeforeYield(ct) : WaitUntilCancel(ct),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // Select seeded entry so Usage and SelectedEntry are both populated, then fail a new run.
            vm.History.SelectedEntry = seeded;
            Assert.True(vm.Usage.HasUsage);
            Assert.Same(seeded, vm.History.SelectedEntry);

            vm.InputText = "new text that fails";
            await vm.TranslateAsync();

            Assert.False(vm.Usage.HasUsage);
            Assert.Null(vm.History.Current);
            Assert.Null(vm.History.SelectedEntry);
            Assert.Empty(vm.History.Selection);
            Assert.True(vm.IsError);

            // Clicking/selecting seeded entry again must fire restore.
            vm.History.SelectedEntry = seeded;
            Assert.Equal("seed", vm.InputText);
            Assert.True(vm.Usage.HasUsage);

            // Empty cancellation (before any token streams) must also clear Usage and SelectedEntry.
            fail = false;
            vm.InputText = "cancel before token";
            var running = vm.TranslateAsync();
            await Task.Delay(50, TestContext.Current.CancellationToken);
            vm.Cancel();
            await running;

            Assert.Null(vm.History.SelectedEntry);
            Assert.Empty(vm.History.Selection);
            Assert.Null(vm.History.Current);
            Assert.False(vm.Usage.HasUsage);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> ThrowBeforeYield([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            throw new HttpRequestException("provider error");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        static async IAsyncEnumerable<string> WaitUntilCancel([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
    }

    [Fact]
    public async Task ChunkFailureRestoresPartialOutputPlainAndMasked()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                ChunkThreshold = 30,
                InputPricePerMTok = 3,
                OutputPricePerMTok = 15,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var stub = new AuditTranslationProvider
            {
                OnTranslateChunk = (text, _, _, _, _, ctx, ct, onUsage, _) =>
                    ctx.Index == 0
                        ? GoodChunk(text.Contains("⟪SECRET_", StringComparison.Ordinal) ? text.Replace("First", "Erste", StringComparison.Ordinal) : "Erster Teil.", onUsage)
                        : BrokenSecondChunk(),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history) { MaxChunkChars = 30 };
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // 1. Plain multi-chunk failure restores chunkEx.PartialOutput (no broken chunk 2 text).
            vm.InputText = "First chunk sentence here.\n\nSecond chunk sentence here.";
            await vm.TranslateAsync();

            Assert.Equal("Erster Teil.", vm.OutputText);
            Assert.DoesNotContain("broken", vm.OutputText, StringComparison.Ordinal);
            Assert.True(vm.IsError);
            Assert.True(vm.CanRetry);
            Assert.True(vm.Usage.HasUsage);

            // 2. Masked multi-chunk failure restores session.Restore(chunkEx.PartialOutput).
            var secret = "sk-1234567890abcdef1234567890abcdef";
            vm.InputText = $"First {secret}.\n\nSecond paragraph that splits cleanly.";
            Assert.True(vm.IsSecretBlocked);
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);

            Assert.Equal($"Erste {secret}.", vm.OutputText);
            Assert.DoesNotContain("broken", vm.OutputText, StringComparison.Ordinal);
            Assert.True(vm.IsError);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> GoodChunk(string text, Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(200, 100, Estimated: false));
            yield return text;
        }

        static async IAsyncEnumerable<string> BrokenSecondChunk()
        {
            await Task.Yield();
            yield return "broken partial delta";
            throw new HttpRequestException("chunk 2 failure");
        }
    }

    [Fact]
    public async Task MaskedMidStreamCancelPopulatesEstimatedUsage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var firstDeltaSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, ct, _, _) => StreamThenWait(firstDeltaSent, ct),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "Hello sk-1234567890abcdef1234567890abcdef world";
            Assert.True(vm.CanMaskSecret);

            var runTask = vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            await firstDeltaSent.Task;
            await Task.Delay(50, TestContext.Current.CancellationToken);
            vm.Cancel();
            await runTask;

            Assert.True(vm.Usage.HasUsage);
            Assert.Contains("tokens", vm.Usage.UsageLabel, StringComparison.Ordinal);
            Assert.Equal(Loc.T("VM_Translate_Cancelled"), vm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> StreamThenWait(TaskCompletionSource sent,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return "Hal";
            await Task.Delay(80, ct);
            yield return "lo ";
            sent.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task RestoreClearsSecretGuardManualTargetAndMatchesIsoCaseInsensitively()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "auto",
                TargetLang = "de",
                LanguageRulesInMainWindow = true,
                LanguageRouteRules = [new LanguageRouteRule { SourceIso = "ja", TargetIso = "fr", Enabled = true }],
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            string? seenTo = null;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, to, _, _, _, onUsage, _) =>
                {
                    seenTo = to;
                    return ReturnOne("ok", onUsage);
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            var secretEntry = new HistoryEntry
            {
                From = "EN",
                To = "DE",
                Source = "use sk-1234567890abcdef1234567890abcdef here",
                Output = "benutze key",
            };
            var otherEntry = new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "other sk-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1",
                Output = "anderer",
            };
            var japaneseEntry = new HistoryEntry
            {
                From = "auto",
                To = "de",
                Source = "こんにちは世界",
                Output = "Hallo Welt",
            };
            history.Add(secretEntry);
            history.Add(otherEntry);
            history.Add(japaneseEntry);

            // 1. Allow secret on otherEntry, then restore secretEntry -> secret must still be blocked & uppercase ISOs matched.
            vm.InputText = otherEntry.Source;
            await vm.TranslateAnywayCommand.ExecuteAsync(null);
            Assert.False(vm.IsSecretBlocked);

            vm.History.SelectedEntry = secretEntry;
            Assert.True(vm.IsSecretBlocked);
            Assert.Equal("en", vm.SourceSelected?.Iso);
            Assert.Equal("de", vm.TargetSelected?.Iso);

            // 2. Allow secret on secretEntry while keeping InputText == secretEntry.Source, then re-restore secretEntry
            //    directly -> RefreshSecretDetection must run even though InputText did not change.
            await vm.TranslateAnywayCommand.ExecuteAsync(null);
            Assert.False(vm.IsSecretBlocked);
            vm.History.RestoreEntry(secretEntry);
            Assert.True(vm.IsSecretBlocked);

            // 3. Set manualTargetForText on Japanese input, then restore japaneseEntry -> manualTargetForText must clear
            //    so the ja -> fr route rule applies again when translating.
            vm.InputText = japaneseEntry.Source;
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "en");
            vm.History.RestoreEntry(japaneseEntry);
            await vm.TranslateAsync();
            Assert.Equal("fr", seenTo);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> ReturnOne(string delta, Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(10, 5, Estimated: false));
            yield return delta;
        }
    }

    [Fact]
    public async Task StaleTransliterationSavesToEntryWithoutPollutingView()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "ja",
                TargetLang = "en",
                Transliteration = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var translitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var translitRelease = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, _, onUsage, _) => Yield("Hello", onUsage),
                OnTransliterate = async (_, _, _, _, _, _) =>
                {
                    translitStarted.TrySetResult();
                    return await translitRelease.Task;
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "こんにちは";
            await vm.TranslateAsync();
            await translitStarted.Task;
            var entry = vm.History.Current!;
            Assert.NotNull(entry);

            // User edits InputText before transliteration completes -> view becomes stale.
            vm.InputText = "こんにちは!";
            Assert.True(vm.IsStale);

            translitRelease.TrySetResult(("konnichiwa", "hello"));
            await vm.WhenIdleAsync();
            for (var i = 0; i < 50 && entry.TranslitTarget.Length == 0; i++)
                await Task.Delay(20, TestContext.Current.CancellationToken);

            Assert.Equal("hello", entry.TranslitTarget);
            Assert.Equal("", vm.TranslitTarget);
            Assert.False(vm.HasTranslitTarget);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> Yield(string text, Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            yield return text;
        }
    }

    [Fact]
    public async Task SettingsProviderChangeMarksStaleAndPickModelPreservesChoiceStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Tier = QualityTier.Standard,
                StandardModel = "m1",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m1", ExtraModels = ["m2", "m3"] }],
            };
            using var history = new History(dir);
            var stub = new AuditTranslationProvider();
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.False(vm.IsStale);

            // PickModel keeps choice.Label in Status while marking output stale.
            vm.PickModel(new ModelChoice("p", "m2", "m2", false));
            Assert.Equal("m2", vm.Status);
            Assert.True(vm.IsStale);

            // Re-translate under Standard tier (no override) then change Settings model and refresh with showStaleStatus: true.
            vm.Chrome.SelectStandardTierCommand.Execute(null);
            await vm.TranslateAsync();
            Assert.False(vm.IsStale);

            settings.StandardModel = "m3";
            vm.RefreshProviderLabel(showStaleStatus: true);
            Assert.True(vm.IsStale);
            Assert.True(vm.ShowStaleStatus);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveRepricingSurvivesPostTranslationAddUsageAndNegativePriceClamps()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "ja",
                TargetLang = "en",
                Transliteration = true,
                InputPricePerMTok = 3,
                OutputPricePerMTok = 15,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, _, onUsage, _) => YieldWithUsage(1000, 500, onUsage),
                OnTransliterate = (_, _, _, _, _, onUsage) =>
                {
                    onUsage?.Invoke(new TokenUsage(1000, 500, Estimated: false));
                    return Task.FromResult(("konnichiwa", "hello"));
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "こんにちは";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync();

            Assert.Equal("hello", vm.TranslitTarget);
            Assert.Equal(2000, vm.History.Current!.PromptTokens);
            Assert.Equal(1000, vm.History.Current!.CompletionTokens);

            // Live repricing must still update UsageLabel after transliteration AddUsage ran.
            vm.Usage.InputPrice = 30m;
            Assert.Contains("0.0750", vm.Usage.UsageLabel, StringComparison.Ordinal);

            // Clamped negative/null price when already 0 must still raise PropertyChanged.
            vm.Usage.InputPrice = 0m;
            vm.Usage.OutputPrice = 0m;
            var changed = new List<string>();
            vm.Usage.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };
            vm.Usage.InputPrice = -5m;
            vm.Usage.OutputPrice = null;
            Assert.Equal(0m, vm.Usage.InputPrice);
            Assert.Equal(0m, vm.Usage.OutputPrice);
            Assert.Contains(nameof(UsageViewModel.InputPrice), changed);
            Assert.Contains(nameof(UsageViewModel.OutputPrice), changed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> YieldWithUsage(int p, int c, Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(p, c, Estimated: false));
            yield return "Hello";
        }
    }

    [Fact]
    public async Task CopyStatusTimerDoesNotClobberStaleTransitionOrReappearOnRevert()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            using var coordinator = new TranslationCoordinator(new AuditTranslationProvider(), settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer())
            {
                KeyboardHost = new MemoryClipboardHost(),
            };

            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.False(vm.IsStale);

            await vm.CopyOutputAsync();
            var copiedLabel = Loc.T("VM_Translate_Copied");
            Assert.Equal(copiedLabel, vm.Status);

            // Edit input right after copy -> stale status takes over.
            vm.InputText = "hello edited";
            Assert.True(vm.IsStale);
            Assert.True(vm.ShowStaleStatus);

            // Wait past the 2s copy timer -> ShowStaleStatus must remain true.
            await Task.Delay(2300, TestContext.Current.CancellationToken);
            Assert.True(vm.ShowStaleStatus);
            Assert.NotEqual(copiedLabel, vm.StatusDisplay);

            // Revert input back to shownSource -> StatusDisplay must not revert to "Copied".
            vm.InputText = "hello";
            Assert.False(vm.IsStale);
            Assert.NotEqual(copiedLabel, vm.StatusDisplay);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TranslateStartStopsSpeechAndDictationAndClearSilencesSpeakAndMaskedHonorsTruncated()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                CacheSound = false,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);

            var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speakRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speech = new AuditSpeechProvider(speakStarted, speakRelease);

            var failMasked = false;
            var truncateMasked = false;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, ct, onUsage, onCut) =>
                {
                    if (failMasked) throw new HttpRequestException("masked fail");
                    return StreamMasked(truncateMasked, onUsage, onCut);
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            var recorder = new FakeRecorder();
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                speech, new StubCatalog(), recorder, new FakePlayer());

            // 1. ClearInput silences Speak ("Playback stopped" must not overwrite cleared Status).
            vm.OutputText = "Hallo";
            var speakTask = vm.Speak.ToggleCommand.ExecuteAsync(null);
            await speakStarted.Task;
            vm.ClearInputCommand.Execute(null);
            await speakTask;
            Assert.Equal("", vm.Status);

            // 2. Starting TranslateAsync silently stops active Speak and discards active Dictation.
            var speakStarted2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speakRelease2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vm2 = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(speakStarted2, speakRelease2), new StubCatalog(), recorder, new FakePlayer());
            vm2.OutputText = "Hallo";
            var speakTask2 = vm2.Speak.ToggleCommand.ExecuteAsync(null);
            await speakStarted2.Task;
            vm2.Dictation.ToggleMicCommand.Execute(null);
            Assert.True(vm2.Dictation.IsRecording);

            vm2.InputText = "hello";
            await vm2.TranslateAsync();
            await speakTask2;
            Assert.False(vm2.Speak.IsFetching);
            Assert.False(vm2.Speak.IsSpeaking);
            Assert.False(vm2.Dictation.IsRecording);
            Assert.NotEqual(Loc.T("VM_Speak_PlaybackStopped"), vm2.Status);
            Assert.NotEqual(Loc.T("VM_Dictation_RecordingDiscarded"), vm2.Status);

            // 3. Masked translation honors outcome.Truncated and hides CanRetry when IsSecretBlocked.
            truncateMasked = true;
            vm2.InputText = "hello sk-1234567890abcdef1234567890abcdef";
            await vm2.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            Assert.Contains("output limit reached", vm2.Status, StringComparison.OrdinalIgnoreCase);

            truncateMasked = false;
            failMasked = true;
            vm2.InputText = "fail sk-9999999999abcdef9999999999abcdef";
            Assert.True(vm2.IsSecretBlocked);
            await vm2.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            Assert.True(vm2.IsError);
            Assert.False(vm2.CanRetry);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> StreamMasked(bool truncated, Action<TokenUsage>? onUsage, Action<bool>? onCut)
        {
            await Task.Yield();
            if (truncated) onCut?.Invoke(true);
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            yield return "Hallo";
        }
    }

    [Fact]
    public void DualRecoveryNoticeCombinesNoticesAndSetsIsError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            using (var seed = new History(dir))
            {
                seed.Add(new HistoryEntry { From = "en", To = "de", Source = "a", Output = "b" });
            }
            // Corrupt history.db so history.RecoveryNotice is non-null.
            var dbPath = Path.Combine(dir, "history.db");
            var bytes = File.ReadAllBytes(dbPath);
            bytes[^3] ^= 0xFF;
            File.WriteAllBytes(dbPath, bytes);

            using var history = new History(dir);
            history.Load();
            Assert.NotNull(history.RecoveryNotice);

            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                RecoveryNotice = "Settings file could not be read.",
            };
            using var coordinator = new TranslationCoordinator(new AuditTranslationProvider(), settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            Assert.True(vm.IsError);
            Assert.Contains(history.RecoveryNotice!, vm.Status, StringComparison.Ordinal);
            Assert.Contains("Settings file could not be read.", vm.Status, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TtfbEditMarksStaleWhileAutoRouteRuleDuringDetectDoesNot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-ttfb-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Tier = QualityTier.Standard,
                LanguageRulesInMainWindow = true,
                LanguageRouteRules = [new LanguageRouteRule { SourceIso = "ja", TargetIso = "fr", Enabled = true }],
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);

            var ttfbStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ttfbRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var useGate = true;
            var stub = new AuditTranslationProvider
            {
                OnDetect = (_, _, _) => Task.FromResult("ja"),
                OnTranslate = (_, _, _, _, _, ct, onUsage, _) =>
                    useGate ? GateThenStream(ttfbStarted, ttfbRelease, onUsage, ct) : InstantStream(onUsage),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // 1. Editing InputText and Tier during TTFB before the first token arrives must mark the finished result stale.
            vm.InputText = "hello";
            var runTask = vm.TranslateAsync();
            await ttfbStarted.Task;

            vm.InputText = "hello edited during TTFB";
            vm.Chrome.SelectBasicTierCommand.Execute(null);
            ttfbRelease.TrySetResult();
            await runTask;

            Assert.Equal("Hallo", vm.OutputText);
            Assert.True(vm.IsStale);
            Assert.True(vm.ShowStaleBanner);
            Assert.False(vm.ExtrasEnabled);

            // 2. Auto-routing resolveTarget changing Target during DetectAsync (without user editing languages) must NOT mark stale.
            useGate = false;
            vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "auto");
            vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
            vm.InputText = "ab"; // short ambiguous text -> DetectAsync returns "ja" -> route rule picks "fr"
            await vm.TranslateAsync();

            Assert.Equal("fr", vm.TargetSelected?.Iso);
            Assert.False(vm.IsStale);
            Assert.False(vm.ShowStaleBanner);
            Assert.True(vm.ExtrasEnabled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> GateThenStream(TaskCompletionSource started, TaskCompletionSource release,
            Action<TokenUsage>? onUsage, [EnumeratorCancellation] CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            yield return "Hallo";
        }

        static async IAsyncEnumerable<string> InstantStream(Action<TokenUsage>? onUsage)
        {
            await Task.Yield();
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            yield return "Bonjour";
        }
    }

    [Fact]
    public async Task RestoreAndLoadFromQuickTranslateClearBackgroundRunningStatusWhenRunFinishesOrCancels()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-bg-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var saved = new HistoryEntry { From = "en", To = "de", Source = "saved", Output = "gespeichert" };
            history.Add(saved);

            var bgStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bgRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelMode = false;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, ct, onUsage, _) =>
                    cancelMode ? WaitUntilCancelled(bgStarted, ct) : WaitThenComplete(bgStarted, bgRelease, onUsage, ct),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // 1. Restore while history-saving TranslateAsync is in flight, then let background run finish.
            vm.InputText = "background source";
            var run1 = vm.TranslateAsync();
            await bgStarted.Task;
            Assert.True(vm.IsBusy);

            vm.History.SelectedEntry = saved;
            Assert.Equal(Loc.T("VM_Translate_RestoredRunningInBackground"), vm.Status);
            Assert.True(vm.IsBusy);

            bgRelease.TrySetResult();
            await run1;

            Assert.False(vm.IsBusy);
            Assert.Equal(Loc.T("VM_Translate_RestoredFromHistory"), vm.Status);
            Assert.Equal("gespeichert", vm.OutputText);
            Assert.Contains(history.Entries, e => e.Source == "background source" && e.Output == "Hintergrund");

            // 2. LoadFromQuickTranslate while history-saving TranslateAsync is in flight, then cancel background run.
            bgStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancelMode = true;
            vm.InputText = "cancel in background";
            var run2 = vm.TranslateAsync();
            await bgStarted.Task;
            Assert.True(vm.IsBusy);

            vm.LoadFromQuickTranslate("quick src", "en", "de", entry: null, outputOverride: "schnelle Quelle");
            Assert.Equal(Loc.T("VM_Translate_RestoredRunningInBackground"), vm.Status);

            vm.Cancel();
            await run2;

            Assert.False(vm.IsBusy);
            Assert.Equal("", vm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> WaitThenComplete(TaskCompletionSource started, TaskCompletionSource release,
            Action<TokenUsage>? onUsage, [EnumeratorCancellation] CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            onUsage?.Invoke(new TokenUsage(20, 10, Estimated: false));
            yield return "Hintergrund";
        }

        static async IAsyncEnumerable<string> WaitUntilCancelled(TaskCompletionSource started,
            [EnumeratorCancellation] CancellationToken ct)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
    }

    [Fact]
    public async Task RapidTranslateCancelRestoreClearSwapSequenceStaysConsistent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-rapid-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var seed = new HistoryEntry { From = "en", To = "fr", Source = "bonjour seed", Output = "hello seed" };
            history.Add(seed);

            var call = 0;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, from, to, _, _, token, onUsage, _) =>
                {
                    var id = Interlocked.Increment(ref call);
                    return StreamFast(id, from, to, onUsage, token);
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            for (var i = 0; i < 5; i++)
            {
                vm.InputText = $"msg-{i}";
                var t1 = vm.TranslateAsync();
                await Task.Yield();
                vm.Cancel();
                await t1;

                vm.History.RestoreEntry(seed);
                Assert.Equal("bonjour seed", vm.InputText);

                vm.ClearInputCommand.Execute(null);
                Assert.Equal("", vm.InputText);
                Assert.Equal("", vm.OutputText);

                vm.SourceSelected = vm.SourceLanguages.First(l => l.Iso == "en");
                vm.TargetSelected = vm.TargetLanguages.First(l => l.Iso == "de");
                if (vm.SwapCommand.CanExecute(null))
                    vm.SwapCommand.Execute(null);

                vm.InputText = $"final-{i}";
                await vm.TranslateAsync();
                Assert.False(vm.IsBusy);
                Assert.StartsWith("ok:", vm.OutputText, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> StreamFast(int id, string from, string to, Action<TokenUsage>? onUsage,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(5, ct);
            onUsage?.Invoke(new TokenUsage(10, 5, Estimated: false));
            yield return $"ok:{id}:{from}->{to}";
        }
    }

    [Fact]
    public async Task RestoreAndLoadFromQuickTranslateClearPartialChunkFailureAndNotifyActionStates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-partial-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };
            using var history = new History(dir);
            var completed = new HistoryEntry { From = "en", To = "de", Source = "done", Output = "fertig" };
            history.Add(completed);

            var chunkCalls = 0;
            var stub = new AuditTranslationProvider
            {
                OnTranslate = (_, _, _, _, _, ct, onUsage, _) =>
                {
                    var call = Interlocked.Increment(ref chunkCalls);
                    return StreamChunkOrFail(call, onUsage, ct);
                },
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history)
            {
                ChunkThreshold = 20,
                MaxChunkChars = 20,
            };
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            var notified = new List<string?>();
            vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

            // 1. Trigger a partial chunked translation failure (chunk 1 succeeds, chunk 2 throws).
            vm.InputText = "First chunk sentence.\n\nSecond chunk sentence.";
            await vm.TranslateAsync();
            Assert.False(string.IsNullOrWhiteSpace(vm.OutputText));
            Assert.True(vm.IsError);
            Assert.False(vm.CanSpeak);
            Assert.False(vm.CanExportSound);
            Assert.False(vm.ExtrasEnabled);
            Assert.False(vm.CanApplyInsight);

            // Restoring a completed history entry clears isPartialFailure and notifies/re-enables all 4 properties.
            notified.Clear();
            vm.History.RestoreEntry(completed);
            Assert.False(vm.IsError);
            Assert.True(vm.CanSpeak);
            Assert.True(vm.CanExportSound);
            Assert.True(vm.ExtrasEnabled);
            Assert.True(vm.CanApplyInsight);
            Assert.Contains(nameof(TranslateViewModel.CanSpeak), notified);
            Assert.Contains(nameof(TranslateViewModel.CanExportSound), notified);
            Assert.Contains(nameof(TranslateViewModel.ExtrasEnabled), notified);
            Assert.Contains(nameof(TranslateViewModel.CanApplyInsight), notified);

            // 2. Re-trigger partial chunked translation failure, then verify LoadFromQuickTranslate clears it too.
            chunkCalls = 0;
            vm.InputText = "First chunk sentence.\n\nSecond chunk sentence.";
            await vm.TranslateAsync();
            Assert.False(string.IsNullOrWhiteSpace(vm.OutputText));
            Assert.False(vm.CanSpeak);
            Assert.False(vm.CanExportSound);
            Assert.False(vm.ExtrasEnabled);
            Assert.False(vm.CanApplyInsight);

            notified.Clear();
            vm.LoadFromQuickTranslate("Quick source", "en", "de", entry: null, outputOverride: "Schnelle Ausgabe");
            Assert.False(vm.IsError);
            Assert.True(vm.CanSpeak);
            Assert.True(vm.CanExportSound);
            Assert.True(vm.ExtrasEnabled);
            Assert.True(vm.CanApplyInsight);
            Assert.Contains(nameof(TranslateViewModel.CanSpeak), notified);
            Assert.Contains(nameof(TranslateViewModel.CanExportSound), notified);
            Assert.Contains(nameof(TranslateViewModel.ExtrasEnabled), notified);
            Assert.Contains(nameof(TranslateViewModel.CanApplyInsight), notified);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static async IAsyncEnumerable<string> StreamChunkOrFail(int call, Action<TokenUsage>? onUsage,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (call == 1)
            {
                onUsage?.Invoke(new TokenUsage(10, 5, Estimated: false));
                yield return "Erster Teil.";
                yield break;
            }
            throw new HttpRequestException("chunk 2 failed");
        }
    }
}
