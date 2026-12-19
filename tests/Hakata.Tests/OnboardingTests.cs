using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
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
}
