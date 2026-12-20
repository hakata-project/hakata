using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Material.Icons;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>The two-provider settings both multi-provider tests build: vendor + openrouter on /v1.</summary>
    static SettingsService TwoProviderSettings(string vendorPrefix, string openrouterPrefix,
        string vendorModel = "", string openrouterModel = "", string openrouterApiKey = "") =>
        new(new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "vendor", BaseUrl = vendorPrefix + "/v1", Model = vendorModel },
                new ProviderConfig { Name = "openrouter", BaseUrl = openrouterPrefix + "/v1", Model = openrouterModel, ApiKey = openrouterApiKey },
            ],
        });

    /// <summary>The settings dialog doubles as first-run setup: a pasted link is all it takes.</summary>
    [AvaloniaFact]
    public async Task SetupCase()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var empty = new SettingsViewModel(new SettingsService(new AppSettings()), http);
        Assert.True(empty.IsFirstRun, "setup: no provider on file marks the dialog as first run");
        Assert.True(empty.WindowTitle.Contains("Set up"), "setup: first run renames the dialog");
        Assert.True(empty.CancelText.Contains("Later"), "setup: first run offers Later, not Cancel");
        Assert.True(empty.Providers.Rows.Count == 1 && empty.Providers.Rows[0].Name == "Provider 1"
              && string.IsNullOrEmpty(empty.Providers.Rows[0].BaseUrl),
            "setup: the dialog opens with one empty provider row instead of a bare list");
        empty.SaveCommand.Execute(null);
        Assert.True(empty.Error.Contains("Add a provider first"),
            $"setup: saving the empty row asks for a link instead of writing nothing ({empty.Error})");

        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var path = ctx.Request.Url?.AbsolutePath ?? "";
                if (path.StartsWith("/hang/", StringComparison.Ordinal))
                {
                    // never answered: the probe must fail on its own timeout, not wait this out
                    try { await Task.Delay(TimeSpan.FromSeconds(30)); ctx.Response.Abort(); } catch { }
                    continue;
                }
                if (path.EndsWith("/audio/models", StringComparison.Ordinal))
                {
                    // a provider with an audio catalog, and one without (a 404, e.g. OpenAI)
                    if (path.StartsWith("/plain/", StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                        continue;
                    }
                    ctx.Response.ContentType = "application/json";
                    // the tts half declares its voices and a default voice
                    var tts = ctx.Request.Url?.Query.Contains("type=tts", StringComparison.Ordinal) == true;
                    var body = tts
                        ? "{\"models\":[{\"id\":\"tts-model-x\",\"type\":\"tts\",\"params\":{\"tts\":{\"voices\":[\"voice-a\",\"voice-b\"],\"default_voice\":\"voice-b\"}}}]}"
                        : "{\"data\":[{\"id\":\"stt-one\",\"type\":\"stt\"}]}";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                    ctx.Response.Close();
                    continue;
                }
                ctx.Response.ContentType = "application/json";
                var bytes = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"model-z\"},{\"id\":\"model-a\"}]}");
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
        try
        {
            // a bare host and a full chat/completions link both have to end up on /models
            var link = prefix + "chat/completions";
            var vm = new SettingsViewModel(new SettingsService(new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = link }] }), http);
            Assert.True(!vm.IsFirstRun && vm.WindowTitle == "Settings", "setup: a provider on file keeps the plain settings title");
            Assert.True(vm.Providers.Rows.Count == 1 && vm.Providers.Rows[0].Name == "p",
                "setup: the provider on file shows up as the first row");
            await Task.Delay(700); // the removed ctor reload debounced at 400ms: a fetch on open would have landed by now
            Assert.True(vm.Providers.Rows[0].Models.Count == 0, "setup: the dialog opens without fetching the model list (#0081)");
            vm.Providers.RefreshModelsCommand.Execute(null);
            for (var i = 0; i < 100 && vm.Providers.Rows[0].Models.Count == 0; i++) await Task.Delay(100);
            Assert.True(vm.Providers.Rows[0].Models.Count == 2, "setup: Refresh loads the model listing for the connection on file");
            Assert.True(vm.Providers.Rows[0].Model == "model-a", "setup: an empty provider model field takes the first listed model");
            for (var i = 0; i < 100 && !vm.Providers.ModelStatus.Contains("Using"); i++) await Task.Delay(100);
            Assert.True(vm.Providers.ModelStatus.Contains("Using"), $"setup: the status says which model it picked ({vm.Providers.ModelStatus})");

            for (var i = 0; i < 100 && vm.Slots.SpeechModels.Count == 0; i++) await Task.Delay(100);
            Assert.True(vm.Slots.SpeechModels.Count == 1 && vm.Slots.SpeechModels[0] == "stt-one",
                "setup: the speech field is filled from the provider's audio model list");

            for (var i = 0; i < 100 && vm.Slots.SoundModels.Count == 0; i++) await Task.Delay(100);
            Assert.True(vm.Slots.SoundModels.Count == 1 && vm.Slots.SoundModels[0] == "tts-model-x",
                "setup: the sound field lists only text-to-speech models");
            Assert.True(vm.Slots.SoundModel == "tts-model-x", $"setup: an empty sound model takes the published one ({vm.Slots.SoundModel})");
            Assert.True(vm.SoundVoices.SequenceEqual(["voice-a", "voice-b"]),
                $"setup: the voice list comes from the provider ({string.Join(",", vm.SoundVoices)})");
            Assert.True(vm.SoundVoice == "voice-b", $"setup: the published default voice fills the empty field ({vm.SoundVoice})");

            // a provider with no audio catalog keeps the chat ids on offer instead of an empty picker
            var plain = new SettingsViewModel(new SettingsService(new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "plain" }] }), http);
            plain.Providers.RefreshModelsCommand.Execute(null);
            for (var i = 0; i < 100 && plain.Slots.SpeechModels.Count == 0; i++) await Task.Delay(100);
            Assert.True(plain.Slots.SpeechModels.Count == 2 && plain.Slots.SpeechModels[1] == "model-z",
                $"setup: no audio catalog falls back to the chat ids ({string.Join(",", plain.Slots.SpeechModels)})");
            Assert.True(plain.Slots.SoundModels.Count == 0 && plain.SoundVoices.Count > 0 && plain.SoundVoices[0] == "alloy",
                "setup: a provider that publishes no voices keeps the OpenAI names");
            Assert.True(plain.SoundVoice == "", "setup: no published default voice leaves the field empty");

            // a hanging endpoint must fail the probe on its own timeout instead of pinning the dialog;
            // the client here allows 2 minutes, so only the probe's own bound can fire within the poll
            using var hangHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            var hang = new SettingsViewModel(new SettingsService(new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "hang" }] }), hangHttp);
            hang.Providers.TestConnectionCommand.Execute(null);
            for (var i = 0; i < 200 && !hang.Providers.ModelStatus.Contains("timed out"); i++) await Task.Delay(100);
            Assert.True(hang.Providers.ModelStatus.Contains("timed out"),
                $"setup: a hanging endpoint times the probe out ({hang.Providers.ModelStatus})");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Endpoints()
    {
        Assert.True(ProviderUrls.Endpoint("https://api.openai.com/v1") == "https://api.openai.com/v1/chat/completions", "endpoint: /v1 base");
        Assert.True(ProviderUrls.Endpoint("http://localhost:11434/") == "http://localhost:11434/v1/chat/completions", "endpoint: bare base");
        Assert.True(ProviderUrls.Endpoint("https://x/v1/chat/completions") == "https://x/v1/chat/completions", "endpoint: full path");
        Assert.True(ProviderUrls.Endpoint("https://api.vendor.example/v3/compat") == "https://api.vendor.example/v3/compat/chat/completions", "endpoint: /v3/compat base has a path, no /v1 inserted");
        Assert.True(ProviderUrls.Endpoint("https://api.vendor.example/") == "https://api.vendor.example/v1/chat/completions", "endpoint: bare host still gets /v1");
        Assert.True(ProviderUrls.Endpoint("https://gw/v1/acc/openrouter") == "https://gw/v1/acc/openrouter/chat/completions", "endpoint: mid-path /v1 gateway treated as full base");
        Assert.True(ProviderUrls.ModelsUrl("https://api.vendor.example/v3/compat") == "https://api.vendor.example/v3/compat/models", "models url: pathed base");
        Assert.True(ProviderUrls.ModelsUrl("http://localhost:11434") == "http://localhost:11434/v1/models", "models url: bare base");
        Assert.True(ProviderUrls.Endpoint("https://gw/v1?token=abc#f") == "https://gw/v1/chat/completions",
            "endpoint: a query and fragment on the base are dropped, the suffix lands on the path");
        var emptyBase = false;
        try { _ = ProviderUrls.Endpoint(""); } catch (HttpRequestException) { emptyBase = true; }
        Assert.True(emptyBase, "endpoint: an empty base URL fails as HttpRequestException, not a late InvalidOperationException");
        var blankBase = false;
        try { _ = ProviderUrls.ModelsUrl("   "); } catch (HttpRequestException) { blankBase = true; }
        Assert.True(blankBase, "endpoint: a blank base URL fails the same way on the models route");

        var intTier = false;
        try { _ = JsonSerializer.Deserialize<AppSettings>("{\"Tier\":99}", AppJson.Options); } catch (JsonException) { intTier = true; }
        Assert.True(intTier, "settings: a raw int enum value is rejected instead of loading as undefined");
        var clamped = new AppSettings { Tier = (QualityTier)99, SidebarWidth = 99999, WindowWidth = -5, WindowHeight = 0, SettingsTab = 99 };
        SettingsService.Normalize(clamped);
        Assert.True(clamped.Tier == QualityTier.Standard && clamped.SidebarWidth == AppSettings.MaxSidebarWidth
              && clamped.WindowWidth == 1040 && clamped.WindowHeight == 700
              && clamped.SettingsTab == AppSettings.SettingsTabCount - 1,
            "settings: Normalize clamps an undefined tier, out-of-range geometry and tab");

        Assert.True(Pricing.Cost(new TokenUsage(1_000_000, 500_000, Estimated: false, ReportedCost: 0), 10, 20) == 0,
            "pricing: a reported cost of 0 means the run was free, not billed via token*price");
        Assert.True(Pricing.Cost(new TokenUsage(1_000_000, 500_000, Estimated: false), 10, 20) == 20,
            "pricing: no reported cost still falls back to token*price");

        Assert.True(Jsons.TryParse("{\"a\":1}") is not null, "json slice: a matching closer parses");
        Assert.True(Jsons.TryParse("{\"a\":1]") is null, "json slice: a closer that does not match the opener is rejected");
        Assert.True(Jsons.TryParse("[1,2] trailing") is not null, "json slice: array opener still closes on ]");
        var dupes = new System.Collections.ObjectModel.ObservableCollection<string> { "x" };
        CollectionSync.InPlace(dupes, new List<string> { "x", "x" });
        Assert.True(dupes.Count == 2, "sync: value-equal duplicates are kept, not dropped");
        Assert.True(ProviderUrls.Endpoint("http://h:8080/chat/completions") == "http://h:8080/chat/completions",
            "endpoint: a root-level full endpoint is returned unchanged, no /v1 re-inserted");
        Assert.True(ProviderUrls.ModelsUrl("https://x?api_key=1") == "https://x/v1/models",
            "models url: a query on the base is dropped before the /v1 prefix");
        Assert.True(ProviderUrls.AudioUrl("https://x?api_key=1") == "https://x/v1/audio/transcriptions",
            "audio url: a query on the base is dropped before the /v1 prefix");
        var priceCatalog = new List<ModelListing>
        {
            new("gpt-4o-mini", 0.15, 0.6),
            new("free-model", null, 0.6),
        };
        Assert.True(CatalogApi.PublishedPriceFor(priceCatalog, "GPT-4o-Mini") is { } pp
              && pp.Input == 0.15 && pp.Output == 0.6, "autoprice: published pair found, case-insensitive");
        Assert.True(CatalogApi.PublishedPriceFor(priceCatalog, "free-model") is null, "autoprice: half-published pair ignored");
        Assert.True(CatalogApi.PublishedPriceFor(priceCatalog, "") is null
              && CatalogApi.PublishedPriceFor(priceCatalog, "unknown") is null, "autoprice: empty or unknown id yields nothing");

        var freeSse = SseParser.ParseSseUsage("data: {\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"cost\":0}}");
        Assert.True(freeSse is { ReportedCost: 0 }, "sse usage: a reported cost of 0 is preserved as free, not null");
        var strSse = SseParser.ParseSseUsage("data: {\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"cost\":\"0.0025\"}}");
        Assert.True(strSse is { ReportedCost: 0.0025 }, "sse usage: string cost parses cleanly");
        var nullSse = SseParser.ParseSseUsage("data: {\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"cost\":null}}");
        Assert.True(nullSse is { ReportedCost: null }, "sse usage: null cost falls back to null");

        var flatCatalog = CatalogApi.ParseCatalog(
            "[{\"id\":\"tts-1\",\"pricing\":{\"price_per_m_chars\":\"15.5\",\"price_per_minute\":null}}]");
        Assert.True(flatCatalog.Count == 1 && flatCatalog[0].PricePerMChars == 15.5 && flatCatalog[0].PricePerMinute is null,
            "catalog: string and null flat speech prices parse without throwing");
    }

    [Fact]
    public void CatalogEfforts()
    {
        var catalog = CatalogApi.ParseCatalog(
            "{\"data\":[" +
            "{\"id\":\"a\",\"reasoning\":{\"supported_efforts\":[\"max\",\"high\",\"low\"],\"default_effort\":\"high\"}," +
            " \"supported_parameters\":[\"reasoning_effort\"]}," +
            "{\"id\":\"b\",\"vendor\":{\"reasoning\":{\"supported\":[\"high\",\"low\"],\"default\":\"low\"}}}," +
            "{\"id\":\"c\",\"reasoning\":{\"mandatory\":true}}," +
            "{\"id\":\"d\",\"reasoning\":{\"supported_efforts\":[],\"supported_parameters\":[]}}]}");
        var a = catalog.First(m => m.Id == "a");
        Assert.True(a.Efforts!.SequenceEqual(["max", "high", "low"]) && a.DefaultEffort == "high",
            "models: OpenRouter supported_efforts keeps the provider's order and default");
        Assert.True(a.Parameters!.SequenceEqual(["reasoning_effort"]), "models: the accepted parameter names are parsed");
        var b = catalog.First(m => m.Id == "b");
        Assert.True(b.Efforts!.SequenceEqual(["high", "low"]) && b.DefaultEffort == "low" && b.Parameters is null,
            "models: a namespaced vendor effort list parses, and no parameter list is invented");
        Assert.True(catalog.First(m => m.Id == "c").Efforts is { Count: 0 } && catalog.First(m => m.Id == "c").DefaultEffort is null,
            "models: a model that publishes no effort selection gets an empty list");
        Assert.True(catalog.First(m => m.Id == "d").Efforts is { Count: 0 },
            "models: an empty effort array stays empty");
    }

    sealed class InMemoryMacOsKeychainBackend : IMacOsKeychainBackend
    {
        byte[]? masterKey;
        public bool IsAvailable => true;
        public int ProbeStatus() => 0;
        public byte[]? TryGetMasterKey() => masterKey is null ? null : (byte[])masterKey.Clone();
        public byte[]? GetOrCreateMasterKey() =>
            (byte[])(masterKey ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(NativeMacOsKeychainBackend.MasterKeyBytes)).Clone();
    }

    /// <summary>The key in settings.json is DPAPI ciphertext (or macOS Keychain-wrapped), and a plain key from an older file still loads.</summary>
    [Fact]
    public void KeyProtection()
    {
        using var macOsKeychainScope = OperatingSystem.IsMacOS()
            ? KeyProtector.UseTestBackend(new InMemoryMacOsKeychainBackend())
            : null;

        Assert.True(KeyProtector.Unprotect("") == "" && KeyProtector.Unprotect("sk-plain") == "sk-plain",
            "keys: a plain key from an older file is read as it stands");
        if (!KeyProtector.Available)
        {
            Assert.True(KeyProtector.Protect("sk-test") == "sk-test",
                "keys: this platform has no DPAPI, so the key stays as it is");
            return;
        }

        var sealedKey = KeyProtector.Protect("sk-test");
        Assert.True(sealedKey.StartsWith("enc:v1:") && !sealedKey.Contains("sk-test"), "keys: a key is written encrypted");
        Assert.True(KeyProtector.Unprotect(sealedKey) == "sk-test", "keys: the encrypted key decrypts for its own user");
        Assert.True(KeyProtector.Unprotect("enc:v1:bm90IGEgY2lwaGVy") == "", "keys: a ciphertext from elsewhere yields no key");

        var config = new ProviderConfig { Name = "p", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-secret" };
        var json = JsonSerializer.Serialize(config, AppJson.Options);
        var back = JsonSerializer.Deserialize<ProviderConfig>(json, AppJson.Options)!;
        Assert.True(!json.Contains("sk-secret") && back.ApiKey == "sk-secret",
            "keys: settings.json holds ciphertext, the app holds the key");
    }

    /// <summary>Every slot can name its own provider; the route is what the provider actually sends to.</summary>
    [Fact]
    public void MultiProviderRoutes()
    {
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "Vendor", BaseUrl = "https://a.example/v1", ApiKey = "key-a", Model = "a-default" },
                new ProviderConfig { Name = "OpenRouter", BaseUrl = "https://api.openrouter.ai/api/v1", ApiKey = "key-b" },
            ],
            BasicProvider = "openrouter", // a stored name matches case-insensitively
            BasicModel = "cheap",
            StandardProvider = "OpenRouter",
            StandardModel = "mid",
            BestModel = "strong",
            SpeechProvider = "OpenRouter",
            SpeechModel = "whisper-large-v3",
            SoundProvider = "gone", // a name the list no longer holds
        };

        var basic = settings.Route(QualityTier.Basic);
        Assert.True(basic.BaseUrl == "https://api.openrouter.ai/api/v1" && basic.ApiKey == "key-b" && basic.Model == "cheap",
            "multi: the Basic tier reaches its own provider, key and model");
        var standard = settings.Route(QualityTier.Standard);
        Assert.True(standard.BaseUrl == settings.Providers[1].BaseUrl && standard.ApiKey == "key-b" && standard.Model == "mid",
            "multi: the Standard tier routes to the same provider with another model");
        var best = settings.Route(QualityTier.Best);
        Assert.True(best.BaseUrl == settings.Providers[0].BaseUrl && best.ApiKey == "key-a" && best.Model == "strong",
            "multi: a tier that names no provider uses the first one on the list, with its own model");

        var speech = settings.SpeechRoute;
        Assert.True(speech.BaseUrl == settings.Providers[1].BaseUrl && speech.ApiKey == "key-b" && settings.EffectiveSpeechModel == "whisper-large-v3",
            "multi: the mic uploads to the provider its slot names");
        var sound = settings.SoundRoute;
        Assert.True(sound.BaseUrl == settings.Providers[0].BaseUrl && sound.Model == "" && settings.EffectiveSoundModel == "",
            "multi: a provider name that is gone falls back to the first one, and speech never borrows the chat model");
        Assert.True(settings.Route(QualityTier.Standard).Model == "mid" && settings.Providers[0].Model == "a-default",
            "multi: each provider keeps its own default model");

        Assert.True(!new AppSettings().HasProvider, "settings: no provider on file is a first run");
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, AppJson.Options), AppJson.Options)!;
        Assert.True(back.Providers.Count == 2 && back.Providers[1].ApiKey == "key-b" && back.Providers[1].Name == "OpenRouter"
              && back.Providers[0].Model == "a-default" && back.BasicProvider == "openrouter" && back.SoundProvider == "gone",
            "settings: the provider list and the slots that name them round-trip");

        settings.Tier = QualityTier.Basic;
        Assert.True(settings.ProviderLabel == "OpenRouter · cheap", $"label: names the provider and the model of the tier ({settings.ProviderLabel})");
    }

    /// <summary>Two mock endpoints: each tier has to reach the provider it names, with its own model.</summary>
    [Fact]
    public async Task MultiProviderDispatch()
    {
        var (listenerA, baseA, bodiesA) = await StartMock("Hallo");
        var (listenerB, baseB, bodiesB) = await StartMock("Hallo", "Hallo"); // Basic and Standard both come here
        try
        {
            var settings = new AppSettings
            {
                Providers =
                [
                    new ProviderConfig { Name = "first", BaseUrl = baseA, ApiKey = "key-a", Model = "shared" },
                    new ProviderConfig { Name = "second", BaseUrl = baseB, ApiKey = "key-b" },
                ],
                BasicProvider = "second",
                BasicModel = "cheap",
                StandardProvider = "second",
                StandardModel = "mid",
                BestModel = "strong",
            };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            await foreach (var _ in provider.TranslateAsync("one", "en", "de", new TranslationOptions(), QualityTier.Basic, TestContext.Current.CancellationToken)) { }
            await foreach (var _ in provider.TranslateAsync("two", "en", "de", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken)) { }
            await foreach (var _ in provider.TranslateAsync("three", "en", "de", new TranslationOptions(), QualityTier.Best, TestContext.Current.CancellationToken)) { }

            Assert.True(bodiesA.Count == 1 && bodiesA[0].Contains("\"model\":\"strong\""),
                "multi dispatch: the Best tier reaches the first provider with its own model");
            Assert.True(bodiesB.Count == 2 && bodiesB[0].Contains("\"model\":\"cheap\"") && bodiesB[1].Contains("\"model\":\"mid\""),
                $"multi dispatch: Basic and Standard reach the second provider, {bodiesB.Count} requests, one model each");
            Assert.True(!bodiesA.Any(b => b.Contains("\"model\":\"cheap\"")) && !bodiesB.Any(b => b.Contains("\"model\":\"strong\"")),
                "multi dispatch: no request leaks to the other provider");
        }
        finally
        {
            listenerA.Stop();
            listenerB.Stop();
        }
    }

    /// <summary>Two providers in one list: one picker per slot, and a pick sets provider and model together.</summary>
    [AvaloniaFact]
    public async Task SettingsMultiProvider()
    {
        var baseA = LocalPrefix().TrimEnd('/');
        var baseB = LocalPrefix().TrimEnd('/');
        // a-one exists on both, so it is the one id the pickers have to spell out
        using var listenerA = ModelsServer(baseA + "/", "[\"a-one\",\"a-two\"]");
        using var listenerB = ModelsServer(baseB + "/", "[\"a-one\",\"b-one\"]");
        await WithTempHomeAsync(async home =>
        {
            using var http = new HttpClient();
            var settings = TwoProviderSettings(baseA, baseB,
                vendorModel: "a-one", openrouterApiKey: "kb");
            var vm = new SettingsViewModel(settings, http);
            Assert.True(vm.Providers.Rows.Count == 2 && vm.Providers.Rows[0].Name == "vendor" && vm.Providers.Rows[1].Name == "openrouter",
                "settings: every provider is a row of the one list, none of them favoured");
            vm.Providers.RefreshModelsCommand.Execute(null);

            for (var i = 0; i < 100 && vm.Providers.Rows[1].Models.Count == 0; i++) await Task.Delay(100);
            Assert.True(vm.Providers.Rows[0].Models.SequenceEqual(["a-one", "a-two"]) && vm.Providers.Rows[1].Models.SequenceEqual(["a-one", "b-one"]),
                $"settings: each row lists its own provider's ids ({string.Join(",", vm.Providers.Rows[0].Models)} / {string.Join(",", vm.Providers.Rows[1].Models)})");
            Assert.True(vm.Providers.Rows[0].Model == "a-one" && vm.Providers.Rows[1].Model == "a-one",
                "settings: an empty row model is filled from that provider's own listing");

            // one picker per slot; only the shared id carries a provider prefix
            for (var i = 0; i < 100 && vm.Slots.BasicModels.Count == 0; i++) await Task.Delay(100);
            Assert.True(vm.Slots.BasicModels.SequenceEqual(["vendor · a-one", "a-two", "openrouter · a-one", "b-one"]),
                $"settings: the tier picker holds every provider's ids, prefixing only the shared one ({string.Join(",", vm.Slots.BasicModels)})");
            Assert.True(vm.Slots.BasicModels.SequenceEqual(vm.Slots.SpeechModels), "settings: speech offers the same ids (no audio catalog on these)");
            Assert.True(vm.Slots.BasicModelText == "", "settings: an untouched slot shows nothing");

            vm.Slots.BasicModelText = "a-two"; // unique: no prefix needed
            Assert.True(vm.Slots.BasicProvider == "vendor" && vm.Slots.BasicModel == "a-two",
                "settings: a bare id goes to the provider that lists it");

            vm.Slots.BasicModelText = "b-one";
            Assert.True(vm.Slots.BasicProvider == "openrouter" && vm.Slots.BasicModel == "b-one",
                "settings: another bare id moves the slot to the provider that offers it");

            vm.Slots.StandardModelText = "openrouter · a-one"; // the shared id, spelled out
            Assert.True(vm.Slots.StandardProvider == "openrouter" && vm.Slots.StandardModel == "a-one",
                "settings: a prefixed shared id picks that provider");

            vm.Slots.StandardModelText = "a-one"; // shared, and the slot's own provider holds it
            Assert.True(vm.Slots.StandardProvider == "openrouter" && vm.Slots.StandardModel == "a-one",
                "settings: a bare shared id keeps the provider the slot already had");

            vm.Slots.BestModelText = "openrouter · hand-typed";
            Assert.True(vm.Slots.BestProvider == "openrouter" && vm.Slots.BestModel == "hand-typed",
                "settings: a typed 'provider · id' routes there, listed or not");

            vm.Slots.BestModelText = "unknown-id";
            Assert.True(vm.Slots.BestProvider == "openrouter" && vm.Slots.BestModel == "unknown-id",
                "settings: an unlisted id stays on the provider the slot already had");

            vm.Slots.BestModelText = "";
            Assert.True(vm.Slots.BestProvider == "" && vm.Slots.BestModel == "",
                "settings: clearing the field hands the slot back to the first provider");

            // a provider without a model would send an empty model id, so the dialog refuses it
            vm.Providers.Rows[1].Model = "";
            vm.Slots.BestModelText = "openrouter";
            vm.SaveCommand.Execute(null);
            Assert.True(vm.Error.Contains("Pick a model for the Best tier"), $"settings: a provider without a model is refused ({vm.Error})");
            vm.Providers.Rows[1].Model = "b-one";
            vm.Slots.BestModelText = "";
            vm.SaveCommand.Execute(null);
            Assert.True(settings.Settings.Providers.Count == 2 && settings.Settings.Providers[1].Model == "b-one"
                  && settings.Settings.Providers[1].ApiKey == "kb",
                "settings: the list is saved as the only provider surface");
            Assert.True(settings.Settings.Route(QualityTier.Basic).BaseUrl == $"{baseB}/v1"
                  && settings.Settings.Route(QualityTier.Basic).Model == "b-one",
                "settings: the saved Basic tier routes to the provider it picked");
            Assert.True(settings.Settings.Route(QualityTier.Best).BaseUrl == $"{baseA}/v1"
                  && settings.Settings.Route(QualityTier.Best).Model == "a-one",
                "settings: an empty slot falls back to the first provider and its model");

            // a slot naming a provider that was removed falls back to the first row
            settings.Settings.Providers = [new ProviderConfig { Name = "only", BaseUrl = $"{baseA}/v1", Model = "a-one" }];
            var again = new SettingsViewModel(settings, http);
            again.Slots.StandardProvider = "openrouter"; // no such row any more
            again.SaveCommand.Execute(null);
            Assert.True(settings.Settings.StandardProvider == "", "settings: a stale provider name is dropped on save");
        });
    }

    /// <summary>Issue 5: a row whose /models hangs past its row timeout must not abort the walk - the
    /// audio-catalog calls then run on the already-expired row token, and that OperationCanceledException
    /// has to become a recorded failure, so later providers still load and OnCatalogsLoaded still runs.</summary>
    static async Task ReloadAbortKeepsWalking()
    {
        using var http = new HttpClient(new HangFirstProviderHandler());
        var vm = new SettingsViewModel(TwoProviderSettings("http://hang.test", "http://ok.test", "hang-model", "ok-model"), http);
        vm.Providers.TestConnectionCommand.Execute(null); // probe: the status names the failing provider
        // the hanging row burns its row timeout; the healthy row must still be walked afterwards
        for (var i = 0; i < 200 && vm.Providers.Rows[1].Models.Count == 0; i++) await Task.Delay(100);
        Assert.True(vm.Providers.Rows[1].Models.SequenceEqual(["ok-model"]),
            $"reload abort: a timed-out row does not abort the walk - the next provider still loads ({string.Join(",", vm.Providers.Rows[1].Models)})");
        for (var i = 0; i < 100 && vm.Slots.BasicModels.Count == 0; i++) await Task.Delay(100);
        Assert.True(vm.Slots.BasicModels.Contains("ok-model"),
            "reload abort: OnCatalogsLoaded ran and rebuilt the pickers from the surviving provider");
        for (var i = 0; i < 50 && !vm.Providers.ModelStatus.Contains("Connection failed"); i++) await Task.Delay(100);
        Assert.True(vm.Providers.ModelStatus.Contains("vendor: timed out"),
            $"reload abort: the status names the timed-out provider, not the generic timeout message ({vm.Providers.ModelStatus})");
    }

    /// <summary>Only the first provider hangs forever; the second answers one model and no audio catalog.</summary>
    sealed class HangFirstProviderHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host == "hang.test")
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // never answers: the row timeout must fire
            if (request.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound); // no audio catalog, like OpenAI
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"ok-model\"}]}", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Issue 6: a superseded reload must not clear ModelsLoading while the newer one still runs.</summary>
    static async Task ReloadSpinnerSurvivesSupersede()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var http = new HttpClient(new BlockingHandler(() => Interlocked.Increment(ref calls) == 1, gate));
        var vm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://block.test/v1", Model = "m" }],
        }), http);
        vm.Providers.TestConnectionCommand.Execute(null); // the first reload blocks inside the handler
        for (var i = 0; i < 100 && !vm.Providers.ModelsLoading; i++) await Task.Delay(50);
        Assert.True(vm.Providers.ModelsLoading, "spinner: the first reload sets ModelsLoading");
        vm.Providers.TestConnectionCommand.Execute(null); // supersedes the first reload
        await Task.Delay(500); // the cancelled first run reaches its finally in this window
        Assert.True(vm.Providers.ModelsLoading,
            "spinner: the superseded reload does not clear ModelsLoading while the newer one still runs");
        gate.SetResult(); // let the second reload's request answer
        for (var i = 0; i < 100 && vm.Providers.ModelsLoading; i++) await Task.Delay(100);
        Assert.True(!vm.Providers.ModelsLoading, "spinner: ModelsLoading clears once the newest reload finishes");
    }

    /// <summary>The first request holds until its own cancellation; later ones wait on the gate, then list one model.</summary>
    sealed class BlockingHandler(Func<bool> holdsFirst, TaskCompletionSource gate) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (holdsFirst())
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (request.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"m\"}]}", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Each provider publishes its own effort lists; a tier reads only the list of the model it sends to.</summary>
    [AvaloniaFact]
    public async Task PerProviderEfforts()
    {
        var baseA = LocalPrefix().TrimEnd('/');
        var baseB = LocalPrefix().TrimEnd('/');
        // a namespaced shape: the list sits one level down, under vendor.reasoning.supported
        using var vendor = CatalogServer(baseA + "/",
            "{\"data\":[{\"id\":\"shared/gpt-5\",\"vendor\":{\"reasoning\":{\"supported\":[\"high\",\"medium\",\"low\"],\"default\":\"medium\"}}}]}");
        // OpenRouter's shape: reasoning.supported_efforts, highest first, plus default_effort
        using var openrouter = CatalogServer(baseB + "/",
            "{\"data\":[{\"id\":\"shared/gpt-5\",\"supported_parameters\":[\"reasoning_effort\",\"include_reasoning\"],"
            + "\"reasoning\":{\"supported_efforts\":[\"max\",\"xhigh\",\"high\"],\"default_effort\":\"high\"}},"
            + "{\"id\":\"only/here\",\"reasoning\":{\"supported_efforts\":[\"minimal\"]}},"
            // an object-form reasoning model: it takes efforts, but not as reasoning_effort
            + "{\"id\":\"object/only\",\"supported_parameters\":[\"reasoning\"],"
            + "\"reasoning\":{\"supported_efforts\":[\"high\",\"low\"]}}]}");
        try
        {
            using var http = new HttpClient();
            var settings = TwoProviderSettings(baseA, baseB,
                "shared/gpt-5", "only/here");
            var vm = new SettingsViewModel(settings, http);
            vm.Providers.RefreshModelsCommand.Execute(null);
            for (var i = 0; i < 100 && (vm.Providers.Rows[0].ChatCatalog.Count == 0 || vm.Providers.Rows[1].ChatCatalog.Count == 0); i++)
                await Task.Delay(100);

            // both providers publish "shared/gpt-5" with different lists: the tier must read its own provider's
            Assert.True(vm.Providers.Rows[0].ChatCatalog.Count == 1 && vm.Providers.Rows[1].ChatCatalog.Count == 3,
                $"efforts: every provider keeps its own catalog instead of one merged by model id "
                + $"({vm.Providers.Rows[0].ChatCatalog.Count}/{vm.Providers.Rows[1].ChatCatalog.Count})");

            vm.Slots.BasicProvider = "vendor";
            vm.Slots.BasicModel = "shared/gpt-5";
            vm.Slots.StandardProvider = "openrouter";
            vm.Slots.StandardModel = "shared/gpt-5";
            for (var i = 0; i < 50 && !vm.Slots.BasicEfforts.Any(c => c.Value == "low"); i++) await Task.Delay(100);

            Assert.True(vm.Slots.BasicEfforts.Select(c => c.Value).SequenceEqual(["", "high", "medium", "low"]),
                $"efforts: the Basic tier offers the vendor's list for its model ({string.Join(",", vm.Slots.BasicEfforts.Select(c => c.Value))})");
            Assert.True(vm.Slots.StandardEfforts.Select(c => c.Value).SequenceEqual(["", "max", "xhigh", "high"]),
                $"efforts: the Standard tier offers OpenRouter's list for the same model id ({string.Join(",", vm.Slots.StandardEfforts.Select(c => c.Value))})");
            Assert.True(vm.Slots.BestEfforts.Select(c => c.Value).SequenceEqual(["", "high", "medium", "low"]),
                $"efforts: an empty Best slot takes the first provider and its list ({string.Join(",", vm.Slots.BestEfforts.Select(c => c.Value))})");

            // the shared choice is their union, so any tier can be given any effort the setup knows
            var shared = vm.Slots.EffortChoices.Select(c => c.Value).ToList();
            Assert.True(shared.Contains("low") && shared.Contains("xhigh") && shared.Contains("minimal"),
                $"efforts: the all-tiers list is the union across providers ({string.Join(",", shared)})");

            // the provider published a parameter list without reasoning_effort: the model would ignore it
            vm.Slots.StandardModel = "object/only";
            Assert.True(vm.Slots.StandardEfforts.Select(c => c.Value).SequenceEqual([""]),
                $"efforts: a model that does not accept reasoning_effort offers only the provider default ({string.Join(",", vm.Slots.StandardEfforts.Select(c => c.Value))})");
            vm.Slots.StandardModel = "shared/gpt-5";

            // a model whose provider publishes nothing falls back to the common vocabulary
            vm.Slots.BestProvider = "openrouter";
            vm.Slots.BestModel = "unlisted-model";
            await Task.Delay(50);
            Assert.True(vm.Slots.BestEfforts.Select(c => c.Value).Contains("none") && vm.Slots.BestEfforts.Count > 4,
                "efforts: a model no listing describes falls back to the common names");

        }
        finally
        {
            vendor.Stop();
            openrouter.Stop();
        }
    }

    [Fact]
    public async Task ModelsListing()
    {
        var prefix = LocalPrefix();
        string? seenAuth = null;
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var calls = 0;
        _ = Task.Run(async () =>
        {
            while (calls < 3)
            {
                var ctx = await listener.GetContextAsync();
                seenAuth = ctx.Request.Headers["Authorization"];
                ctx.Response.ContentType = "application/json";
                if (calls == 2) ctx.Response.StatusCode = 401;
                var payload = calls switch
                {
                    0 => "{\"data\":[{\"id\":\"model-z\",\"pricing\":{\"prompt\":\"0.000003\",\"completion\":\"0.000015\"},\"vendor\":{\"reasoning\":{\"supported\":[\"max\",\"xhigh\",\"high\",\"medium\",\"low\",\"minimal\"],\"default\":\"medium\"}}},{\"id\":\"model-a\",\"reasoning\":{\"supported_efforts\":[\"high\",\"low\"]}},{\"id\":\"model-a\"}]}",
                    1 => "total garbage not json",
                    _ => "{\"error\":{\"message\":\"Incorrect API key provided\",\"type\":\"invalid_request_error\"}}",
                };
                var bytes = Encoding.UTF8.GetBytes(payload);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
                calls++;
            }
        }, TestContext.Current.CancellationToken);
        try
        {
            using var http = new HttpClient();
            var catalog = await CatalogApi.ListModelCatalogAsync(http, prefix + "v3/compat", "test-key", TestContext.Current.CancellationToken);
            Assert.True(seenAuth == "Bearer test-key", "models: key sent as bearer");
            Assert.True(catalog.Count == 2 && catalog[0].Id == "model-a" && catalog[1].Id == "model-z", "models: data shape parsed, sorted, deduped");
            Assert.True(catalog[1].PromptPerMTok is { } prompt && Math.Abs(prompt - 3) < 0.001 &&
                  catalog[1].CompletionPerMTok is { } completion && Math.Abs(completion - 15) < 0.001,
                "models: published per-token prices become per-1M prices");
            Assert.True(catalog[0].PromptPerMTok is null, "models: a model without pricing stays unpriced");
            Assert.True(catalog[1].Efforts is ["max", "xhigh", "high", "medium", "low", "minimal"] &&
                  catalog[1].DefaultEffort == "medium", "models: a namespaced reasoning effort list is parsed");
            Assert.True(catalog[0].Efforts is ["high", "low"], "models: openrouter supported_efforts parsed");
            var none = await CatalogApi.ListModelsAsync(http, prefix + "v3/compat", null, TestContext.Current.CancellationToken);
            Assert.True(none.Count == 0, "models: garbage response yields empty list");
            try
            {
                await CatalogApi.ListModelsAsync(http, prefix + "v3/compat", "bad-key", TestContext.Current.CancellationToken);
                Assert.Fail("models: 401 surfaces as an error");
            }
            catch (HttpRequestException ex)
            {
                Assert.True(ex.StatusCode == HttpStatusCode.Unauthorized,
                    "models: the status rides on the exception so the UI can map it");
                Assert.True(ex.Message.Contains("Incorrect API key provided"),
                    $"models: 401 surfaces the provider's message ({ex.Message})");
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Per-provider extra models: hand-entered ids offered in the slot pickers beside the /models
    /// listing, persisted on save, and listed by the header switcher without contacting the provider.</summary>
    [AvaloniaFact]
    public async Task ExtraModelsOffered()
    {
        var prefix = LocalPrefix();
        using var server = ModelsServer(prefix, "[{\"id\":\"model-a\"},{\"id\":\"model-b\"}]");
        await WithTempHomeAsync(async dir =>
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var settingsService = new SettingsService(new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "model-a" }],
            });
            var vm = new SettingsViewModel(settingsService, http);
            var row = vm.Providers.Rows[0];

            // (a) the pickers union the listing with the deduped extras
            row.ExtraModels.Add(new ExtraModelRow("model-x", row.Models, row.RemoveExtraModel, row.OnExtraModelEdited));
            row.ExtraModels.Add(new ExtraModelRow("model-y", row.Models, row.RemoveExtraModel, row.OnExtraModelEdited));
            row.ExtraModels.Add(new ExtraModelRow("", row.Models, row.RemoveExtraModel, row.OnExtraModelEdited));
            row.ExtraModels.Add(new ExtraModelRow("MODEL-X", row.Models, row.RemoveExtraModel, row.OnExtraModelEdited));
            Assert.True(row.AllChatIds.Contains("model-x"),
                "extra models: adding a row invalidates the cached id list via CollectionChanged (#0075/#0077)");
            vm.Providers.RefreshModelsCommand.Execute(null);
            for (var i = 0; i < 100 && row.Models.Count == 0; i++) await Task.Delay(100);
            vm.OnExtraModelsChanged();
            Assert.True(row.Models.SequenceEqual(["model-a", "model-b"]),
                "extra models: the /models listing itself is untouched by the extras");
            Assert.True(vm.Slots.StandardModels.SequenceEqual(["model-a", "model-b", "model-x", "model-y"]),
                $"extra models: the picker unions listing and extras, deduped ({string.Join(",", vm.Slots.StandardModels)})");

            ProvidersViewModel.Fill(row.Models, ["model-a", "model-b", "model-c"]);
            Assert.True(row.AllChatIds.Contains("model-c"),
                "extra models: a refilled /models listing invalidates the cached id list");
            vm.OnExtraModelsChanged();
            Assert.True(vm.Slots.StandardModels.Contains("model-c"),
                "extra models: the picker follows the refilled listing");

            // (b) an id two providers offer is labelled with the provider name; the Id setter wires the pickers
            vm.Providers.AddProviderCommand.Execute(null);
            var p2 = vm.Providers.Rows[1];
            p2.Name = "p2";
            var extra = new ExtraModelRow(null, p2.Models, p2.RemoveExtraModel, p2.OnExtraModelEdited);
            p2.ExtraModels.Add(extra);
            extra.Id = "model-x";
            Assert.True(vm.Slots.StandardModels.Contains("p · model-x") && vm.Slots.StandardModels.Contains("p2 · model-x"),
                $"extra models: a shared extra id carries the provider prefix ({string.Join(",", vm.Slots.StandardModels)})");

            // (c) save round-trips the normalized list
            vm.SaveCommand.Execute(null);
            var loaded = SettingsService.Load();
            Assert.True(loaded.Providers.Count >= 1 && loaded.Providers[0].ExtraModels.SequenceEqual(["model-x", "model-y"]),
                $"extra models: save round-trips the normalized list ({string.Join(",", loaded.Providers[0].ExtraModels)})");

            // (d) the header switcher lists only the user-added models: default + extras, not the listing
            var tvm = NewTranslateVm(settingsService.Settings, dir, http);
            await tvm.LoadModelMenuAsync();
            Assert.True(tvm.ModelChoices.Select(c => c.Id).SequenceEqual(["model-a", "model-x", "model-y"])
                && tvm.ModelChoices[0].IsCurrent && !tvm.ModelChoices.Any(c => c.Id == "model-b"),
                $"extra models: the switcher lists default + extras only, no /models listing ({string.Join(",", tvm.ModelChoices.Select(c => c.Id))})");

            // (e) the switcher never contacts the provider: a dead endpoint still lists default + extras
            var deadPrefix = LocalPrefix();
            using var dead = StartMock(deadPrefix, async ctx =>
            {
                try { ctx.Response.StatusCode = 404; }
                catch (Exception) { /* the client went away */ }
                finally { ctx.Response.Close(); }
            });
            var settings2 = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = deadPrefix + "v1", Model = "model-a",
                    ExtraModels = ["model-x", "model-y"] }],
            };
            var tvm2 = NewTranslateVm(settings2, dir, http);
            await tvm2.LoadModelMenuAsync();
            Assert.True(tvm2.ModelChoices.Select(c => c.Id).SequenceEqual(["model-a", "model-x", "model-y"])
                  && tvm2.ModelChoices[0].IsCurrent && tvm2.ModelMenuStatus == "",
                "extra models: the switcher lists default + extras without a /models answer");
        });
    }

    [AvaloniaFact]
    public async Task SettingsWindowAutoLoadsCatalogsOnOpen()
    {
        var prefix = LocalPrefix();
        using var server = ModelsServer(prefix, "[{\"id\":\"auto-a\"},{\"id\":\"auto-b\"}]");
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SettingsService(new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "auto-a" }],
                SettingsTab = 1,
            });
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var vm = new SettingsViewModel(settings, http);
            var window = new SettingsWindow(vm, new History(dir));
            window.Show();
            try
            {
                for (var i = 0; i < 100 && vm.Providers.Rows[0].Models.Count == 0; i++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(50);
                }
                Assert.Equal(["auto-a", "auto-b"], vm.Providers.Rows[0].Models);
                Assert.Equal(["auto-a", "auto-b"], vm.Slots.StandardProviderModels);
                Assert.False(vm.IsDirty);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task DiskCatalogCacheSurvivesRestartAndRespectsTtl()
    {
        var prefix = LocalPrefix();
        var calls = 0;
        var payload = "[{\"id\":\"m1\"},{\"id\":\"m2\"}]";
        using var server = StartMock(prefix, async ctx =>
        {
            try
            {
                ctx.Response.StatusCode = 404;
                if (string.Equals(ctx.Request.Url?.AbsolutePath, "/v1/models", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref calls);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"data\":" + payload + "}"));
                }
            }
            catch (Exception) { }
            finally { ctx.Response.Close(); }
        });

        await WithTempHomeAsync(async dir =>
        {
            const string secretKey = "sk-cache-secret-never-on-disk";
            var app = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = secretKey, Model = "m1" }],
                SettingsTab = 1,
            };
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

            // First open fetches from network and writes models-cache.json without plaintext API key.
            var vm1 = new SettingsViewModel(new SettingsService(app), http);
            var w1 = new SettingsWindow(vm1, new History(dir));
            w1.Show();
            try
            {
                for (var i = 0; i < 100 && vm1.Providers.Rows[0].Models.Count == 0; i++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(50);
                }
                Assert.Equal(1, calls);
                Assert.Equal(["m1", "m2"], vm1.Providers.Rows[0].Models);
            }
            finally { w1.Close(); }

            var cacheFile = Path.Combine(dir, "models-cache.json");
            Assert.True(File.Exists(cacheFile));
            var cacheJson = File.ReadAllText(cacheFile);
            Assert.DoesNotContain(secretKey, cacheJson);

            // Fresh SettingsService (app restart): fresh cache hydrates immediately and skips HTTP on open.
            var vm2 = new SettingsViewModel(new SettingsService(app), http);
            Assert.Equal(["m1", "m2"], vm2.Providers.Rows[0].Models);
            Assert.Equal(["m1", "m2"], vm2.Slots.StandardProviderModels);
            Assert.False(vm2.Providers.NeedsCatalogLoad);
            Assert.False(vm2.Providers.ShowLoadHint);
            var w2 = new SettingsWindow(vm2, new History(dir));
            w2.Show();
            try
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                await Task.Delay(150);
                Assert.Equal(1, calls);
            }
            finally { w2.Close(); }

            // Expired cache (> 24h): stale models hydrate immediately, and SettingsWindow revalidates in background.
            var staleTime = DateTimeOffset.UtcNow.AddHours(-25);
            using var doc = JsonDocument.Parse(cacheJson);
            var mutated = cacheJson.Replace(
                doc.RootElement.GetProperty("Entries")[0].GetProperty("FetchedAtUtc").GetString()!,
                staleTime.ToString("O"));
            File.WriteAllText(cacheFile, mutated);

            payload = "[{\"id\":\"m1\"},{\"id\":\"m2\"},{\"id\":\"m3\"}]";
            var vm3 = new SettingsViewModel(new SettingsService(app), http);
            Assert.Equal(["m1", "m2"], vm3.Providers.Rows[0].Models);
            Assert.True(vm3.Providers.NeedsCatalogLoad);
            Assert.False(vm3.Providers.ShowLoadHint);
            var w3 = new SettingsWindow(vm3, new History(dir));
            w3.Show();
            try
            {
                for (var i = 0; i < 100 && !vm3.Providers.Rows[0].Models.Contains("m3"); i++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(50);
                }
                Assert.Equal(2, calls);
                Assert.Equal(["m1", "m2", "m3"], vm3.Providers.Rows[0].Models);
            }
            finally { w3.Close(); }
        });
    }

    [Fact]
    public void PartialBaseUrlDoesNotThrowInHints() => WithTempHome(_ =>
    {
        var vm = new SettingsViewModel(new SettingsService(new AppSettings()));
        vm.Providers.Rows[0].BaseUrl = "http";
        Assert.Contains("/audio/transcriptions", vm.SpeechUrlHint);
        Assert.Contains("/audio/speech", vm.SoundUrlHint);

        vm.Providers.Rows[0].BaseUrl = "not a url";
        Assert.Contains("/audio/transcriptions", vm.SpeechUrlHint);
        Assert.Contains("/audio/speech", vm.SoundUrlHint);
    });

    [Fact]
    public async Task ConfiguredProxyAndCustomHeadersTransport()
    {
        var proxySettings = new AppSettings();
        var proxy = new ConfiguredProxy(proxySettings);
        var target = new Uri("https://api.example.com/v1/chat/completions");
        Assert.True(proxy.IsBypassed(target));
        Assert.Null(proxy.Credentials);

        Assert.False(ProviderHttp.TryParseProxyUri("http://alice:s3cr3t@127.0.0.1:8888", out _));
        proxySettings.ProxyUrl = "https://alice:s3cr3t@127.0.0.1:8888";
        Assert.False(proxy.IsBypassed(target));
        Assert.Equal(new Uri("https://127.0.0.1:8888"), new Uri(proxy.GetProxy(target)!.GetLeftPart(UriPartial.Authority)));
        var creds = proxy.Credentials?.GetCredential(target, "Basic");
        Assert.Equal("alice", creds?.UserName);
        Assert.Equal("s3cr3t", creds?.Password);

        // WithHeaders respects security guards
        using var req = new HttpRequestMessage(HttpMethod.Post, target);
        ProviderHttp.WithAuth(req, "secret-key");
        ProviderHttp.WithHeaders(req,
        [
            new CustomHeader { Name = "X-Title", Value = "Hakata" },
            new CustomHeader { Name = "Host", Value = "evil.com" },
            new CustomHeader { Name = "Authorization", Value = "Bearer override" },
            new CustomHeader { Name = "X-Bad\r\nInjected", Value = "1" },
            new CustomHeader { Name = "X-BadVal", Value = "a\nb" },
        ]);
        Assert.Equal("Bearer secret-key", req.Headers.Authorization?.ToString());
        Assert.True(req.Headers.TryGetValues("X-Title", out var titles) && titles.Single() == "Hakata");
        Assert.False(req.Headers.Contains("Host"));
        Assert.False(req.Headers.Contains("X-BadVal"));

        // OpenAiCompatibleProvider sends temperature, max_tokens, and custom headers
        var captured = new List<(string Body, Dictionary<string, string> Headers)>();
        var handler = new CaptureHandler(async r =>
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync();
            var hdrs = r.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            captured.Add((body, hdrs));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
            };
        });
        using var http = new HttpClient(handler);
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m1" }],
            Temperature = 0.85,
            MaxTokens = 512,
            CustomHeaders = [new CustomHeader { Name = "X-App", Value = "hakata-test" }],
        };
        var provider = new OpenAiCompatibleProvider(http, settings);
        await foreach (var _ in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, CancellationToken.None)) { }

        Assert.Single(captured);
        using (var doc = JsonDocument.Parse(captured[0].Body))
        {
            Assert.Equal(0.85, doc.RootElement.GetProperty("temperature").GetDouble(), 3);
            Assert.Equal(512, doc.RootElement.GetProperty("max_tokens").GetInt32());
        }
        Assert.Equal("hakata-test", captured[0].Headers["X-App"]);

        // MaxTokens=0 omits max_tokens; reasoning effort omits temperature
        settings.MaxTokens = 0;
        settings.StandardEffort = "medium";
        await foreach (var _ in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, CancellationToken.None)) { }
        Assert.Equal(2, captured.Count);
        using (var doc = JsonDocument.Parse(captured[1].Body))
        {
            Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
            Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
            Assert.Equal("medium", doc.RootElement.GetProperty("reasoning_effort").GetString());
        }
    }

    /// <summary>Concurrent catalog cache reads and writes must not throw.</summary>
    [Fact]
    public async Task SettingsServiceCatalogCacheThreadSafety()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true };
            var svc = new SettingsService(settings);
            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            {
                for (var j = 0; j < 20; j++)
                {
                    svc.SetCachedCatalogs($"https://api{i}.example.com/v1", $"key-{j % 3}",
                        new CachedCatalogs([new ModelListing("m1", 0, 0)], [], [], DateTimeOffset.UtcNow));
                    _ = svc.GetCachedCatalogs($"https://api{i}.example.com/v1", $"key-{j % 3}");
                }
            })).ToArray();
            await Task.WhenAll(tasks);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    [Fact]
    public async Task CrossOriginSpeechAndSoundOverridesDoNotSendProviderCredentialsOrCustomHeaders()
    {
        string? seenSpeechAuth = null;
        bool seenSpeechCustom = false;
        string? seenSoundAuth = null;
        bool seenSoundCustom = false;

        using var http = new HttpClient(new CaptureHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.Contains("transcriptions", StringComparison.Ordinal) == true)
            {
                seenSpeechAuth = req.Headers.Authorization?.ToString();
                seenSpeechCustom = req.Headers.Contains("X-Custom");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"text\":\"hello\"}", Encoding.UTF8, "application/json"),
                });
            }
            seenSoundAuth = req.Headers.Authorization?.ToString();
            seenSoundCustom = req.Headers.Contains("X-Custom");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg") } },
            });
        }));

        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-secret", Model = "gpt-4o" }],
            CustomHeaders = [new CustomHeader { Name = "X-Custom", Value = "v1" }],
            SpeechUrl = "http://localhost:8000/v1/audio/transcriptions",
            SoundUrl = "https://other-tts.example.com/v1/audio/speech",
        };
        var provider = new OpenAiCompatibleProvider(http, settings);
        var transcript = await provider.TranscribeAsync([0, 1, 2], TestContext.Current.CancellationToken);
        var (audio, _, _) = await provider.SpeakAsync("hello", TestContext.Current.CancellationToken);

        Assert.Equal("hello", transcript);
        Assert.Equal(3, audio.Length);
        Assert.Null(seenSpeechAuth);
        Assert.False(seenSpeechCustom);
        Assert.Null(seenSoundAuth);
        Assert.False(seenSoundCustom);

        // Same-origin override still sends credentials and custom headers.
        settings.SoundUrl = "https://api.openai.com/v1/audio/speech";
        _ = await provider.SpeakAsync("hello", TestContext.Current.CancellationToken);
        Assert.Equal("Bearer sk-secret", seenSoundAuth);
        Assert.True(seenSoundCustom);
    }

    [Fact]
    public void ConfiguredProxyBypassesLoopbackHostsOnly()
    {
        var proxy = new ConfiguredProxy(new AppSettings { ProxyUrl = "http://proxy.example.com:8080" });
        Assert.True(proxy.IsBypassed(new Uri("http://localhost:11434/v1/chat/completions")));
        Assert.True(proxy.IsBypassed(new Uri("http://sub.localhost:11434/v1")));
        Assert.True(proxy.IsBypassed(new Uri("http://127.0.0.1:1234/v1")));
        Assert.True(proxy.IsBypassed(new Uri("http://[::1]:11434/v1")));
        Assert.False(proxy.IsBypassed(new Uri("https://api.opper.ai/v1/chat/completions")));
    }

    [AvaloniaFact]
    public void PrimaryDeleteCollisionRenameAndOnboardingReconcileProviderSlots()
    {
        using var http = new HttpClient();

        // 1. Removing Providers[0] clears implicit-default slot models/efforts so they do not leak onto the next provider.
        var s1 = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k1", Model = "gpt-4o" },
                new ProviderConfig { Name = "Ollama", BaseUrl = "http://localhost:11434/v1", Model = "llama3.2" },
            ],
            BestProvider = "",
            BestModel = "o3",
            BestEffort = "high",
            SpeechProvider = "",
            SpeechModel = "whisper-1",
            StandardProvider = "Ollama",
            StandardModel = "llama3.2",
        };
        var vm1 = new SettingsViewModel(new SettingsService(s1), http);
        vm1.Providers.RemoveProvider(vm1.Providers.Rows[0]);
        Assert.Equal("", vm1.Slots.BestModel);
        Assert.Equal("", vm1.Slots.BestEffort);
        Assert.Equal("", vm1.Slots.SpeechModel);
        Assert.Equal("Ollama", vm1.Slots.StandardProvider);
        Assert.Equal("llama3.2", vm1.Slots.StandardModel);

        // 2. Renaming a provider transiently through another provider's name must not hijack the other provider's slots.
        var s2 = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI US", BaseUrl = "https://us.example.com/v1", ApiKey = "k1", Model = "m1" },
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://eu.example.com/v1", ApiKey = "k2", Model = "m2" },
            ],
            StandardProvider = "OpenAI US",
            BestProvider = "OpenAI",
        };
        var vm2 = new SettingsViewModel(new SettingsService(s2), http);
        vm2.Providers.Rows[0].Name = "OpenAI"; // transient collision
        vm2.Providers.Rows[0].Name = "OpenAI UK";
        Assert.Equal("OpenAI UK", vm2.Slots.StandardProvider);
        Assert.Equal("OpenAI", vm2.Slots.BestProvider);

        // 3. Re-running Onboarding reconciles renamed and deleted providers across slots.
        var s3 = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k1", Model = "gpt-4o" },
                new ProviderConfig { Name = "DeepSeek", BaseUrl = "https://api.deepseek.com/v1", ApiKey = "k2", Model = "deepseek-reasoner" },
                new ProviderConfig { Name = "Temp", BaseUrl = "https://temp.example.com/v1", ApiKey = "k3", Model = "temp-m" },
            ],
            BestProvider = "DeepSeek",
            BestModel = "deepseek-reasoner",
            BestEffort = "high",
            StandardProvider = "Temp",
            StandardModel = "temp-m",
            StandardEffort = "medium",
        };
        using var ob = new OnboardingViewModel(new SettingsService(s3), http);
        ob.EditAddedProviderCommand.Execute(ob.AddedProviders[1]);
        ob.ProviderName = "DeepSeek Prod";
        ob.AddAnotherProviderCommand.Execute(null);
        ob.RemoveAddedProviderCommand.Execute(ob.AddedProviders[2]);
        ob.Step = 3;
        ob.NextCommand.Execute(null);
        Assert.Equal("DeepSeek Prod", s3.BestProvider);
        Assert.Equal("deepseek-reasoner", s3.BestModel);
        Assert.Equal("", s3.StandardProvider);
        Assert.Equal("", s3.StandardModel);
        Assert.Equal("", s3.StandardEffort);

        // 4. Main Window ModelMenuViewModel.PickModel switches via session override across providers without leaking BestEffort or mutating Settings.
        var s4 = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k1", Model = "o3", ExtraModels = ["gpt-4o"] },
                new ProviderConfig { Name = "Opper", BaseUrl = "https://api.opper.ai/v1", ApiKey = "k2", Model = "glm-5.3-flash" },
            ],
            BestProvider = "OpenAI",
            BestModel = "o3",
            BestEffort = "high",
        };
        var menu = new ModelMenuViewModel(new SettingsService(s4), () => QualityTier.Best, _ => { }, () => { });
        menu.LoadModelMenuAsync().GetAwaiter().GetResult();
        var opperChoice = Assert.Single(menu.ModelChoices, c => c.Provider == "Opper" && c.Id == "glm-5.3-flash");
        menu.PickModel(opperChoice);
        Assert.Equal("Opper", menu.ActiveRoute.Provider);
        Assert.Equal("glm-5.3-flash", menu.ActiveRoute.Model);
        Assert.Equal("", menu.ActiveRoute.Effort);
        Assert.Equal("OpenAI", s4.BestProvider);
        Assert.Equal("o3", s4.BestModel);
        Assert.Equal("high", s4.BestEffort);
    }

    [Fact]
    public async Task ModelMenuReconcileDropsUrllessOverrideAndRefreshesChoices()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Primary", BaseUrl = "https://primary.example/v1", Model = "p-model", ExtraModels = ["p-extra"] },
                new ProviderConfig { Name = "Secondary", BaseUrl = "https://secondary.example/v1", Model = "s-model" },
            ],
            StandardProvider = "Primary",
            StandardModel = "p-model",
        };
        var menu = new ModelMenuViewModel(new SettingsService(settings), () => QualityTier.Standard, _ => { }, () => { });
        await menu.LoadModelMenuAsync();

        var secChoice = Assert.Single(menu.ModelChoices, c => c.Provider == "Secondary" && c.Id == "s-model");
        menu.PickModel(secChoice);
        Assert.True(menu.HasOverride);
        Assert.Equal("Secondary", menu.ActiveRoute.Provider);

        // Clearing BaseUrl on the overridden provider must drop sessionOverride and remove URL-less provider from ModelChoices immediately.
        settings.Providers[1].BaseUrl = "";
        menu.ReconcileAfterSettingsSaved();
        Assert.False(menu.HasOverride);
        Assert.Equal("Primary", menu.ActiveRoute.Provider);
        Assert.Equal("p-model", menu.ActiveRoute.Model);
        Assert.DoesNotContain(menu.ModelChoices, c => ProviderConfig.SameName(c.Provider, "Secondary"));

        // When sessionOverride is already null and menu was opened (ModelMenuTitle.Length > 0),
        // removing a provider and adding ExtraModels still refreshes ModelChoices.
        settings.Providers.RemoveAt(1);
        settings.Providers[0].ExtraModels = ["p-extra", "p-new"];
        menu.ReconcileAfterSettingsSaved();

        Assert.DoesNotContain(menu.ModelChoices, c => c.Provider == "Secondary");
        Assert.Contains(menu.ModelChoices, c => c.Id == "p-new");
    }

    [Fact]
    public async Task ProviderProbeServiceValidateBaseUrlAndExternalCancellation()
    {
        Assert.False(ProviderProbeService.ValidateBaseUrl("", "Demo", out _, out var missingErr, "Enter URL"));
        Assert.Equal("Enter URL", missingErr);
        Assert.False(ProviderProbeService.ValidateBaseUrl("   ", "Demo", out _, out var defaultMissingErr));
        Assert.Equal(Loc.T("Validation_ProviderMissingBaseUrl"), defaultMissingErr);

        foreach (var badUrl in new[] { "https:///v1", "http:///models", "http://:8080/v1", "ftp://api.example.com/v1" })
        {
            Assert.False(ProviderProbeService.ValidateBaseUrl(badUrl, "Demo", out _, out var badErr), $"Expected invalid URL: {badUrl}");
            Assert.Equal(Loc.T("Validation_ProviderInvalidBaseUrl", "Demo"), badErr);
        }

        Assert.True(ProviderProbeService.ValidateBaseUrl("  https://api.example.com/v1  ", "Demo", out var trimmedCloud, out var cloudErr));
        Assert.Equal("https://api.example.com/v1", trimmedCloud);
        Assert.Null(cloudErr);
        Assert.True(ProviderProbeService.ValidateBaseUrl("http://localhost:11434", "Local", out var trimmedLocal, out var localErr));
        Assert.Equal("http://localhost:11434", trimmedLocal);
        Assert.Null(localErr);

        // 1. Cancelling external token during /models propagates OperationCanceledException without caching.
        const string url1 = "https://cancel-models.example/v1";
        using var svc1 = new SettingsService(new AppSettings { PersistenceDisabled = true });
        using var cts1 = new CancellationTokenSource();
        using var http1 = new HttpClient(new FuncHttpHandler(async (_, ct) =>
        {
            cts1.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderProbeService.ProbeAsync(http1, svc1, url1, "sk-1", includeAudio: true, ct: cts1.Token));
        Assert.Null(svc1.GetCachedCatalogs(url1, "sk-1"));

        // 2. Cancelling external token during /audio/models propagates OperationCanceledException without writing partial /models cache.
        const string url2 = "https://cancel-audio.example/v1";
        using var svc2 = new SettingsService(new AppSettings { PersistenceDisabled = true });
        using var cts2 = new CancellationTokenSource();
        using var http2 = new HttpClient(new FuncHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
            {
                cts2.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"chat-1\"}]}", Encoding.UTF8, "application/json"),
            };
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderProbeService.ProbeAsync(http2, svc2, url2, "sk-2", includeAudio: true, ct: cts2.Token));
        Assert.Null(svc2.GetCachedCatalogs(url2, "sk-2"));

        // 3. Cancelling external token as /audio/models returns 404 still propagates cancellation and skips subsequent audio routes & cache write.
        const string url3 = "https://cancel-audio-404.example/v1";
        var audioCalls = 0;
        using var svc3 = new SettingsService(new AppSettings { PersistenceDisabled = true });
        using var cts3 = new CancellationTokenSource();
        using var http3 = new HttpClient(new FuncHttpHandler((req, _) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
            {
                audioCalls++;
                cts3.Cancel();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"chat-2\"}]}", Encoding.UTF8, "application/json"),
            });
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderProbeService.ProbeAsync(http3, svc3, url3, "sk-3", includeAudio: true, ct: cts3.Token));
        Assert.Equal(1, audioCalls);
        Assert.Null(svc3.GetCachedCatalogs(url3, "sk-3"));
    }

    [AvaloniaFact]
    public async Task GlobalReloadCancelsRowTestsAndDropsStaleCatalogsOnMutationOrDelete()
    {
        // 1. Global reload cancels an active per-row test cleanly before clearing RowStatus.
        var rowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken rowCt = default;
        var rowCalls = 0;
        using var reloadHttp = new HttpClient(new FuncHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (Interlocked.Increment(ref rowCalls) == 1)
            {
                rowCt = ct;
                rowStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"reloaded-model\"}]}", Encoding.UTF8, "application/json"),
            };
        }));
        using var reloadVm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m0" }],
        }), reloadHttp);
        var singleRow = reloadVm.Providers.Rows[0];

        reloadVm.Providers.TestSingleRow(singleRow);
        await rowStarted.Task;
        Assert.True(singleRow.IsTesting);
        Assert.Equal(Loc.T("SettingsVM_Providers_Connecting"), singleRow.RowStatus);
        Assert.False(rowCt.IsCancellationRequested);

        reloadVm.Providers.RefreshModelsCommand.Execute(null);
        Assert.True(rowCt.IsCancellationRequested);
        Assert.False(singleRow.IsTesting);
        Assert.Equal("", singleRow.RowStatus);

        for (var i = 0; i < 100 && (reloadVm.Providers.ModelsLoading || !singleRow.Models.Contains("reloaded-model")); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(reloadVm.Providers.ModelsLoading);
        Assert.False(singleRow.IsTesting);
        Assert.Equal("", singleRow.RowStatus);
        Assert.Equal(["reloaded-model"], singleRow.Models);
        Assert.Equal(Loc.T("SettingsVM_Providers_LoadedCount", 1) + " " + Loc.T("SettingsVM_Slots_NoPublishedPrices", "p"), reloadVm.Providers.ModelStatus);

        // 2. Deleting a row mid-reload skips its stale ApplyCatalogs update and recomputes counts from surviving rows.
        var openRouterInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpenRouter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deleteHttp = new HttpClient(new FuncHttpHandler(async (req, _) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (req.RequestUri?.Host == "vendor.example")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"v-1\"},{\"id\":\"v-2\"}]}", Encoding.UTF8, "application/json"),
                };
            }
            openRouterInFlight.TrySetResult();
            await releaseOpenRouter.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"or-1\"}]}", Encoding.UTF8, "application/json"),
            };
        }));
        using var deleteVm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "vendor", BaseUrl = "https://vendor.example/v1", Model = "v-def" },
                new ProviderConfig { Name = "openrouter", BaseUrl = "https://openrouter.example/v1", Model = "" },
            ],
        }), deleteHttp);
        var vendorRow = deleteVm.Providers.Rows[0];
        var openRouterRow = deleteVm.Providers.Rows[1];

        deleteVm.Providers.TestConnectionCommand.Execute(null);
        await openRouterInFlight.Task;
        deleteVm.Providers.Rows.Remove(vendorRow);
        releaseOpenRouter.TrySetResult();

        for (var i = 0; i < 100 && (deleteVm.Providers.ModelsLoading || !openRouterRow.Models.Contains("or-1")); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Empty(vendorRow.Models);
        Assert.Empty(vendorRow.ChatCatalog);
        Assert.Equal(["or-1"], openRouterRow.Models);
        Assert.Equal("or-1", openRouterRow.Model);
        var expectedStatus = Loc.T("SettingsVM_Providers_ConnectedCount", 1) + " " +
                             Loc.T("SettingsVM_Providers_UsingPicked", ProvidersViewModel.Label("openrouter", "or-1")) + " " +
                             Loc.T("SettingsVM_Slots_NoPublishedPrices", "openrouter");
        Assert.Equal(expectedStatus, deleteVm.Providers.ModelStatus);

        // 3. URL or API key mutation invalidates captured RowCatalogs in ApplyCatalogs and mid-probe TestSingleRow.
        using var staleVm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://old.example/v1", ApiKey = "k-old", Model = "" }],
        }), new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var targetRow = staleVm.Providers.Rows[0];

        targetRow.BaseUrl = "https://new.example/v1";
        var pickedUrlChanged = staleVm.Providers.ApplyCatalogs(
        [
            new ProvidersViewModel.RowCatalogs(
                targetRow, "https://old.example/v1", "k-old",
                [new ModelListing("stale-url-model", null, null)], null, null, "stale-url-model"),
        ]);
        Assert.Empty(pickedUrlChanged);
        Assert.Empty(targetRow.Models);
        Assert.Equal("", targetRow.Model);

        targetRow.ApiKey = "k-new";
        var pickedKeyChanged = staleVm.Providers.ApplyCatalogs(
        [
            new ProvidersViewModel.RowCatalogs(
                targetRow, "https://new.example/v1", "k-old",
                [new ModelListing("stale-key-model", null, null)], null, null, "stale-key-model"),
        ]);
        Assert.Empty(pickedKeyChanged);
        Assert.Empty(targetRow.Models);
        Assert.Equal("", targetRow.Model);

        // Editing ApiKey while a single-row probe is in flight cancels the stale probe cleanly.
        var keyProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken keyProbeCt = default;
        using var keyProbeHttp = new HttpClient(new FuncHttpHandler(async (_, ct) =>
        {
            keyProbeCt = ct;
            keyProbeStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var keyProbeVm = new SettingsViewModel(new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://key.example/v1", ApiKey = "k1", Model = "m0" }],
        }), keyProbeHttp);
        var keyRow = keyProbeVm.Providers.Rows[0];
        keyProbeVm.Providers.TestSingleRow(keyRow);
        await keyProbeStarted.Task;
        Assert.True(keyRow.IsTesting);

        keyRow.ApiKey = "k2";
        Assert.True(keyProbeCt.IsCancellationRequested);
        Assert.False(keyRow.IsTesting);
        Assert.Equal("", keyRow.RowStatus);
        Assert.Empty(keyRow.Models);
    }

    [AvaloniaFact]
    public async Task AddFromPresetLocalOnEmptyRowKeepsRowStatusPastDebounce()
    {
        using var http = new HttpClient(new StubMessageHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"gemma4:12b\"}]}", Encoding.UTF8, "application/json"),
            };
        }));
        using var vm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true }), http);
        var row = Assert.Single(vm.Providers.Rows);
        var ollama = vm.Providers.QuickPresets.First(p => p.Id == "ollama");

        vm.Providers.AddFromPresetCommand.Execute(ollama);

        for (var i = 0; i < 100 && (row.IsTesting || row.Models.Count == 0); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);

        // Wait past the 400ms connection-change debounce window to verify no queued global reload cancels/wipes RowStatus.
        await Task.Delay(550, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(vm.Providers.ModelsLoading);
        Assert.False(row.IsTesting);
        Assert.True(row.RowStatusOk);
        Assert.Equal(Loc.T("SettingsVM_Providers_ConnectedCount", 1), row.RowStatus);
        Assert.Equal(["gemma4:12b"], row.Models);
        Assert.Equal("gemma4:12b", row.Model);
    }

    [Fact]
    public void ModelCatalogCacheWithPersistenceDisabledIgnoresDiskCache()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-nocache-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        Directory.CreateDirectory(dir);
        try
        {
            const string url = "https://disk.example/v1";
            const string apiKey = "sk-disk";

            var persistent = new ModelCatalogCache(dir, () => false);
            persistent.Set(url, apiKey, new CachedCatalogs([new ModelListing("disk-model", null, null)], [], [], DateTimeOffset.UtcNow));
            Assert.True(File.Exists(Path.Combine(dir, "models-cache.json")));
            Assert.NotNull(new ModelCatalogCache(dir, () => false).Get(url, apiKey));

            var memoryOnly = new ModelCatalogCache(dir, () => true);
            Assert.Null(memoryOnly.Get(url, apiKey));

            AppSettings.DirOverride = dir;
            using var service = new SettingsService(new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = url, ApiKey = apiKey, Model = "m0" }],
            });
            Assert.Null(service.GetCachedCatalogs(url, apiKey));
            using var vm = new SettingsViewModel(service, new HttpClient());
            Assert.Empty(vm.Providers.Rows[0].Models);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task ConcurrentRowTestAndGlobalReloadAndCloudPresetOnPopulatedRow()
    {
        var rowBStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRowB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var globalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGlobal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new FuncHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (req.RequestUri?.Host == "b.example")
            {
                rowBStarted.TrySetResult();
                await releaseRowB.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"b-model\"}]}", Encoding.UTF8, "application/json"),
                };
            }
            if (req.RequestUri?.Host == "a.example")
            {
                globalStarted.TrySetResult();
                await releaseGlobal.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"a-model\"}]}", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"local-model\"}]}", Encoding.UTF8, "application/json"),
            };
        }));

        // 1. Cloud preset fills single untouched empty row without firing TestSingleRow; populated row appends a new row.
        using var presetVm = new SettingsViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true }), http);
        var openaiPreset = presetVm.Providers.QuickPresets.First(p => p.Id == "openai");
        var ollamaPreset = presetVm.Providers.QuickPresets.First(p => p.Id == "ollama");

        presetVm.Providers.AddFromPresetCommand.Execute(openaiPreset);
        Assert.Single(presetVm.Providers.Rows);
        Assert.Equal("OpenAI", presetVm.Providers.Rows[0].Name);
        Assert.False(presetVm.Providers.Rows[0].IsTesting);

        presetVm.Providers.AddFromPresetCommand.Execute(openaiPreset);
        Assert.Equal(2, presetVm.Providers.Rows.Count);
        Assert.Equal("OpenAI 2", presetVm.Providers.Rows[1].Name);

        presetVm.Providers.AddFromPresetCommand.Execute(ollamaPreset);
        Assert.Equal(3, presetVm.Providers.Rows.Count);
        var localRow = presetVm.Providers.Rows[2];
        for (var i = 0; i < 80 && (localRow.IsTesting || localRow.Models.Count == 0); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.Equal(["local-model"], localRow.Models);
        Assert.True(localRow.RowStatusOk);

        // 2. Global reload in flight on row A + concurrent TestSingleRow on row B + mid-probe RemoveProvider on a third row.
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "a0" },
                new ProviderConfig { Name = "B", BaseUrl = "https://b.example/v1", Model = "b0" },
                new ProviderConfig { Name = "C", BaseUrl = "https://b.example/v1", Model = "c0" },
            ],
        };
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        var rowA = vm.Providers.Rows[0];
        var rowB = vm.Providers.Rows[1];
        var rowC = vm.Providers.Rows[2];

        vm.Providers.RefreshModelsCommand.Execute(null);
        await globalStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        vm.Providers.TestSingleRow(rowB);
        vm.Providers.TestSingleRow(rowC);
        await rowBStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(rowB.IsTesting);

        // Remove rowC mid-probe; rowC must cancel cleanly and disappear from Rows.
        vm.Providers.RemoveProvider(rowC);
        Assert.False(rowC.IsTesting);
        Assert.DoesNotContain(rowC, vm.Providers.Rows);

        releaseRowB.TrySetResult();
        releaseGlobal.TrySetResult();
        for (var i = 0; i < 100 && (vm.Providers.ModelsLoading || rowB.IsTesting || rowA.Models.Count == 0); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(vm.Providers.ModelsLoading);
        Assert.False(rowB.IsTesting);
        Assert.True(rowB.RowStatusOk);
        Assert.Equal(["b-model"], rowB.Models);
        Assert.Equal(["a-model"], rowA.Models);
    }

    [Fact]
    public async Task ModelCatalogCacheRecoversFromCorruptJsonAndCorruptCiphertext()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-corrupt-cache-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var cachePath = Path.Combine(dir, "models-cache.json");
            const string url = "https://corrupt.example/v1";
            const string apiKey = "sk-corrupt";

            // 1. Corrupt JSON on disk returns null on Get and self-heals on Set.
            await File.WriteAllTextAsync(cachePath, "{not-valid-json", TestContext.Current.CancellationToken);
            var cache1 = new ModelCatalogCache(dir, () => false);
            Assert.Null(cache1.Get(url, apiKey));
            cache1.Set(url, apiKey, new CachedCatalogs([new ModelListing("healed-1", null, null)], [], [], DateTimeOffset.UtcNow));
            var reloaded1 = new ModelCatalogCache(dir, () => false).Get(url, apiKey);
            Assert.NotNull(reloaded1);
            Assert.Equal("healed-1", Assert.Single(reloaded1!.Chat).Id);

            // 2. Corrupt encrypted payload (HKT2 magic + invalid ciphertext) returns null and self-heals on Set.
            var dek = new byte[32];
            Array.Fill(dek, (byte)0x42);
            await File.WriteAllBytesAsync(cachePath, "HKT2\0\0\0\0bad-cipher"u8.ToArray(), TestContext.Current.CancellationToken);
            var cache2 = new ModelCatalogCache(dir, () => false, () => dek, ownsDek: false);
            Assert.Null(cache2.Get(url, apiKey));
            cache2.Set(url, apiKey, new CachedCatalogs([new ModelListing("healed-2", null, null)], [], [], DateTimeOffset.UtcNow));
            var reloaded2 = new ModelCatalogCache(dir, () => false, () => dek, ownsDek: false).Get(url, apiKey);
            Assert.NotNull(reloaded2);
            Assert.Equal("healed-2", Assert.Single(reloaded2!.Chat).Id);

            // 3. Pre-cancelled external token on ProviderProbeService.ProbeAsync throws without invoking HTTP handler.
            var called = false;
            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            using var svc = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var http = new HttpClient(new FuncHttpHandler((_, _) =>
            {
                called = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ProviderProbeService.ProbeAsync(http, svc, url, apiKey, ct: preCancelled.Token));
            Assert.False(called);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
