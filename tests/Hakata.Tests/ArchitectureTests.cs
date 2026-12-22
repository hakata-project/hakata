using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Material.Icons;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

/// <summary>Focused unit and composition-root tests for matching, caching, pricing, DI, and VM disposal.</summary>
public sealed class ArchitectureTests : SelfTestBase
{
    [Fact]
    public void InsightMatcher_TryApplyVariant_ReplacesSelection()
    {
        var applied = InsightMatcher.TryApplyVariant(
            "hello world, small world",
            new WordInsight { Current = "world" },
            "planet",
            selectionStart: 6,
            selectionEnd: 11,
            out var result);

        Assert.True(applied);
        Assert.Equal("hello planet, small world", result.UpdatedText);
        Assert.Equal(12, result.NewCaret);
        Assert.Equal("Replaced variant", result.StatusMessage);
    }

    [Fact]
    public void InsightMatcher_TryApplyVariant_ReplacesOnlyTheInsightsOwnWord()
    {
        var wordInsight = new WordInsight
        {
            Current = "cat",
            Alternatives = [new Alternative { Text = "kitty" }],
        };

        var wordApplied = InsightMatcher.TryApplyVariant(
            "catapult cat dog",
            wordInsight,
            "feline",
            selectionStart: 0,
            selectionEnd: 0,
            out var wordResult);

        Assert.True(wordApplied);
        Assert.Equal("catapult feline dog", wordResult.UpdatedText);
        Assert.Equal(15, wordResult.NewCaret);
        Assert.Equal("Replaced variant", wordResult.StatusMessage);

        var altInsight = new WordInsight
        {
            Current = "missing",
            Alternatives = [new Alternative { Text = "morning" }],
        };

        var altApplied = InsightMatcher.TryApplyVariant(
            "bright morning sky",
            altInsight,
            "evening",
            selectionStart: 0,
            selectionEnd: 0,
            out var altResult);

        // The insight's word is gone; a variant found elsewhere is another word.
        Assert.False(altApplied);
        Assert.Equal(default(ReplacementResult), altResult);
    }

    [Fact]
    public void InsightMatcher_TryApplyVariant_FallsBackToCaseInsensitiveMatch()
    {
        var insight = new WordInsight
        {
            Current = "hello",
            Alternatives = [new Alternative { Text = "hey" }],
        };

        var applied = InsightMatcher.TryApplyVariant(
            "Hello world",
            insight,
            "Hi",
            selectionStart: 0,
            selectionEnd: 0,
            out var result);

        Assert.True(applied);
        Assert.Equal("Hi world", result.UpdatedText);
        Assert.Equal(2, result.NewCaret);
        Assert.Equal("Replaced variant", result.StatusMessage);
    }

    [Fact]
    public void InsightMatcher_TryApplyVariant_ReturnsFalseWithDefaultOnNoMatch()
    {
        var insight = new WordInsight
        {
            Current = "absent",
            Alternatives = [new Alternative { Text = "missing" }],
        };

        var noMatch = InsightMatcher.TryApplyVariant(
            "hello world",
            insight,
            "replacement",
            selectionStart: 0,
            selectionEnd: 0,
            out var noMatchResult);

        Assert.False(noMatch);
        Assert.Equal(default(ReplacementResult), noMatchResult);

        var partialWord = InsightMatcher.TryApplyVariant(
            "catapult",
            new WordInsight { Current = "cat" },
            "dog",
            selectionStart: 0,
            selectionEnd: 0,
            out var partialResult);

        Assert.False(partialWord);
        Assert.Equal(default(ReplacementResult), partialResult);
    }

    [Fact]
    public void ModelCatalogCache_GetSetExpiryAndSaveIfMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var cache = new ModelCatalogCache(dir, () => false);
            var cachePath = Path.Combine(dir, "models-cache.json");

            Assert.Null(cache.Get("https://api.example.com/v1", "secret"));

            var now = DateTimeOffset.UtcNow;
            var fresh = new CachedCatalogs(
                [new ModelListing("gpt-4o", 2.5, 10.0)],
                [],
                [],
                now - TimeSpan.FromMinutes(5));
            var expired = new CachedCatalogs(
                [new ModelListing("old-model", 1.0, 2.0)],
                [],
                [],
                now - ModelCatalogCache.CatalogCacheTtl - TimeSpan.FromMinutes(1));

            Assert.True(fresh.IsFresh(now));
            Assert.False(expired.IsFresh(now));

            cache.Set("https://api.example.com/v1/", "secret", fresh);
            var hit = cache.Get("https://api.example.com/v1", "secret");
            Assert.NotNull(hit);
            Assert.Single(hit!.Chat);
            Assert.Equal("gpt-4o", hit.Chat[0].Id);
            Assert.True(File.Exists(cachePath));

            // SaveIfMissing must leave an existing models-cache.json untouched.
            File.WriteAllText(cachePath, "sentinel");
            cache.SaveIfMissing();
            Assert.Equal("sentinel", File.ReadAllText(cachePath));

            // When missing, SaveIfMissing persists the in-memory entries once.
            File.Delete(cachePath);
            cache.SaveIfMissing();
            Assert.True(File.Exists(cachePath));

            var reloaded = new ModelCatalogCache(dir, () => false).Get("https://api.example.com/v1", "secret");
            Assert.NotNull(reloaded);
            Assert.Single(reloaded!.Chat);
            Assert.Equal("gpt-4o", reloaded.Chat[0].Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsService_SetPricesWithoutSave_UpdatesAndNotifiesWithoutWritingDisk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            var settings = new AppSettings();
            var service = new SettingsService(settings);
            var settingsPath = Path.Combine(dir, "settings.json");
            var raised = 0;
            service.PricesChanged += () => raised++;

            service.SetPrices(1.25, 5.5, save: false);

            Assert.Equal(1.25, service.Settings.InputPricePerMTok);
            Assert.Equal(5.5, service.Settings.OutputPricePerMTok);
            Assert.Equal(1, raised);
            Assert.False(File.Exists(settingsPath));

            service.Save();
            Assert.True(File.Exists(settingsPath));
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void AppServices_Create_ResolvesTranslateViewModelAndMainWindowAndDisposesCleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            var services = AppServices.Create();
            try
            {
                var translateVm = services.GetRequiredService<TranslateViewModel>();
                var mainWindow = services.GetRequiredService<MainWindow>();

                Assert.NotNull(translateVm);
                Assert.NotNull(mainWindow);
                Assert.NotNull(mainWindow.ViewModel);
                Assert.Same(mainWindow.ViewModel, mainWindow.DataContext);
                Assert.NotSame(translateVm, mainWindow.ViewModel);

                mainWindow.Close();
            }
            finally
            {
                services.Dispose();
            }
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsViewModel_OneArgConstructor_DisposesCleanly()
    {
        var vm = new SettingsViewModel(new SettingsService(new AppSettings()));
        var exception = Record.Exception(() =>
        {
            vm.Dispose();
            vm.Dispose();
        });

        Assert.Null(exception);
    }

    [Fact]
    public void SettingsValidator_IsHttp_AcceptsHttpAndHttpsOnly()
    {
        Assert.True(SettingsValidator.IsHttp("http://localhost:11434/v1"));
        Assert.True(SettingsValidator.IsHttp("https://api.example.com/v1"));
        Assert.False(SettingsValidator.IsHttp("ftp://api.example.com/v1"));
        Assert.False(SettingsValidator.IsHttp("/v1/chat/completions"));
        Assert.False(SettingsValidator.IsHttp(""));
    }

    [Fact]
    public void SettingsValidator_Validate_ReturnsNullForValidConfiguration()
    {
        ProviderConfig[] providers =
        [
            new() { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
            new() { Name = "NoDefault", BaseUrl = "http://localhost:11434/v1", Model = "" },
            new(), // untouched blank row is ignored
        ];
        (string, string?, string?)[] tierSlots =
        [
            ("basic", " openai ", null),
            ("standard", "NoDefault", "llama3"),
            ("best", null, null),
        ];
        (string, string)[] customHeaders =
        [
            ("", ""),
            ("X-Custom-Header", "value"),
        ];

        var error = SettingsValidator.Validate(
            providers,
            tierSlots,
            speechUrl: "https://speech.example.com/v1",
            soundUrl: "",
            proxyUrl: "socks5://127.0.0.1:1080",
            customHeaders);

        Assert.Null(error);
    }

    [Fact]
    public void SettingsValidator_Validate_RejectsInvalidProviders()
    {
        var missingBaseWithKey = SettingsValidator.Validate(
            [new ProviderConfig { Name = "OpenAI", ApiKey = "sk-test" }],
            [], null, null, null, []);
        Assert.Equal("Every provider needs an http(s) base URL.", missingBaseWithKey);

        var missingBaseWithModel = SettingsValidator.Validate(
            [new ProviderConfig { Name = "OpenAI", Model = "gpt-4o" }],
            [], null, null, null, []);
        Assert.Equal("Every provider needs an http(s) base URL.", missingBaseWithModel);

        var emptyProviders = SettingsValidator.Validate(
            [], [], null, null, null, []);
        Assert.Equal("Add a provider first: paste its API link.", emptyProviders);

        var onlyBlankRow = SettingsValidator.Validate(
            [new ProviderConfig()],
            [], null, null, null, []);
        Assert.Equal("Add a provider first: paste its API link.", onlyBlankRow);

        var missingName = SettingsValidator.Validate(
            [new ProviderConfig { Name = "   ", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
            [], null, null, null, []);
        Assert.Equal("Every provider needs a name.", missingName);

        var nonHttpBaseUrl = SettingsValidator.Validate(
            [new ProviderConfig { Name = "Local", BaseUrl = "ftp://localhost/v1", Model = "llama3" }],
            [], null, null, null, []);
        Assert.Equal("Provider \"Local\" needs an http(s) base URL.", nonHttpBaseUrl);

        var duplicateProvider = SettingsValidator.Validate(
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
                new ProviderConfig { Name = " openai ", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o-mini" },
            ],
            [], null, null, null, []);
        Assert.Equal("Two providers are named \"openai\".", duplicateProvider);
    }

    [Fact]
    public void SettingsValidator_Validate_RejectsInvalidSpeechSoundAndTierModels()
    {
        ProviderConfig[] validProviders =
        [
            new() { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "" },
        ];

        var invalidSpeech = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: "ftp://speech.example.com/v1",
            soundUrl: null,
            proxyUrl: null,
            []);
        Assert.Equal("Speech to text needs an http(s) URL, or leave it empty.", invalidSpeech);

        var invalidSound = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: "not-a-url",
            proxyUrl: null,
            []);
        Assert.Equal("Text to speech needs an http(s) URL, or leave it empty.", invalidSound);

        var missingTierModel = SettingsValidator.Validate(
            validProviders,
            [("best", "OpenAI", "")],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            []);
        Assert.Equal("Pick a model for the best tier.", missingTierModel);
    }

    [Fact]
    public void SettingsValidator_Validate_RejectsInvalidProxyAndCustomHeaders()
    {
        ProviderConfig[] validProviders =
        [
            new() { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
        ];

        var invalidProxy = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: "ftp://proxy.example.com:8080",
            []);
        Assert.Equal("HTTP proxy must be a valid http(s) or socks5 URL, or leave it empty.", invalidProxy);

        var emptyHeaderName = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            [("  ", "some-value")]);
        Assert.Equal("Every custom header needs a name.", emptyHeaderName);

        var blockedHeader = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            [("Host", "evil.example.com")]);
        Assert.Equal("Invalid custom header \"Host\".", blockedHeader);

        var badNameChars = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            [("X:Bad", "value")]);
        Assert.Equal("Invalid custom header \"X:Bad\".", badNameChars);

        var badValueChars = SettingsValidator.Validate(
            validProviders,
            [],
            speechUrl: null,
            soundUrl: null,
            proxyUrl: null,
            [("X-Custom", "line1\nline2")]);
        Assert.Equal("Invalid custom header \"X-Custom\".", badValueChars);
    }

    [Fact]
    public void StatusSink_InfoClearErrorAndClearDetail_ForwardExpectedCalls()
    {
        var events = new List<string>();
        var sink = new StatusSink(
            s => events.Add($"status:{s}"),
            e => events.Add($"error:{e}"),
            d => events.Add($"detail:{d ?? "<null>"}"),
            t => events.Add($"tab:{t?.ToString() ?? "<null>"}"));

        sink.Info("Ready");
        sink.ClearError();
        sink.ClearDetail();

        Assert.Equal(
            ["status:Ready", "error:False", "detail:<null>", "tab:<null>"],
            events);

        var minimal = new StatusSink(_ => { }, _ => { });
        Assert.Null(Record.Exception(minimal.ClearDetail));
    }

    [Fact]
    public void StatusSink_Error_SetsStatusBeforeErrorDetailAndSettingsTab()
    {
        var events = new List<string>();
        var sink = new StatusSink(
            s => events.Add($"status:{s}"),
            e => events.Add($"error:{e}"),
            d => events.Add($"detail:{d ?? "<null>"}"),
            t => events.Add($"tab:{t?.ToString() ?? "<null>"}"));

        sink.Error("Translation failed", "HTTP 401", settingsTab: ProviderErrors.ProvidersTab);

        Assert.Equal(
            ["status:Translation failed", "error:True", "detail:HTTP 401", "tab:0"],
            events);
    }

    [Fact]
    public void StatusSink_ReportProviderError_MapsSettingsTabOrFallsBackToDefaultTab()
    {
        var events = new List<string>();
        string? lastDetail = null;
        int? lastTab = null;
        var sink = new StatusSink(
            s => events.Add($"status:{s}"),
            e => events.Add($"error:{e}"),
            d =>
            {
                lastDetail = d;
                events.Add($"detail:{d ?? "<null>"}");
            },
            t =>
            {
                lastTab = t;
                events.Add($"tab:{t?.ToString() ?? "<null>"}");
            });

        var rateLimitEx = new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);
        sink.ReportProviderError("Slow down", rateLimitEx, defaultTab: ProviderErrors.SpeechTab);
        Assert.Equal(ProviderErrors.ModelsTab, lastTab);
        Assert.Equal("rate limited", lastDetail);
        Assert.Equal("status:Slow down", events[0]);
        Assert.Equal("error:True", events[1]);

        var serverEx = new HttpRequestException("server down", null, HttpStatusCode.InternalServerError);
        sink.ReportProviderError("Upstream error", serverEx, defaultTab: ProviderErrors.SpeechTab);
        Assert.Equal(ProviderErrors.SpeechTab, lastTab);
        Assert.Equal("server down", lastDetail);

        var localEx = new InvalidOperationException("local boom");
        sink.ReportProviderError("Local error", localEx);
        Assert.Null(lastTab);
        Assert.Equal("local boom", lastDetail);
    }

    [Fact]
    public void PresetTransfer_SerializeAndParseNewEntries_RoundTripsFiltersAndCaps()
    {
        var original = new TranslationPreset
        {
            Id = "preset-1",
            Name = "Legal",
            Context = "Contract clause",
            Formality = Formality.Formal,
            Complexity = Complexity.Complex,
            Style = Style.Literal,
            SpeakerGender = Gender.Female,
            AddresseeGender = Gender.Male,
        };

        var roundTripped = PresetTransfer.ParseNewEntries(PresetTransfer.Serialize([original]), []);
        var single = Assert.Single(roundTripped);
        Assert.Equal(original.Id, single.Id);
        Assert.Equal(original.Name, single.Name);
        Assert.Equal(original.Context, single.Context);
        Assert.Equal(original.Formality, single.Formality);
        Assert.Equal(original.Complexity, single.Complexity);
        Assert.Equal(original.Style, single.Style);
        Assert.Equal(original.SpeakerGender, single.SpeakerGender);
        Assert.Equal(original.AddresseeGender, single.AddresseeGender);

        Assert.Empty(PresetTransfer.ParseNewEntries("{not-json", []));
        Assert.Empty(PresetTransfer.ParseNewEntries("null", []));

        const string importJson = """
            [
              null,
              { "Id": "new-0", "Name": "   " },
              { "Id": "existing-id", "Name": "Unused" },
              { "Id": "new-1", "Name": "legal" },
              { "Id": "", "Name": "Casual" },
              { "Id": null, "Name": "casual" },
              { "Id": "new-2", "Name": "Technical" },
              { "Id": "new-3", "Name": "Overflow" }
            ]
            """;

        var existing = new[]
        {
            new TranslationPreset { Id = "existing-id", Name = "Existing" },
            new TranslationPreset { Id = "other-id", Name = "Legal" },
        };

        var parsed = PresetTransfer.ParseNewEntries(importJson, existing, maxEntries: 2);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Casual", parsed[0].Name);
        Assert.Equal(32, parsed[0].Id.Length);
        Assert.True(Guid.TryParseExact(parsed[0].Id, "N", out _));
        Assert.Equal("Technical", parsed[1].Name);
        Assert.Equal("new-2", parsed[1].Id);
    }

    [Fact]
    public void GlossaryTransfer_SerializeAndParseNewEntries_RoundTripsValidatesNormalizesAndCaps()
    {
        var translateRule = new GlossaryEntry
        {
            Id = "g-1",
            Source = "Hakata",
            Target = "博多",
            Kind = GlossaryRuleKind.TranslateAs,
            From = "en",
            To = "ja",
        };
        var keepRule = new GlossaryEntry
        {
            Id = "g-2",
            Source = "OpenAI",
            Target = "",
            Kind = GlossaryRuleKind.DoNotTranslate,
            From = "",
            To = "ja",
        };

        var roundTripped = GlossaryTransfer.ParseNewEntries(GlossaryTransfer.Serialize([translateRule, keepRule]), []);
        Assert.Equal(2, roundTripped.Count);
        Assert.Equal("博多", roundTripped[0].Target);
        Assert.Equal(GlossaryRuleKind.DoNotTranslate, roundTripped[1].Kind);
        Assert.Equal("", roundTripped[1].Target);

        Assert.Empty(GlossaryTransfer.ParseNewEntries("{bad-json", []));
        Assert.Empty(GlossaryTransfer.ParseNewEntries("null", []));
        // AppJson.Options rejects unknown enum tokens and raw integers via JsonStringEnumConverter(allowIntegerValues: false).
        Assert.Empty(GlossaryTransfer.ParseNewEntries("""[{ "Source": "API", "Target": "API", "Kind": "unknown" }]""", []));
        Assert.Empty(GlossaryTransfer.ParseNewEntries("""[{ "Source": "API", "Target": "API", "Kind": 99 }]""", []));

        const string importJson = """
            [
              null,
              { "Id": "skip-empty-src", "Source": "  ", "Target": "x", "Kind": "translateAs" },
              { "Id": "skip-empty-tgt", "Source": "Term", "Target": "  ", "Kind": "translateAs" },
              { "Id": "existing-id", "Source": "Dup", "Target": "Dup", "Kind": "translateAs" },
              { "Id": "", "Source": "  Term A  ", "Target": "  Target A  ", "From": "auto", "To": "  *  " },
              { "Id": null, "Source": "  Brand X  ", "Target": "ignored", "Kind": "doNotTranslate", "From": " en ", "To": " ja " },
              { "Id": "cap-3", "Source": "Overflow", "Target": "Overflow", "Kind": "translateAs" }
            ]
            """;

        var existing = new[] { new GlossaryEntry { Id = "existing-id", Source = "Old", Target = "Old" } };
        var parsed = GlossaryTransfer.ParseNewEntries(importJson, existing, maxEntries: 2);

        Assert.Equal(2, parsed.Count);

        Assert.Equal(32, parsed[0].Id.Length);
        Assert.True(Guid.TryParseExact(parsed[0].Id, "N", out _));
        Assert.Equal(GlossaryRuleKind.TranslateAs, parsed[0].Kind);
        Assert.Equal("Term A", parsed[0].Source);
        Assert.Equal("Target A", parsed[0].Target);
        Assert.Equal("", parsed[0].From);
        Assert.Equal("", parsed[0].To);

        Assert.Equal(32, parsed[1].Id.Length);
        Assert.True(Guid.TryParseExact(parsed[1].Id, "N", out _));
        Assert.Equal(GlossaryRuleKind.DoNotTranslate, parsed[1].Kind);
        Assert.Equal("Brand X", parsed[1].Source);
        Assert.Equal("", parsed[1].Target);
        Assert.Equal("en", parsed[1].From);
        Assert.Equal("ja", parsed[1].To);
    }

    [Fact]
    public void SpeechVoiceResolver_Resolve_HandlesDeclaredFallbackEmptyCatalogAndTransitions()
    {
        string[] fallbackVoices = ["alloy", "echo"];
        var catalog = new[]
        {
            new ModelListing("tts-1", null, null, Voices: ["alloy", "nova"], DefaultVoice: "nova"),
            new ModelListing("tts-bad-default", null, null, Voices: ["alloy", "nova"], DefaultVoice: "shimmer"),
            new ModelListing("tts-default-only", null, null, Voices: null, DefaultVoice: "sage"),
            new ModelListing("tts-bare", null, null),
        };

        // Model change switches to DefaultVoice (or first declared voice if DefaultVoice is invalid/missing) with IsAuto = false.
        var modelSwitch = SpeechVoiceResolver.Resolve(
            catalog, " TTS-1 ", currentVoice: "alloy", modelChanged: true, loading: false, fallbackVoices);
        Assert.Equal(["alloy", "nova"], modelSwitch.Voices);
        Assert.Equal("nova", modelSwitch.NextVoice);
        Assert.False(modelSwitch.IsAuto);

        var badDefaultSwitch = SpeechVoiceResolver.Resolve(
            catalog, "tts-bad-default", currentVoice: "nova", modelChanged: true, loading: false, fallbackVoices);
        Assert.Equal("alloy", badDefaultSwitch.NextVoice);
        Assert.False(badDefaultSwitch.IsAuto);

        var defaultOnly = SpeechVoiceResolver.Resolve(
            catalog, "tts-default-only", currentVoice: "", modelChanged: false, loading: false, fallbackVoices);
        Assert.Equal(["sage"], defaultOnly.Voices);
        Assert.Equal("sage", defaultOnly.NextVoice);
        Assert.True(defaultOnly.IsAuto);

        // Non-empty catalog without voices for the selected model yields empty voices (free text) and preserves saved voice on load.
        var bareInCatalog = SpeechVoiceResolver.Resolve(
            catalog, "tts-bare", currentVoice: "alloy", modelChanged: false, loading: false, fallbackVoices);
        Assert.Empty(bareInCatalog.Voices);
        Assert.Null(bareInCatalog.NextVoice);
        Assert.False(bareInCatalog.IsAuto);

        // Empty catalog falls back to OpenAI voices.
        var emptyCatalog = SpeechVoiceResolver.Resolve(
            [], "tts-1", currentVoice: "alloy", modelChanged: false, loading: false, fallbackVoices);
        Assert.Equal(["alloy", "echo"], emptyCatalog.Voices);
        Assert.Null(emptyCatalog.NextVoice);
        Assert.False(emptyCatalog.IsAuto);

        // Initial load / loading=true auto-fills empty voice from DefaultVoice and replaces invalid voice with IsAuto = true.
        var autoFill = SpeechVoiceResolver.Resolve(
            catalog, "tts-1", currentVoice: "  ", modelChanged: true, loading: true, fallbackVoices);
        Assert.Equal("nova", autoFill.NextVoice);
        Assert.True(autoFill.IsAuto);

        var invalidReplaced = SpeechVoiceResolver.Resolve(
            catalog, "tts-bad-default", currentVoice: "onyx", modelChanged: false, loading: false, fallbackVoices);
        Assert.Equal("alloy", invalidReplaced.NextVoice);
        Assert.True(invalidReplaced.IsAuto);

        // Matching voice (case-insensitive) returns NextVoice = null and IsAuto = false.
        var unchanged = SpeechVoiceResolver.Resolve(
            catalog, "tts-1", currentVoice: "NOVA", modelChanged: false, loading: false, fallbackVoices);
        Assert.Equal(["alloy", "nova"], unchanged.Voices);
        Assert.Null(unchanged.NextVoice);
        Assert.False(unchanged.IsAuto);
    }

    [Fact]
    public void SpeechVoiceResolver_FormatAudioUrlHint_HandlesHttpDerivedAndInvalidBaseUrl()
    {
        var httpWarning = SpeechVoiceResolver.FormatAudioUrlHint(
            "  HTTP://example.com/v1/audio/transcriptions  ",
            "https://api.openai.com/v1",
            ProviderUrls.AudioUrl,
            "/audio/transcriptions");
        Assert.Equal(Loc.T("Services_Speech_PlainHttpWarning"), httpWarning);

        foreach (var loopback in new[]
                 {
                     "  HTTP://localhost:8000/v1/audio/transcriptions  ",
                     "http://127.0.0.1:8000/v1/audio/transcriptions",
                 })
        {
            var loopbackHint = SpeechVoiceResolver.FormatAudioUrlHint(
                loopback,
                "https://api.openai.com/v1",
                ProviderUrls.AudioUrl,
                "/audio/transcriptions");
            Assert.NotEqual(Loc.T("Services_Speech_PlainHttpWarning"), loopbackHint);
            Assert.Equal(
                "Empty posts to https://api.openai.com/v1/audio/transcriptions. Set this when the chat URL has no transcription route (OpenRouter, Ollama, gateway compat paths).",
                loopbackHint);
        }

        var derivedHint = SpeechVoiceResolver.FormatAudioUrlHint(
            "",
            "https://api.openai.com/v1",
            ProviderUrls.AudioUrl,
            "/audio/transcriptions");
        Assert.Equal(
            "Empty posts to https://api.openai.com/v1/audio/transcriptions. Set this when the chat URL has no transcription route (OpenRouter, Ollama, gateway compat paths).",
            derivedHint);

        var emptyBaseHint = SpeechVoiceResolver.FormatAudioUrlHint(
            null,
            "   ",
            ProviderUrls.AudioUrl,
            "/audio/transcriptions");
        Assert.Equal("Empty posts to /audio/transcriptions on the provider's base URL.", emptyBaseHint);

        var invalidBaseHint = SpeechVoiceResolver.FormatAudioUrlHint(
            "https://override.example/audio",
            "not-a-valid-url",
            ProviderUrls.AudioUrl,
            "/audio/transcriptions");
        Assert.Equal("Empty posts to /audio/transcriptions on the provider's base URL.", invalidBaseHint);
    }

    [Fact]
    public void SlotRouting_FormatAndSplitSlotText_HandlesHoldersProvidersAndTieBreaks()
    {
        Assert.Equal("gpt-4o", SlotRouting.FormatSlotText("OpenAI", " gpt-4o ", holderCount: 1));
        Assert.Equal("OpenAI · gpt-4o", SlotRouting.FormatSlotText(" OpenAI ", " gpt-4o ", holderCount: 2));
        Assert.Equal("OpenAI", SlotRouting.FormatSlotText("OpenAI", "", holderCount: 2));
        Assert.Equal("gpt-4o", SlotRouting.FormatSlotText("", "gpt-4o", holderCount: 2));

        (string Label, IReadOnlyList<string> Models)[] providers =
        [
            ("OpenAI", ["gpt-4o", "gpt-4o-mini"]),
            ("OpenRouter", ["gpt-4o", "claude-3.7-sonnet"]),
            ("Local", ["llama3"]),
        ];

        Assert.Equal(("", ""), SlotRouting.SplitSlotText("OpenAI", "   ", providers));
        Assert.Equal(("OpenRouter", "gpt-4o"), SlotRouting.SplitSlotText("OpenAI", "openrouter · gpt-4o", providers));
        Assert.Equal(("Local", ""), SlotRouting.SplitSlotText("OpenAI", " local ", providers));
        Assert.Equal(("OpenRouter", "gpt-4o"), SlotRouting.SplitSlotText("OpenRouter", "gpt-4o", providers));
        Assert.Equal(("OpenAI", "gpt-4o"), SlotRouting.SplitSlotText("Local", "gpt-4o", providers));
        Assert.Equal(("Local", "custom-finetune"), SlotRouting.SplitSlotText(" Local ", " custom-finetune ", providers));
    }

    [Fact]
    public void SlotRouting_SentModelFallbackHintRouteTipAndBuildEffortValues_ReturnExpectedValues()
    {
        Assert.Equal("gpt-4o", SlotRouting.SentModel(" gpt-4o ", "gpt-4o-mini"));
        Assert.Equal("gpt-4o-mini", SlotRouting.SentModel("  ", " gpt-4o-mini "));
        Assert.Equal("", SlotRouting.SentModel(null, null));

        Assert.Equal("default: gpt-4o-mini", SlotRouting.FallbackHint(" gpt-4o-mini "));
        Assert.Equal("no default model set", SlotRouting.FallbackHint("  "));

        Assert.Equal("Sends to OpenAI · gpt-4o", SlotRouting.RouteTip("OpenAI", " gpt-4o "));
        Assert.Equal("Sends to OpenAI (no model set)", SlotRouting.RouteTip("OpenAI", " "));

        var declaredEfforts = SlotRouting.BuildEffortValues(["low", "high"], storedEffort: null, ["minimal", "medium"]);
        Assert.Equal(["", "low", "high"], declaredEfforts);

        var fallbackWithUnknown = SlotRouting.BuildEffortValues(null, storedEffort: " xhigh ", ["low", "medium"]);
        Assert.Equal(["", "low", "medium", "xhigh"], fallbackWithUnknown);

        var deduplicatedKnown = SlotRouting.BuildEffortValues(["low", "high"], storedEffort: "HIGH", ["medium"]);
        Assert.Equal(["", "low", "high"], deduplicatedKnown);
    }

    [Fact]
    public void SettingsViewModel_QuickTranslateSlotEdits_MarkIsDirty()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig
                {
                    Name = "OpenAI",
                    BaseUrl = "https://api.example.com/v1",
                    Model = "gpt-4o",
                    ExtraModels = ["gpt-4o-mini"],
                }
            ],
        };

        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        Assert.False(vm.IsDirty);

        vm.Slots.QuickTranslateModel = "gpt-4o-mini";
        Assert.True(vm.IsDirty);
        vm.Slots.QuickTranslateModel = "";
        Assert.False(vm.IsDirty);

        vm.Slots.QuickTranslateProvider = "OpenAI";
        Assert.True(vm.IsDirty);
        vm.Slots.QuickTranslateProvider = "";
        Assert.False(vm.IsDirty);

        vm.Slots.QuickTranslateEffort = "high";
        Assert.True(vm.IsDirty);
        vm.Slots.QuickTranslateEffort = "";
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public void ProviderPresetCatalog_AllAndIconFor_IncludeLmStudioAndExpectedIcons()
    {
        var lmStudio = Assert.Single(ProviderPresetCatalog.All, p => p.Id == "lmstudio");
        Assert.Equal("LM Studio", lmStudio.Name);
        Assert.Equal("http://localhost:1234/v1", lmStudio.BaseUrl);
        Assert.True(lmStudio.IsLocal);
        Assert.Equal(MaterialIconKind.Laptop, lmStudio.Icon);

        Assert.Equal(MaterialIconKind.CreationOutline, ProviderPresetCatalog.IconFor("OpenAI", "https://api.openai.com/v1"));
        Assert.Equal(MaterialIconKind.Routes, ProviderPresetCatalog.IconFor("OpenRouter", "https://openrouter.ai/api/v1"));
        Assert.Equal(MaterialIconKind.AutoAwesome, ProviderPresetCatalog.IconFor("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"));
        Assert.Equal(MaterialIconKind.CompassOutline, ProviderPresetCatalog.IconFor("DeepSeek", "https://api.deepseek.com/v1"));
        Assert.Equal(MaterialIconKind.Laptop, ProviderPresetCatalog.IconFor("LM Studio", "http://localhost:1234/v1"));
        Assert.Equal(MaterialIconKind.Laptop, ProviderPresetCatalog.IconFor("Ollama", "http://localhost:11434/v1"));
        Assert.Equal(MaterialIconKind.Laptop, ProviderPresetCatalog.IconFor("Custom Local", "http://127.0.0.1:8080/v1"));
        Assert.Equal(MaterialIconKind.TuneVariant, ProviderPresetCatalog.IconFor("My Gateway", "https://gateway.example.com/v1"));
    }
}
