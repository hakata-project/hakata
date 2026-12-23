using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

/// <summary>The provider, model and reasoning effort that word insights may have for themselves.</summary>
public partial class SelfTest
{
    const string InsightSecret = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    static List<ProviderConfig> InsightModelProviders() =>
    [
        new() { Name = "Cloud", BaseUrl = "https://cloud.test/v1", Model = "cloud-default" },
        new() { Name = "Local", BaseUrl = "http://localhost:11434/v1", Model = "local-default" },
    ];

    [Theory]
    [InlineData("", "", "Local", "translator")]
    [InlineData("", "own", "Cloud", "own")] // like every slot: no provider means the first one
    [InlineData("Cloud", "", "Cloud", "cloud-default")]
    [InlineData("Local", "own", "Local", "own")]
    public void InsightModel_Route_IsTheTranslationOneUnlessSet(string provider, string model, string expectedProvider, string expectedModel)
    {
        var settings = new AppSettings { Providers = InsightModelProviders(), InsightsProvider = provider, InsightsModel = model };
        var route = settings.InsightsRoute(settings.RouteFor("Local", "translator", effort: null));
        Assert.Equal((expectedProvider, expectedModel), (route.Provider, route.Model));
    }

    [Theory]
    [InlineData("", "", "from-tier")]
    [InlineData("", "low", "low")] // the effort alone, on the model of the translation
    [InlineData("own", "", "common")] // the effort of a tier is not meant for another model
    [InlineData("own", "low", "low")]
    public void InsightModel_Route_HasItsOwnEffort(string model, string effort, string expected)
    {
        var settings = new AppSettings
        {
            Providers = InsightModelProviders(),
            ReasoningEffort = "common",
            InsightsModel = model,
            InsightsEffort = effort,
        };
        Assert.Equal(expected, settings.InsightsRoute(settings.RouteFor("Local", "translator", "from-tier")).Effort);
    }

    /// <summary>"Basic" of 1.5.0 was only for automatic insights in the main window: as the model of all insights it would
    /// send texts to a provider that the user has not chosen for them.</summary>
    [Fact]
    public void InsightModel_OldAutoLoadChoice_LoadsAndSendsNothingElsewhere()
    {
        const string old = """
            { "AutoInsights": true, "AutoInsightsModel": "basicFast", "BasicProvider": "Cloud", "BasicModel": "quick" }
            """;
        var settings = JsonSerializer.Deserialize<AppSettings>(old, AppJson.Options)!;
        settings.Providers = InsightModelProviders();
        SettingsNormalizer.Normalize(settings);

        Assert.True(settings.AutoInsights);
        var translation = settings.RouteFor("Local", "translator", effort: null);
        Assert.Equal(translation, settings.InsightsRoute(translation));
    }

    [AvaloniaFact]
    public Task InsightModel_Main_IsAskedForEveryInsightButNotForTheText()
    {
        var stub = new InsightFixProvider();
        return WithInsightMain(stub, async (vm, _) =>
        {
            var settings = lastInsightSettings!;
            settings.Providers = InsightModelProviders();
            vm.PickModel(new ModelChoice("Cloud", "picked-by-hand", "", false));
            await vm.TranslateAsync(); // the picked model has made the translation stale
            (settings.InsightsProvider, settings.InsightsModel) = ("Local", "own");

            await AssertAsksOwnModel(() => vm.InsightsAsync());
            await AssertAsksOwnModel(() => vm.InsightsForPhraseAsync("advice", fromOutput: false));
            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            await AssertAsksOwnModel(() => vm.MoreInsightVariantsAsync(insight));

            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.Equal("picked-by-hand", stub.ApplyRoute?.Model);

            settings.AutoInsights = true;
            await AssertAsksOwnModel(async () =>
            {
                await vm.TranslateAsync();
                await vm.WhenIdleAsync();
            });
        });

        async Task AssertAsksOwnModel(System.Func<Task> ask)
        {
            stub.InsightsRoute = null;
            await ask();
            Assert.Equal(("Local", "own"), (stub.InsightsRoute?.Provider, stub.InsightsRoute?.Model));
        }
    }

    [AvaloniaFact]
    public Task InsightModel_Quick_IsAskedForEveryInsightButNotForTheText()
    {
        var stub = new InsightFixProvider();
        return WithInsightQuick(stub, async vm =>
        {
            var settings = lastInsightSettings!;
            settings.Providers = InsightModelProviders();
            (settings.InsightsProvider, settings.InsightsModel) = ("Local", "own");

            await vm.InsightsAsync();
            Assert.Equal(("Local", "own"), (stub.InsightsRoute?.Provider, stub.InsightsRoute?.Model));

            var insight = NewInsight("advice", "совет", "рекомендация");
            vm.Insights = [insight];
            stub.InsightsRoute = null;
            await vm.MoreInsightVariantsAsync(insight);
            Assert.Equal("own", stub.InsightsRoute?.Model);

            Assert.True(await vm.ApplyInsightVariantAsync(insight, "рекомендация", useAi: true));
            Assert.Equal("cloud-default", stub.ApplyRoute?.Model);
        });
    }

    /// <summary>A text that only a local model may see must not reach the cloud through the insights.</summary>
    [AvaloniaTheory]
    [InlineData("Local", "Cloud", false)]
    [InlineData("Cloud", "Local", true)]
    public async Task InsightModel_SecretCheck_LooksAtTheModelThatGetsTheText(string translator, string insights, bool isAsked)
    {
        var stub = new InsightFixProvider { Translation = $"Ключ {InsightSecret}" };
        await WithInsightMain(stub, async (vm, _) =>
        {
            Setup();
            await vm.InsightsAsync();
            Assert.Equal(isAsked ? 1 : 0, stub.InsightsCalls);
        });
        stub.InsightsCalls = 0;
        await WithInsightQuick(stub, async vm =>
        {
            Setup();
            await vm.InsightsAsync();
            Assert.Equal(isAsked ? 1 : 0, stub.InsightsCalls);
        });

        void Setup()
        {
            var settings = lastInsightSettings!;
            settings.Providers = InsightModelProviders();
            settings.SkipSecretCheckForLocalProviders = true;
            settings.StandardProvider = translator;
            settings.InsightsProvider = insights;
        }
    }

    [Fact]
    public void InsightModel_Settings_SaveAndCheckTheProvider() => WithTempHome(_ =>
    {
        var settings = new AppSettings { Providers = InsightModelProviders() };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        var slot = vm.Slots.Insights;
        Assert.Equal(Loc.T("SettingsVM_Slots_InsightsFallbackHint"), slot.ProviderChoice.Label);

        slot.Model = "own"; // now the empty provider is the first one, as in every slot
        Assert.Contains("Cloud", slot.ProviderChoice.Label);
        slot.Model = "";
        Assert.False(vm.IsDirty);

        slot.Effort = "low";
        Assert.True(vm.IsDirty);
        slot.Effort = "";
        Assert.False(vm.IsDirty);

        slot.Provider = "Local";
        Assert.True(vm.IsDirty);
        Assert.Contains("local-default", slot.ProviderModels);
        slot.Model = "own";
        slot.Effort = "low";
        vm.SaveCommand.Execute(null);
        Assert.Equal(("Local", "own", "low"), (settings.InsightsProvider, settings.InsightsModel, settings.InsightsEffort));

        vm.Providers.Row("Local")!.ChatCatalog = [new ModelListing("own", null, null, ["minimal", "high"])];
        vm.Slots.OnCatalogsLoaded(reportStatus: false);
        Assert.Equal(["", "minimal", "high", "low"], slot.Efforts.Select(e => e.Value)); // what this model declares and the saved one

        slot.Provider = "Gone";
        vm.SaveCommand.Execute(null);
        Assert.Contains("Gone", vm.Error);
        Assert.Equal(SettingsValidator.TranslationTab, vm.SettingsTab);
        Assert.Equal("Local", settings.InsightsProvider);
    });

    [Fact]
    public void InsightModel_Settings_OfferOnlyTheEffortsOfTheTranslationWhileTheyFollowIt() => WithTempHome(_ =>
    {
        var settings = new AppSettings
        {
            Providers = InsightModelProviders(),
            BasicProvider = "Local",
            StandardProvider = "Local",
            BestProvider = "Local",
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        // the model of every tier takes no effort; "Cloud", which nothing uses, says nothing about it
        vm.Providers.Row("Local")!.ChatCatalog = [new ModelListing("local-default", null, null, Parameters: ["temperature"])];
        vm.Slots.OnCatalogsLoaded(reportStatus: false);
        Assert.Equal([""], vm.Slots.EffortChoices.Select(e => e.Value));
        Assert.Equal([""], vm.Slots.Insights.Efforts.Select(e => e.Value));

        vm.Slots.Insights.Provider = "Cloud";
        Assert.Contains("low", vm.Slots.Insights.Efforts.Select(e => e.Value));
    });

    [AvaloniaFact]
    public void InsightModel_Settings_RowsAreOnTheTranslationPage() => WithTempHome(_ =>
    {
        using var services = AppServices.Create();
        services.GetRequiredService<SettingsService>().Settings.Providers = InsightModelProviders();
        var window = services.GetRequiredService<SettingsWindow>();
        window.Show();
        try
        {
            var tabs = window.FindControl<TabControl>("Tabs")!;
            tabs.SelectedIndex = SettingsValidator.TranslationTab;
            Pump(15);
            var page = window.FindControl<Views.Settings.TranslationPage>("TranslationPageView")!;
            var provider = page.FindControl<SearchablePicker>("InsightsProviderBox")!;
            var model = page.FindControl<ModelPicker>("InsightsModelBox")!;
            Assert.True(provider.IsEffectivelyVisible && model.IsEffectivelyVisible);
            Assert.Equal(Loc.T("SettingsVM_Slots_InsightsFallbackHint"), model.PlaceholderText);

            var slot = ((SettingsViewModel)window.DataContext!).Slots.Insights;
            model.Text = "own";
            Pump(5);
            Assert.Equal(("", "own"), (slot.Provider, slot.Model));
            Assert.Contains("Cloud", provider.SelectedItem?.ToString());

            provider.SelectedItem = slot.Providers.First(p => p.Value == "Local");
            Pump(5);
            Assert.Equal(("Local", "own"), (slot.Provider, slot.Model));

            var effort = page.FindControl<SearchablePicker>("InsightsEffortBox")!;
            Assert.True(effort.IsEffectivelyVisible);
            effort.SelectedItem = slot.Efforts.First(e => e.Value == "low");
            Pump(5);
            Assert.Equal("low", slot.Effort);
        }
        finally
        {
            window.Close();
        }
    });
}