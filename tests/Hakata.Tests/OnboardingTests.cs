using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Material.Icons;
using Xunit;

namespace Hakata;

public sealed class OnboardingTests : SelfTestBase
{
    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public void NeedsOnboarding_TrueOnlyWhenFreshAndNoProvider()
    {
        var fresh = new AppSettings();
        Assert.True(fresh.NeedsOnboarding);

        fresh.OnboardingCompleted = true;
        Assert.False(fresh.NeedsOnboarding);

        var withProvider = new AppSettings();
        withProvider.Providers.Add(new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1" });
        Assert.False(withProvider.NeedsOnboarding);
    }

    [Fact]
    public void Wizard_CloudPresetRequiresKey_LocalPresetAllowsKeylessAndSaves()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        Assert.Equal(0, vm.Step);
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Step);

        // OpenAI preset selected by default: empty API key is blocked
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        Assert.True(vm.HasValidationError);

        // Switching to Ollama (local) clears error and lets the user advance without an API key
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        Assert.False(vm.HasValidationError);

        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Step);

        vm.GlobalHotkeyEnabled = false;
        vm.DoubleCopyEnabled = true;
        vm.NextCommand.Execute(null);

        Assert.True(closed);
        Assert.True(vm.Completed);
        Assert.True(settings.OnboardingCompleted);
        Assert.True(settings.HasProvider);
        Assert.Single(settings.Providers);
        Assert.Equal("Ollama", settings.Providers[0].Name);
        Assert.Equal("http://localhost:11434/v1", settings.Providers[0].BaseUrl);
        Assert.False(settings.GlobalHotkeyEnabled);
        Assert.True(settings.DoubleCopyEnabled);
    }

    [Fact]
    public void Wizard_SkipOnlyOnProviderStep_BackThenNextSavesProvider()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        vm.SelectedTheme = SettingsViewModel.ThemeChoices[2]; // Dark

        // Step 0: no redundant Skip button (Get started already advances)
        Assert.False(vm.CanSkipStep);
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        Assert.True(vm.CanSkipStep);

        // Step 1: Skip skips provider draft and moves to Step 2
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        vm.SkipCommand.Execute(null);
        Assert.False(closed);
        Assert.Equal(2, vm.Step);
        Assert.False(vm.CanSkipStep);
        Assert.False(vm.HasConfiguredProvider);

        // Go Back to Step 1 and explicitly Continue -> draftSkipped must clear so Ollama is saved
        vm.BackCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Step);
        Assert.True(vm.HasConfiguredProvider);

        vm.NextCommand.Execute(null);
        Assert.True(closed);
        Assert.True(vm.Completed);
        Assert.True(settings.OnboardingCompleted);
        Assert.Single(settings.Providers);
        Assert.Equal("Ollama", settings.Providers[0].Name);
        Assert.Equal(ThemeMode.Dark, settings.Theme);
    }

    [Fact]
    public void Wizard_SwitchingPresetClearsApiKey_AndHttpWarnFlagsPlainRemoteHttp()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);

        vm.NextCommand.Execute(null); // -> Step 1
        vm.ApiKey = "sk-openai-secret";

        var openrouter = Assert.Single(vm.Presets, p => p.Id == "openrouter");
        vm.SelectPresetCommand.Execute(openrouter);
        Assert.Equal("", vm.ApiKey);

        vm.BaseUrl = "http://api.example.com/v1";
        Assert.True(vm.HasHttpWarn);

        vm.BaseUrl = "http://localhost:11434/v1";
        Assert.False(vm.HasHttpWarn);
    }

    [Fact]
    public async Task Wizard_TestConnectionLoadsModelsAndPicksSuggestedDefault()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gpt-6.3-astra"},{"id":"gpt-6.2-sol"}]}""", Encoding.UTF8, "application/json"),
        }));
        using var vm = new OnboardingViewModel(service, http);

        vm.ApiKey = "sk-test-123";
        vm.Model = "";
        await vm.TestConnectionCommand.ExecuteAsync(null);

        Assert.True(vm.ConnectionSucceeded);
        Assert.False(vm.ConnectionFailed);
        Assert.Equal(2, vm.Models.Count);
        Assert.Equal("gpt-6.2-sol", vm.Model);
    }

    [Fact]
    public void Wizard_AddMultipleProviders_SavesAllAndAllowsAdvancingWithoutSecondDraft()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);

        vm.NextCommand.Execute(null); // -> Step 1

        // Add OpenAI
        vm.ApiKey = "sk-openai";
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Single(vm.AddedProviders);
        Assert.True(vm.HasAddedProviders);
        Assert.Equal("", vm.ApiKey);
        Assert.Equal("OpenRouter", vm.ProviderName); // auto-advanced to next unused preset

        // Duplicate name is rejected
        vm.ProviderName = "OpenAI";
        vm.ApiKey = "sk-dup";
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.True(vm.HasValidationError);
        Assert.Single(vm.AddedProviders);

        // Add Ollama as second provider
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Equal(2, vm.AddedProviders.Count);

        // Next without touching the 3rd draft advances cleanly to Step 2 with the 2 added providers
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Step);

        // Finish saves both providers in order
        vm.NextCommand.Execute(null);
        Assert.True(vm.Completed);
        Assert.Equal(2, settings.Providers.Count);
        Assert.Equal("OpenAI", settings.Providers[0].Name);
        Assert.Equal("sk-openai", settings.Providers[0].ApiKey);
        Assert.Equal("Ollama", settings.Providers[1].Name);
        Assert.Equal("http://localhost:11434/v1", settings.Providers[1].BaseUrl);
    }

    [Fact]
    public void Wizard_EditAndRemoveAddedProvider()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);

        vm.NextCommand.Execute(null);
        vm.ApiKey = "sk-first";
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Single(vm.AddedProviders);

        // Edit chip loads it back into the form
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Empty(vm.AddedProviders);
        Assert.Equal("OpenAI", vm.ProviderName);
        Assert.Equal("sk-first", vm.ApiKey);

        // Add again and remove
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Single(vm.AddedProviders);
        vm.RemoveAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Empty(vm.AddedProviders);
    }

    [Fact]
    public void Wizard_ExtraModels_PersistAcrossEditAndFinish()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);

        vm.NextCommand.Execute(null); // -> Step 1
        vm.ApiKey = "sk-openai";
        vm.AddExtraModelCommand.Execute(null);
        vm.ExtraModels[0].Id = "gpt-6.3-astra";
        vm.AddExtraModelCommand.Execute(null);
        vm.ExtraModels[1].Id = "gpt-6.1-terra";

        // Stash via AddAnotherProvider and reload via EditAddedProvider
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Empty(vm.ExtraModels);
        Assert.False(vm.ExtraModelsExpanded);

        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Equal(2, vm.ExtraModels.Count);
        Assert.True(vm.ExtraModelsExpanded);

        vm.NextCommand.Execute(null); // -> Step 2
        vm.NextCommand.Execute(null); // -> Finish

        Assert.Single(settings.Providers);
        Assert.Equal(["gpt-6.3-astra", "gpt-6.1-terra"], settings.Providers[0].ExtraModels);
    }

    [Fact]
    public async Task Wizard_LocalServerDetection_SmartTargetLang_AndLiveSampleTranslation()
    {
        var settings = new AppSettings { PersistenceDisabled = true, UiLanguage = "en", TargetLang = "en" };
        var service = new SettingsService(settings);
        using var http = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("11434") && url.EndsWith("/models"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"gemma4:12b"}]}""", Encoding.UTF8, "application/json"),
                };
            }
            if (url.EndsWith("/chat/completions"))
            {
                var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Привет! \"}}]}\n\n" +
                          "data: {\"choices\":[{\"delta\":{\"content\":\"Hakata готова.\"}}]}\n\n" +
                          "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));

        using var vm = new OnboardingViewModel(service, http);

        // Switching UI language to Russian auto-updates default TargetLang to Russian
        var ruUi = Assert.Single(SettingsViewModel.UiLanguageChoices, c => c.Code == "ru");
        vm.SelectedUiLanguage = ruUi;
        Assert.Equal("ru", vm.SelectedTargetLang.Iso);

        // Cloud preset exposes API key URL; local Ollama does not
        Assert.True(vm.HasApiKeyUrl);
        await vm.DetectLocalServersAsync();
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        var lmstudio = Assert.Single(vm.Presets, p => p.Id == "lmstudio");
        Assert.True(ollama.IsDetected);
        Assert.False(lmstudio.IsDetected);

        // Select detected Ollama, pick model, run live sample translation on Step 2
        vm.NextCommand.Execute(null); // -> Step 1
        vm.SelectPresetCommand.Execute(ollama);
        Assert.False(vm.HasApiKeyUrl);
        vm.Model = "gemma4:12b";
        vm.NextCommand.Execute(null); // -> Step 2

        await vm.RunSampleTranslationCommand.ExecuteAsync(null);
        Assert.Equal("Привет! Hakata готова.", vm.SampleOutput);
        Assert.False(vm.HasSampleError);

        // Quick Translate action persists on Finish
        vm.SelectedQuickTranslateAction = SettingsViewModel.QuickTranslateActionChoices[1]; // PasteResult
        vm.NextCommand.Execute(null); // -> Finish
        Assert.Equal(QuickTranslateAction.PasteResult, settings.QuickTranslateAction);
        Assert.Equal("ru", settings.TargetLang);
    }

    sealed class CancellableSampleHandler(TaskCompletionSource started, Action<CancellationToken> onToken) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                onToken(cancellationToken);
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    [Fact]
    public async Task Wizard_CancelsInFlightSampleOnTargetChangeAndGuardsSave()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sampleCt = default;
        var settings = new AppSettings { PersistenceDisabled = true, UiLanguage = "en", TargetLang = "en" };
        var service = new SettingsService(settings);
        using var http = new HttpClient(new CancellableSampleHandler(started, ct => sampleCt = ct));
        using var vm = new OnboardingViewModel(service, http);

        // Configure a provider and move to Step 2
        vm.NextCommand.Execute(null); // -> Step 1
        vm.BaseUrl = "https://api.example.com/v1";
        vm.ProviderName = "Custom";
        vm.ApiKey = "test-key";
        vm.Model = "m1";
        vm.NextCommand.Execute(null); // -> Step 2

        // Start sample translation, then switch target language -> cancels in-flight sample cleanly.
        var sampleTask = vm.RunSampleTranslationCommand.ExecuteAsync(null);
        await started.Task;
        vm.SelectedTargetLang = System.Linq.Enumerable.First(vm.TargetLangChoices, l => l.Iso == "de");
        Assert.True(sampleCt.IsCancellationRequested);
        await sampleTask;
        Assert.False(vm.SampleRunning);
        Assert.Equal("", vm.SampleOutput);
        Assert.Equal("", vm.SampleError);

        // Finish saves once cleanly; calling Finish again after close/save does not duplicate providers.
        var closedCount = 0;
        vm.CloseRequested += (_, _) => closedCount++;
        vm.NextCommand.Execute(null); // Finish
        Assert.Equal(1, closedCount);
        Assert.Single(settings.Providers);
    }

    [Fact]
    public void Wizard_RerunWithExistingProviders_PreservesAllProvidersAndPrices()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            Providers =
            [
                new ProviderConfig
                {
                    Name = "OpenAI",
                    BaseUrl = "https://api.openai.com/v1",
                    ApiKey = "sk-existing",
                    Model = "gpt-5-mini",
                    ExtraModels = ["gpt-5"],
                    ModelPrices = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["gpt-5-mini"] = new() { Input = 0.25, Output = 2.0 },
                    },
                },
            ],
        };
        var service = new SettingsService(settings);
        using var vm = new OnboardingViewModel(service);

        // Existing provider is preloaded into AddedProviders and next unused preset is prepared in the form.
        Assert.Single(vm.AddedProviders);
        Assert.Equal("OpenAI", vm.AddedProviders[0].Config.Name);
        Assert.NotEqual("OpenAI", vm.ProviderName);

        // Editing and re-adding the existing provider must preserve its ModelPrices too.
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Empty(vm.AddedProviders);
        Assert.Equal("OpenAI", vm.ProviderName);
        Assert.Equal("sk-existing", vm.ApiKey);
        vm.AddAnotherProviderCommand.Execute(null);
        Assert.Single(vm.AddedProviders);

        // Add Ollama as a second provider and finish the wizard.
        vm.NextCommand.Execute(null); // Step 0 -> 1
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        vm.Model = "gemma4:12b";
        vm.NextCommand.Execute(null); // Step 1 -> 2
        vm.NextCommand.Execute(null); // Finish

        Assert.True(vm.Completed);
        Assert.Equal(2, settings.Providers.Count);
        Assert.Equal("OpenAI", settings.Providers[0].Name);
        Assert.Equal("sk-existing", settings.Providers[0].ApiKey);
        Assert.Equal("gpt-5-mini", settings.Providers[0].Model);
        Assert.Equal(["gpt-5"], settings.Providers[0].ExtraModels);
        Assert.True(settings.Providers[0].TryGetPrice("gpt-5-mini", out var keptPrice));
        Assert.Equal(0.25, keptPrice.Input);
        Assert.Equal(2.0, keptPrice.Output);

        Assert.Equal("Ollama", settings.Providers[1].Name);
        Assert.Equal("gemma4:12b", settings.Providers[1].Model);
    }

    [Fact]
    public void OnboardingCanDiscardDraftNotifiesAcrossAllDraftMutations()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-1", Model = "gpt-5-mini" }],
        };
        using var http = new HttpClient();
        using var vm = new OnboardingViewModel(new SettingsService(settings), http);
        vm.Step = 1;

        var notifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingViewModel.CanDiscardDraft))
                notifications++;
        };

        Assert.False(vm.CanDiscardDraft);
        vm.ProviderName = "Custom Name";
        Assert.True(vm.CanDiscardDraft);
        Assert.True(notifications > 0);

        notifications = 0;
        vm.AddExtraModelCommand.Execute(null);
        Assert.True(notifications > 0);

        notifications = 0;
        vm.OnExtraModelEdited();
        Assert.True(notifications > 0);

        notifications = 0;
        vm.AddedProviders.RemoveAt(0);
        Assert.False(vm.CanDiscardDraft);
        Assert.True(notifications > 0);
    }

    sealed class RecordingLangApplier : Hakata.Infrastructure.ILanguageApplier
    {
        public string LastApplied { get; private set; } = "";
        public void Apply(string? code) => LastApplied = code ?? "";
    }

    [Fact]
    public void Wizard_RerunPreservesOrderTargetLangProgressAndRevertsLanguageOnCancel()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            UiLanguage = "ru",
            TargetLang = "en",
            Providers =
            [
                new ProviderConfig { Name = "Primary", BaseUrl = "https://primary.example/v1", ApiKey = "sk-1", Model = "m1" },
                new ProviderConfig { Name = "Secondary", BaseUrl = "https://secondary.example/v1", ApiKey = "sk-2", Model = "m2" },
            ],
        };
        var service = new SettingsService(settings);
        var langApplier = new RecordingLangApplier();

        // 1. Re-run with zero edits must not trigger HasUnsavedProgress, must keep TargetLang == "en",
        //    and dismissing after previewing a different UI language must revert it.
        using (var vm = new OnboardingViewModel(service, languageApplier: langApplier))
        {
            Assert.False(vm.HasUnsavedProgress);
            Assert.Equal("en", vm.SelectedTargetLang.Iso);

            vm.SelectedUiLanguage = Assert.Single(SettingsViewModel.UiLanguageChoices, c => c.Code == "ja");
            Assert.Equal("ja", langApplier.LastApplied);
            Assert.Equal("en", vm.SelectedTargetLang.Iso);

            vm.MarkDismissed();
            Assert.Equal("ru", langApplier.LastApplied);
        }

        // 2. Editing chip 0 (Primary) and finishing must keep Primary at index 0, and switching chips
        //    with an invalid draft must refuse instead of silently losing the provider.
        using (var vm = new OnboardingViewModel(service))
        {
            vm.NextCommand.Execute(null); // Step 0 -> 1
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            Assert.Equal("Primary", vm.ProviderName);

            // Break validation and click Secondary chip -> must stay on Primary with validation error, not drop Primary.
            vm.BaseUrl = "not-a-url";
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            Assert.True(vm.HasValidationError);
            Assert.Equal("Primary", vm.ProviderName);
            Assert.Single(vm.AddedProviders);

            // Restore valid URL and finish -> Primary stays index 0, Secondary stays index 1.
            vm.BaseUrl = "https://primary.example/v1";
            vm.NextCommand.Execute(null); // Step 1 -> 2
            vm.NextCommand.Execute(null); // Finish
            Assert.Equal(2, settings.Providers.Count);
            Assert.Equal("Primary", settings.Providers[0].Name);
            Assert.Equal("Secondary", settings.Providers[1].Name);
            Assert.Equal("en", settings.TargetLang);
        }
    }

    sealed class RecordingThemeApplier : IThemeApplier
    {
        public ThemeMode? LastApplied { get; private set; }
        public void Apply(ThemeMode theme) => LastApplied = theme;
    }

    sealed class BlockingProbeHandler : HttpMessageHandler
    {
        public TaskCompletionSource ProbeStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> ProbeRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LastToken { get; private set; }

        public void Reset()
        {
            ProbeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ProbeRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            ProbeStarted.TrySetResult();
            await using var reg = cancellationToken.Register(() => ProbeRelease.TrySetCanceled(cancellationToken));
            return await ProbeRelease.Task;
        }
    }

    [Fact]
    public void Wizard_AddAnotherProvider_AppliesSuggestedCloudModel_OnlyWhenUrlMatchesPreset()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        using var vm = new OnboardingViewModel(new SettingsService(settings));
        vm.NextCommand.Execute(null); // -> Step 1

        // Default OpenAI preset: blank Model populates SuggestedModel when BaseUrl matches preset URL
        vm.ApiKey = "sk-cloud-1";
        vm.Model = "";
        vm.AddAnotherProviderCommand.Execute(null);

        Assert.Single(vm.AddedProviders);
        Assert.Equal("gpt-6.2-sol", vm.AddedProviders[0].Config.Model);

        // Changing BaseUrl away from preset URL with blank Model must fail validation instead of reusing SuggestedModel
        var openRouter = Assert.Single(vm.Presets, p => p.Id == "openrouter");
        vm.SelectPresetCommand.Execute(openRouter);
        vm.BaseUrl = "https://custom-proxy.example.com/v1";
        vm.ApiKey = "sk-cloud-2";
        vm.Model = "";
        vm.AddAnotherProviderCommand.Execute(null);

        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("Validation_TierMissingModel", Loc.T("Settings_Providers_DefaultModel_Label")), vm.ValidationError);
        Assert.Single(vm.AddedProviders);
    }

    [Fact]
    public void Wizard_RerunRemoveAllProviders_ClearsSettingsAndSlots_AndSkipRestoresOnlyEditedOriginal()
    {
        // 1. Removing all providers on re-run + Skip + Finish must clear settings.Providers and reconcile slots
        var deletedSettings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            Providers =
            [
                new ProviderConfig { Name = "OldOpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-old", Model = "gpt-5" },
            ],
            BasicProvider = "OldOpenAI",
            BasicModel = "gpt-5",
            BasicEffort = "high",
            StandardProvider = "OldOpenAI",
            StandardModel = "gpt-5",
            StandardEffort = "medium",
            BestProvider = "OldOpenAI",
            BestModel = "gpt-5",
            BestEffort = "low",
            QuickTranslateProvider = "OldOpenAI",
            QuickTranslateModel = "gpt-5",
            QuickTranslateEffort = "minimal",
            InsightsProvider = "OldOpenAI",
            InsightsModel = "gpt-5",
            InsightsEffort = "low",
            SpeechProvider = "OldOpenAI",
            SpeechModel = "whisper-1",
            SoundProvider = "OldOpenAI",
            SoundModel = "tts-1",
        };
        using (var vm = new OnboardingViewModel(new SettingsService(deletedSettings)))
        {
            vm.NextCommand.Execute(null); // -> Step 1
            vm.RemoveAddedProviderCommand.Execute(vm.AddedProviders[0]);
            Assert.Empty(vm.AddedProviders);

            vm.SkipCommand.Execute(null); // -> Step 2
            Assert.False(vm.HasConfiguredProvider);
            Assert.Equal(Loc.T("Onboarding_Prefs_NoProviderNote"), vm.ReadySummaryText);

            vm.NextCommand.Execute(null); // -> Finish
            Assert.True(vm.Completed);
            Assert.Empty(deletedSettings.Providers);
            Assert.Equal("", deletedSettings.BasicProvider);
            Assert.Equal("", deletedSettings.BasicModel);
            Assert.Equal("", deletedSettings.BasicEffort);
            Assert.Equal("", deletedSettings.StandardProvider);
            Assert.Equal("", deletedSettings.StandardModel);
            Assert.Equal("", deletedSettings.StandardEffort);
            Assert.Equal("", deletedSettings.BestProvider);
            Assert.Equal("", deletedSettings.BestModel);
            Assert.Equal("", deletedSettings.BestEffort);
            Assert.Equal("", deletedSettings.QuickTranslateProvider);
            Assert.Equal("", deletedSettings.QuickTranslateModel);
            Assert.Equal("", deletedSettings.QuickTranslateEffort);
            Assert.Equal("", deletedSettings.InsightsProvider);
            Assert.Equal("", deletedSettings.InsightsModel);
            Assert.Equal("", deletedSettings.InsightsEffort);
            Assert.Equal("", deletedSettings.SpeechProvider);
            Assert.Equal("", deletedSettings.SpeechModel);
            Assert.Equal("", deletedSettings.SoundProvider);
            Assert.Equal("", deletedSettings.SoundModel);
        }

        // 2. Clicking Edit on the only provider and then Skip restores editingOriginal cleanly without dropping it
        var keptSettings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            Providers =
            [
                new ProviderConfig { Name = "Kept", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-kept", Model = "gpt-5" },
            ],
        };
        using (var vm = new OnboardingViewModel(new SettingsService(keptSettings)))
        {
            vm.NextCommand.Execute(null); // -> Step 1
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            Assert.Empty(vm.AddedProviders);

            vm.ProviderName = "AbandonedRename";
            vm.SkipCommand.Execute(null);

            Assert.Equal(2, vm.Step);
            Assert.Single(vm.AddedProviders);
            Assert.Equal("Kept", vm.AddedProviders[0].Config.Name);
            Assert.True(vm.HasConfiguredProvider);

            vm.NextCommand.Execute(null); // -> Finish
            Assert.Single(keptSettings.Providers);
            Assert.Equal("Kept", keptSettings.Providers[0].Name);
        }
    }

    [Fact]
    public async Task Wizard_ExtraModelsEditClearsSkip_AndUntouchedTestConnectionMarksDraftDirtyAndNotifiesDiscard()
    {
        // 1. Editing ExtraModels after Skip clears draftSkipped so the draft is saved
        var skipSettings = new AppSettings { PersistenceDisabled = true };
        using (var vm = new OnboardingViewModel(new SettingsService(skipSettings)))
        {
            vm.NextCommand.Execute(null); // -> Step 1
            var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
            vm.SelectPresetCommand.Execute(ollama);
            vm.SkipCommand.Execute(null);
            Assert.False(vm.HasConfiguredProvider);

            vm.BackCommand.Execute(null);
            vm.AddExtraModelCommand.Execute(null);
            vm.ExtraModels[0].Id = "extra-local";
            vm.OnExtraModelEdited();

            Assert.True(vm.HasConfiguredProvider);
            vm.NextCommand.Execute(null); // -> Step 2
            vm.NextCommand.Execute(null); // -> Finish
            Assert.Single(skipSettings.Providers);
            Assert.Equal(["extra-local"], skipSettings.Providers[0].ExtraModels);
        }

        // 2. Explicit TestConnection on untouched pre-selected local preset marks draftDirty, clears draftSkipped, notifies CanDiscardDraft
        var preSeeded = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k1", Model = "m1" },
                new ProviderConfig { Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1", ApiKey = "k2", Model = "m2" },
                new ProviderConfig { Name = "Gemini", BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai", ApiKey = "k3", Model = "m3" },
                new ProviderConfig { Name = "DeepSeek", BaseUrl = "https://api.deepseek.com/v1", ApiKey = "k4", Model = "m4" },
            ],
        };
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gemma4:12b"}]}""", Encoding.UTF8, "application/json"),
        }));
        using (var vm = new OnboardingViewModel(new SettingsService(preSeeded), http))
        {
            vm.NextCommand.Execute(null); // -> Step 1 (Ollama auto-selected with markDirty: false)
            Assert.Equal("ollama", vm.SelectedPreset.Id);
            Assert.False(vm.CanDiscardDraft);

            var discardNotifications = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OnboardingViewModel.CanDiscardDraft))
                    discardNotifications++;
            };

            await vm.TestConnectionCommand.ExecuteAsync(null);
            Assert.True(vm.ConnectionSucceeded);
            Assert.True(vm.CanDiscardDraft);
            Assert.True(discardNotifications > 0);
            Assert.Equal("gemma4:12b", vm.Model);

            vm.NextCommand.Execute(null); // -> Step 2 (must keep tested Ollama draft instead of skipping)
            Assert.Equal(2, vm.Step);
            vm.NextCommand.Execute(null); // -> Finish
            Assert.Equal(5, preSeeded.Providers.Count);
            Assert.Equal("Ollama", preSeeded.Providers[^1].Name);
        }
    }

    [Fact]
    public void Wizard_Validation_RejectsLocalOriginalEditedToCloudWithoutKey_AndCustomEmptyUrl()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "Ollama", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "gemma4:12b" },
            ],
        };
        using var vm = new OnboardingViewModel(new SettingsService(settings));
        vm.NextCommand.Execute(null); // -> Step 1

        // Edit keyless local provider into a cloud URL without setting ApiKey
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        vm.BaseUrl = "https://api.openai.com/v1";
        vm.NextCommand.Execute(null);

        Assert.Equal(1, vm.Step);
        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("Onboarding_Provider_KeyRequired"), vm.ValidationError);

        // Switching to "custom" with empty BaseUrl must report Validation_ProviderMissingBaseUrl
        var custom = Assert.Single(vm.Presets, p => p.Id == "custom");
        vm.SelectPresetCommand.Execute(custom);
        vm.ProviderName = "MyCustom";
        vm.NextCommand.Execute(null);

        Assert.Equal(1, vm.Step);
        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("Validation_ProviderMissingBaseUrl"), vm.ValidationError);
    }

    [Fact]
    public void Wizard_DraftMatchesConfig_ComparesNormalizedExtraModels()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "P1", BaseUrl = "not-a-url", ApiKey = "", Model = "m1", ExtraModels = ["e1"] },
                new ProviderConfig { Name = "P2", BaseUrl = "https://p2.example/v1", ApiKey = "sk-2", Model = "m2" },
            ],
        };
        using var vm = new OnboardingViewModel(new SettingsService(settings));
        vm.NextCommand.Execute(null); // -> Step 1

        // Load P1 (invalid URL) and only change whitespace in ExtraModels -> normalized ExtraModels still matches P1
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Equal("P1", vm.ProviderName);
        vm.ExtraModels[0].Id = " e1 ";
        vm.OnExtraModelEdited();
        vm.AddExtraModelCommand.Execute(null); // blank row normalizes out

        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]); // switch to P2 succeeds via DraftMatchesConfig
        Assert.Equal("P2", vm.ProviderName);

        // Switch back to P1 and mutate ExtraModels to a different ID -> DraftMatchesConfig returns false so switching blocks
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.Equal("P1", vm.ProviderName);
        vm.ExtraModels[0].Id = "e2";
        vm.OnExtraModelEdited();

        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
        Assert.True(vm.HasValidationError);
        Assert.Equal("P1", vm.ProviderName);
    }

    [Fact]
    public async Task Wizard_ProbeCancellationBeforeInvalidUrl_AndNextAdvancingGuardsAndDisposeAbort()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new BlockingProbeHandler();
        using var http = new HttpClient(handler);

        // 1. RunProbeAsync cancels active probe before rejecting an invalid BaseUrl
        var settings1 = new AppSettings { PersistenceDisabled = true };
        using (var vm = new OnboardingViewModel(new SettingsService(settings1), http))
        {
            vm.BaseUrl = "https://api.example.com/v1";
            vm.ApiKey = "sk-1";
            var firstProbe = vm.TestConnectionCommand.ExecuteAsync(null);
            await handler.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Mutate BaseUrl while Step == 0 (avoids QueueAutoProbe), then invoke TestConnection with invalid URL
            vm.BaseUrl = "not-a-url";
            await vm.TestConnectionCommand.ExecuteAsync(null);

            Assert.True(handler.LastToken.IsCancellationRequested);
            Assert.True(vm.HasValidationError);
            await firstProbe;
        }

        // 2. Next() sets IsAdvancing while awaiting in-flight probe and guards navigation/preset/chip actions
        handler.Reset();
        var settings2 = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "Existing", BaseUrl = "https://existing.example/v1", ApiKey = "sk-0", Model = "m0" }],
        };
        using (var vm = new OnboardingViewModel(new SettingsService(settings2), http))
        {
            vm.NextCommand.Execute(null); // -> Step 1
            vm.BaseUrl = "https://api.example.com/v1";
            vm.ApiKey = "sk-2";
            vm.Model = "m2";

            var probeTask = vm.TestConnectionCommand.ExecuteAsync(null);
            await handler.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var nextTask = vm.NextCommand.ExecuteAsync(null);

            Assert.True(vm.IsAdvancing);
            Assert.True(vm.IsBusyAdvancing);
            Assert.False(vm.CanNavigate);
            Assert.False(vm.CanTestOrAddProvider);

            var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
            vm.SelectPresetCommand.Execute(ollama);
            vm.BackCommand.Execute(null);
            vm.SkipCommand.Execute(null);
            vm.DiscardDraftCommand.Execute(null);
            vm.AddAnotherProviderCommand.Execute(null);
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            vm.RemoveAddedProviderCommand.Execute(vm.AddedProviders[0]);

            Assert.Equal(1, vm.Step);
            Assert.NotEqual("ollama", vm.SelectedPreset.Id);
            Assert.Single(vm.AddedProviders);

            handler.ProbeRelease.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"m2"}]}""", Encoding.UTF8, "application/json"),
            });
            await nextTask;
            await probeTask;

            Assert.False(vm.IsAdvancing);
            Assert.Equal(2, vm.Step);
        }

        // 3. Next() aborts advancing if disposed while awaiting probe
        handler.Reset();
        var settings3 = new AppSettings { PersistenceDisabled = true };
        var vmDisposed = new OnboardingViewModel(new SettingsService(settings3), http);
        vmDisposed.NextCommand.Execute(null); // -> Step 1
        vmDisposed.BaseUrl = "https://api.example.com/v1";
        vmDisposed.ApiKey = "sk-3";
        var probe3 = vmDisposed.TestConnectionCommand.ExecuteAsync(null);
        await handler.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var next3 = vmDisposed.NextCommand.ExecuteAsync(null);
        Assert.True(vmDisposed.IsAdvancing);

        vmDisposed.Dispose();
        handler.ProbeRelease.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"m3"}]}""", Encoding.UTF8, "application/json"),
        });
        await next3;
        await probe3;
        Assert.Equal(1, vmDisposed.Step);
        Assert.False(vmDisposed.IsAdvancing);
    }

    [Fact]
    public void Wizard_SelectPreset_ClearsEditingOriginalNameAndDoesNotRenameOldProvider()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            Providers = [new ProviderConfig { Name = "LegacyOpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "sk-1", Model = "gpt-5" }],
            StandardProvider = "LegacyOpenAI",
            StandardModel = "gpt-5",
        };
        using var vm = new OnboardingViewModel(new SettingsService(settings));
        vm.NextCommand.Execute(null); // -> Step 1
        vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);

        // Switching preset during edit must clear editingOriginal/editingOriginalName so Finish does not treat Ollama as a rename
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        vm.NextCommand.Execute(null); // -> Step 2
        vm.NextCommand.Execute(null); // -> Finish

        Assert.Single(settings.Providers);
        Assert.Equal("Ollama", settings.Providers[0].Name);
        Assert.Equal("", settings.StandardProvider);
        Assert.Equal("", settings.StandardModel);
    }

    [AvaloniaFact]
    public async Task Wizard_SampleEmptyResponseRetryClearAndFullwidthColonTrim()
    {
        var prevCode = Loc.Instance.CurrentCode;
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true };
            var service = new SettingsService(settings);
            var returnEmpty = true;
            using var http = new HttpClient(new StubHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    if (returnEmpty)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
                    throw new InvalidOperationException("upstream down");
                }
                throw new InvalidOperationException("probe boom");
            }));

            using var vm = new OnboardingViewModel(service, http);
            vm.NextCommand.Execute(null); // -> Step 1
            var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
            vm.SelectPresetCommand.Execute(ollama);
            vm.Model = "m1";
            vm.NextCommand.Execute(null); // -> Step 2

            // Empty 0-char completion sets Onboarding_Sample_EmptyResponse and switches button label to Footer_Retry
            Assert.Equal(Loc.T("Onboarding_Sample_TryButton"), vm.SampleButtonLabel);
            await vm.RunSampleTranslationCommand.ExecuteAsync(null);
            Assert.Equal("", vm.SampleOutput);
            Assert.Equal(Loc.T("Onboarding_Sample_EmptyResponse"), vm.SampleError);
            Assert.True(vm.HasSampleError);
            Assert.Equal(Loc.T("Footer_Retry"), vm.SampleButtonLabel);

            // Leaving Step 2 clears SampleOutput/SampleError/SampleErrorDetail
            vm.BackCommand.Execute(null);
            Assert.Equal("", vm.SampleOutput);
            Assert.Equal("", vm.SampleError);
            Assert.Equal("", vm.SampleErrorDetail);
            Assert.Equal(Loc.T("Onboarding_Sample_TryButton"), vm.SampleButtonLabel);

            // Fullwidth colon \uFF1A in zh-CN Onboarding_Provider_Failed must be trimmed before Errors_ProviderGeneric
            Loc.Instance.Apply("zh-CN");
            var prefix = Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':', '\uFF1A');
            var expectedProbeMsg = Loc.T("Errors_ProviderGeneric", prefix, "boom");
            Assert.Equal(expectedProbeMsg, ProviderProbeService.FormatFailureStatus("https://api.example.com/v1", new InvalidOperationException("boom")));
            Assert.DoesNotContain("\uFF1A:", expectedProbeMsg, StringComparison.Ordinal);
            Assert.DoesNotContain("\uFF1A\uFF1A", expectedProbeMsg, StringComparison.Ordinal);

            await vm.TestConnectionCommand.ExecuteAsync(null);
            Assert.Equal(Loc.T("Errors_ProviderGeneric", prefix, "probe boom"), vm.ConnectionStatus);

            returnEmpty = false;
            vm.NextCommand.Execute(null); // -> Step 2
            await vm.RunSampleTranslationCommand.ExecuteAsync(null);
            Assert.Equal(Loc.T("Errors_ProviderGeneric", prefix, "upstream down"), vm.SampleError);
            Assert.Equal("upstream down", vm.SampleErrorDetail);
            Assert.Equal(Loc.T("Footer_Retry"), vm.SampleButtonLabel);

            // Mutating provider/model config clears SampleError and SampleErrorDetail
            vm.BackCommand.Execute(null);
            vm.NextCommand.Execute(null);
            await vm.RunSampleTranslationCommand.ExecuteAsync(null);
            Assert.NotEmpty(vm.SampleError);
            vm.Model = "m2";
            Assert.Equal("", vm.SampleOutput);
            Assert.Equal("", vm.SampleError);
            Assert.Equal("", vm.SampleErrorDetail);
        }
        finally
        {
            Loc.Instance.Apply(prevCode);
        }
    }

    [Fact]
    public void Wizard_OpenApiKeyPageSurfacesLinkGuardError_AndMarkDismissedWithoutPersistRevertsPreview()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = false,
            UiLanguage = "en",
            Theme = ThemeMode.Light,
        };
        var langApplier = new RecordingLangApplier();
        var themeApplier = new RecordingThemeApplier();
        using var vm = new OnboardingViewModel(new SettingsService(settings), themeApplier: themeApplier, languageApplier: langApplier);

        // Non-HTTPS/local ApiKeyUrl is rejected by LinkGuard and surfaces SettingsVM_About_OpenBrowserFailed
        const string badUrl = "http://127.0.0.1/keys";
        var badPreset = new OnboardingViewModel.ProviderPreset(new ProviderPreset(
            "bad-key-url", "BadKey", "https://api.example.com/v1", "m1", MaterialIconKind.Key, ApiKeyUrl: badUrl));
        vm.NextCommand.Execute(null); // -> Step 1
        vm.SelectPresetCommand.Execute(badPreset);
        vm.OpenApiKeyPageCommand.Execute(null);

        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("SettingsVM_About_OpenBrowserFailed", badUrl), vm.ValidationError);

        // Preview language + theme, then MarkDismissed(persistFirstRun: false) -> reverts preview and keeps OnboardingCompleted = false
        vm.SelectedUiLanguage = Assert.Single(SettingsViewModel.UiLanguageChoices, c => c.Code == "ja");
        vm.SelectedTheme = SettingsViewModel.ThemeChoices[2]; // Dark
        Assert.Equal("ja", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Dark, themeApplier.LastApplied);

        vm.MarkDismissed(persistFirstRun: false);
        Assert.Equal("en", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Light, themeApplier.LastApplied);
        Assert.False(settings.OnboardingCompleted);
    }

    [Fact]
    public async Task Wizard_EditingBaseUrlOrClearingApiKey_ResetsConnectionStatusAndEnforcesKeyRequired()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gemma4:12b"}]}""", Encoding.UTF8, "application/json"),
        }));
        using var vm = new OnboardingViewModel(new SettingsService(settings), http);
        vm.NextCommand.Execute(null); // -> Step 1

        // 1. Tested local Ollama edited to cloud URL without API key resets connection status and fails key validation
        var ollama = Assert.Single(vm.Presets, p => p.Id == "ollama");
        vm.SelectPresetCommand.Execute(ollama);
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.ConnectionSucceeded);
        Assert.NotEmpty(vm.ConnectionStatus);

        vm.BaseUrl = "https://api.openai.com/v1";
        Assert.False(vm.ConnectionSucceeded);
        Assert.Equal("", vm.ConnectionStatus);
        Assert.Equal("", vm.ConnectionStatusDetail);
        Assert.False(vm.HasConnectionStatus);

        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("Onboarding_Provider_KeyRequired"), vm.ValidationError);

        // 2. Tested cloud preset with ApiKey cleared resets connection status and enforces key validation
        var openAi = Assert.Single(vm.Presets, p => p.Id == "openai");
        vm.SelectPresetCommand.Execute(openAi);
        vm.ApiKey = "sk-valid";
        await vm.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(vm.ConnectionSucceeded);
        Assert.NotEmpty(vm.ConnectionStatus);

        vm.ApiKey = "";
        Assert.False(vm.ConnectionSucceeded);
        Assert.Equal("", vm.ConnectionStatus);
        Assert.Equal("", vm.ConnectionStatusDetail);

        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Step);
        Assert.True(vm.HasValidationError);
        Assert.Equal(Loc.T("Onboarding_Provider_KeyRequired"), vm.ValidationError);
    }

    [Fact]
    public void Wizard_SuppressRollbackOnDispose_PreservesPreviewedAppearanceOnDismissAndDispose()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = false,
            UiLanguage = "en",
            Theme = ThemeMode.Light,
        };
        var langApplier = new RecordingLangApplier();
        var themeApplier = new RecordingThemeApplier();
        var vm = new OnboardingViewModel(new SettingsService(settings), themeApplier: themeApplier, languageApplier: langApplier);

        vm.SelectedUiLanguage = Assert.Single(SettingsViewModel.UiLanguageChoices, c => c.Code == "ja");
        vm.SelectedTheme = SettingsViewModel.ThemeChoices[2]; // Dark
        Assert.Equal("ja", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Dark, themeApplier.LastApplied);

        vm.SuppressRollbackOnDispose();
        vm.MarkDismissed(persistFirstRun: false);
        vm.Dispose();

        Assert.Equal("ja", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Dark, themeApplier.LastApplied);
        Assert.False(settings.OnboardingCompleted);
    }
}
