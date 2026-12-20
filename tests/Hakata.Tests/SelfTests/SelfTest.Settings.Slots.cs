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
    /// <summary>One streamed run against a mock endpoint, to inspect the request the provider actually sends.</summary>
    [Fact]
    public async Task EffortPayload()
    {
        foreach (var (effort, expected) in new[] { ("high", true), ("", false) })
        {
            var (listener, baseUrl, bodies) = await StartMock("Hallo");
            try
            {
                var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }], ReasoningEffort = effort };
                using var http = new HttpClient();
                var provider = new OpenAiCompatibleProvider(http, settings);
                await foreach (var _ in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(),
                                   QualityTier.Standard, TestContext.Current.CancellationToken))
                {
                }
                var body = bodies[0];
                Assert.True(body.Contains("\"reasoning_effort\":\"" + effort + "\"") == expected,
                    $"effort: reasoning_effort sent only when set ({effort})");
                Assert.True(body.Contains("\"temperature\"") != expected, $"effort: temperature dropped with an effort ({effort})");
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    /// <summary>
    /// The settings routing defects of #0009: a provider switch rebuilds the effort lists, a slot
    /// naming a provider that is gone with no model of its own is refused on Save, and a catalog
    /// reload stashes the published price dialog-locally instead of mutating the live settings.
    /// </summary>
    [AvaloniaFact]
    public async Task SettingsRouting()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var settings = new SettingsService(new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "vendor", BaseUrl = "https://vendor.example/v1", Model = "shared" },
                new ProviderConfig { Name = "openrouter", BaseUrl = "https://openrouter.example/v1", ApiKey = "kb", Model = "shared" },
            ],
        });
        var vm = new SettingsViewModel(settings, http);
        vm.Providers.Row("vendor")!.ChatCatalog = [new ModelListing("shared", null, null, ["minimal", "high"])];
        vm.Providers.Row("openrouter")!.ChatCatalog = [new ModelListing("shared", null, null, ["low"])];

        vm.Slots.BasicProvider = "vendor";
        Assert.True(vm.Slots.BasicEfforts.Select(c => c.Value).SequenceEqual(["", "minimal", "high"]),
            "routing: the basic tier offers the efforts its own provider publishes");
        vm.Slots.BasicProvider = "openrouter"; // same model id, different provider
        Assert.True(vm.Slots.BasicEfforts.Select(c => c.Value).SequenceEqual(["", "low"]),
            "routing: switching providers with the same model rebuilds the effort list");

        // a slot naming a provider that is gone with no model of its own is refused on Save
        var ghost = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "only", BaseUrl = "https://only.example/v1", Model = "m" }],
        });
        var gvm = new SettingsViewModel(ghost, http);
        var closed = false;
        gvm.CloseRequested += (_, _) => closed = true;
        gvm.Slots.BasicProvider = "removed"; // renamed away; no row carries it any more
        gvm.SaveCommand.Execute(null);
        Assert.True(gvm.Error.Contains("Pick a model for the Basic tier"),
            $"routing: a slot naming a removed provider with an empty model is refused ({gvm.Error})");
        Assert.True(!closed, "routing: the refused save leaves the dialog open");

        // a catalog reload stashes the published price dialog-locally; the live prices move on Save
        var priced = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
        });
        var pvm = new SettingsViewModel(priced, http);
        pvm.Providers.Row("p")!.ChatCatalog = [new ModelListing("m", 2, 8)];
        pvm.Slots.OnCatalogsLoaded(); // the listings answered
        Assert.True(priced.Settings.InputPricePerMTok == 0 && priced.Settings.OutputPricePerMTok == 0,
            "routing: a catalog reload leaves the live prices untouched before Save");
        Assert.True(pvm.Slots.HasPublishedPrices && pvm.Slots.PublishedInput == 2 && pvm.Slots.PublishedOutput == 8,
            "routing: the published price is stashed in the dialog");
        var usage = new UsageViewModel(priced, new EmptyCatalog()); // the footer VM on the same service, as MainWindow builds it
        var priceRaised = new List<string>();
        usage.PropertyChanged += (_, e) => priceRaised.Add(e.PropertyName!);
        pvm.SaveCommand.Execute(null);
        Assert.True(priced.Settings.PricesFor(priced.Settings.Route(priced.Settings.Tier)) == (2, 8),
            "routing: Save applies the stashed published price");
        Assert.True(priceRaised.Contains(nameof(UsageViewModel.InputPrice)) && priceRaised.Contains(nameof(UsageViewModel.OutputPrice)),
            "routing: the dialog's SetPrices raises PricesChanged, so the footer VM re-notifies InputPrice/OutputPrice with no RefreshPrices");

        // the user's typed prices win: a configured price is not overwritten by the listing
        var typed = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
            InputPricePerMTok = 5,
        });
        var tvm = new SettingsViewModel(typed, http);
        tvm.Providers.Row("p")!.ChatCatalog = [new ModelListing("m", 2, 8)];
        tvm.Slots.OnCatalogsLoaded();
        var typedClosed = false;
        tvm.CloseRequested += (_, _) => typedClosed = true;
        tvm.SaveCommand.Execute(null);
        Assert.True(typed.Settings.PricesFor(typed.Settings.Route(typed.Settings.Tier)).Input == 5 && typedClosed,
            "routing: Save keeps the user's typed price and closes the dialog");

        await ReloadAbortKeepsWalking(); // a row timeout must not abort the provider walk
        await ReloadSpinnerSurvivesSupersede(); // a superseded reload must not clear the spinner
        SaveFailureIsLiveButUnsaved(); // a failed save is live but unsaved, and republishes the label
    }

    /// <summary>Issue 7: a save that fails after the live settings were mutated must say the new config is
    /// live but unsaved, and must republish the header model label like a successful write does.</summary>
    static void SaveFailureIsLiveButUnsaved() => WithTempHome(dir =>
    {
        // a directory where settings.json should be makes the atomic rename fail
        Directory.CreateDirectory(Path.Combine(dir, "settings.json"));
        var svc = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "m" }],
        });
        using var http = new HttpClient();
        var vm = new SettingsViewModel(svc, http);
        vm.Providers.Row("p")!.ChatCatalog = [new ModelListing("m", 2, 8)];
        vm.Slots.OnCatalogsLoaded(); // stashes a published price, so Save writes prices before the file write
        var republished = 0;
        vm.LabelRefreshRequested += () => republished++;
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;
        vm.SaveCommand.Execute(null);
        Assert.True(vm.Error.Contains("Running on the new settings, but saving failed"),
            $"save failure: the error says the new config is live but not saved ({vm.Error})");
        Assert.True(republished == 1, "save failure: the header model label republish was attempted");
        Assert.True(!closed, "save failure: the failed save leaves the dialog open");
        Assert.True(svc.Settings.PricesFor(svc.Settings.Route(svc.Settings.Tier)) == (2, 8) && svc.Settings.Providers.Count == 1,
            "save failure: the live settings carry the new values even though the disk write failed");
    });

    /// <summary>A catalog that publishes nothing, so nothing auto-prices in these checks.</summary>
    sealed class EmptyCatalog : IModelCatalog
    {
        public Task<List<ModelListing>> ListModelCatalogAsync(ProviderRoute route, CancellationToken ct = default) =>
            Task.FromResult<List<ModelListing>>([]);
    }

    /// <summary>#0068/#0069: one write path for the price pair - SettingsService.SetPrices applies, saves and
    /// raises PricesChanged, so a footer edit lands on disk and a write from another party (the auto-fill)
    /// still reaches the bindings; the old setter guard compared against a value the model did not own.</summary>
    [AvaloniaFact]
    public void PriceWritePath() => WithTempHome(_ =>
    {
        var svc = new SettingsService(new AppSettings()); // no providers, so nothing auto-prices
        var usage = new UsageViewModel(svc, new EmptyCatalog());
        var raised = new List<string>();
        usage.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);

        usage.InputPrice = 7;
        Assert.True(raised.Contains(nameof(UsageViewModel.InputPrice)) && svc.Settings.InputPricePerMTok == 7,
            "prices: a footer edit applies to the settings and notifies the binding");
        Assert.True(File.Exists(AppSettings.FilePath) && SettingsService.Load().InputPricePerMTok == 7,
            "#0068: the footer price edit is saved to settings.json, not just held in memory");

        raised.Clear();
        usage.OutputPrice = 21;
        Assert.True(raised.Contains(nameof(UsageViewModel.OutputPrice)) && svc.Settings.OutputPricePerMTok == 21,
            "prices: the output price edit applies and notifies");

        // #0069: a price written by another party must reach the bindings even though the view model
        // never saw the write happen
        var fresh = new SettingsService(new AppSettings());
        var usage2 = new UsageViewModel(fresh, new EmptyCatalog());
        var raised2 = new List<string>();
        usage2.PropertyChanged += (_, e) => raised2.Add(e.PropertyName!);
        fresh.SetPrices(3, 15, onlyIfUntouched: true);
        Assert.True(raised2.Contains(nameof(UsageViewModel.InputPrice)) && raised2.Contains(nameof(UsageViewModel.OutputPrice))
              && fresh.Settings.InputPricePerMTok == 3 && fresh.Settings.OutputPricePerMTok == 15,
            "#0069: a price written outside the view model still raises PropertyChanged for both prices");

        // a pair the user typed wins over a published one
        raised2.Clear();
        fresh.SetPrices(2, 8, onlyIfUntouched: true);
        Assert.True(fresh.Settings.InputPricePerMTok == 3 && fresh.Settings.OutputPricePerMTok == 15
              && !raised2.Contains(nameof(UsageViewModel.InputPrice)) && !raised2.Contains(nameof(UsageViewModel.OutputPrice)),
            "prices: onlyIfUntouched keeps the typed pair and raises nothing");

        // the footer re-prices the last run when a price lands
        usage.SetUsage(new TokenUsage(1_000_000, 500_000, Estimated: false));
        Assert.True(usage.UsageLabel.EndsWith("~$17.5000"),
            $"prices: the footer prices the last run from the live prices ('{usage.UsageLabel}')");
        usage.InputPrice = 1;
        Assert.True(usage.UsageLabel.EndsWith("~$11.5000"),
            $"prices: a price write re-prices the last run's label ('{usage.UsageLabel}')");
    });

    /// <summary>Per-(provider, model) pricing: cloud prices never leak onto local providers (Ollama)
    /// or other models on the same provider, Settings Save preserves them, and legacy global prices
    /// migrate onto a non-local provider on load.</summary>
    [AvaloniaFact]
    public void PerModelPricingIsolatesLocalAndModels() => WithTempHome(_ =>
    {
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "Cloud", BaseUrl = "https://openrouter.ai/api/v1", Model = "gpt-4o-mini" },
                new ProviderConfig { Name = "Local", BaseUrl = "http://localhost:11434", Model = "translategemma" },
            ],
            BasicProvider = "Cloud",
            BasicModel = "gpt-4o-mini",
            StandardProvider = "Local",
            StandardModel = "translategemma",
            BestProvider = "Cloud",
            BestModel = "claude-sonnet",
            Tier = QualityTier.Basic,
        };
        var svc = new SettingsService(settings);
        var usage = new UsageViewModel(svc, new EmptyCatalog());

        // set distinct prices on two models of the same cloud provider
        usage.InputPrice = 0.15m;
        usage.OutputPrice = 0.60m;

        settings.Tier = QualityTier.Best;
        usage.RefreshForRoute();
        Assert.Equal(0m, usage.InputPrice);
        Assert.Equal(0m, usage.OutputPrice);
        usage.InputPrice = 3m;
        usage.OutputPrice = 15m;

        // local provider stays $0 and never inherits cloud prices
        settings.Tier = QualityTier.Standard;
        usage.RefreshForRoute();
        Assert.Equal(0m, usage.InputPrice);
        Assert.Equal(0m, usage.OutputPrice);
        var localRoute = settings.Route(QualityTier.Standard);
        Assert.Equal((0d, 0d), settings.PricesFor(localRoute));
        Assert.Null(Pricing.Cost(new TokenUsage(10_000, 2_000, Estimated: false), localRoute));

        // both cloud models retain their independent prices
        Assert.Equal((0.15, 0.60), settings.PricesFor(QualityTier.Basic));
        Assert.Equal((3.0, 15.0), settings.PricesFor(QualityTier.Best));

        // Settings dialog Save preserves per-model prices on every provider
        using var http = new HttpClient();
        var svm = new SettingsViewModel(svc, http);
        svm.SaveCommand.Execute(null);
        var reloaded = SettingsService.Load();
        Assert.Equal((0.15, 0.60), reloaded.PricesFor(QualityTier.Basic));
        Assert.Equal((0.0, 0.0), reloaded.PricesFor(QualityTier.Standard));
        Assert.Equal((3.0, 15.0), reloaded.PricesFor(QualityTier.Best));

        // Legacy global prices migrate onto the non-local provider and never stick to localhost
        WithTempHome(_ =>
        {
            File.WriteAllText(AppSettings.FilePath, """
            {
              "Providers": [
                { "Name": "Local", "BaseUrl": "http://localhost:11434", "Model": "translategemma" },
                { "Name": "Cloud", "BaseUrl": "https://api.example/v1", "Model": "gpt-4o" }
              ],
              "StandardProvider": "Local",
              "BestProvider": "Cloud",
              "Tier": "standard",
              "InputPricePerMTok": 2.5,
              "OutputPricePerMTok": 10.0
            }
            """);
            var migrated = SettingsService.Load();
            Assert.Equal(2, migrated.Providers.Count);
            Assert.Equal(0d, migrated.InputPricePerMTok);
            Assert.Equal(0d, migrated.OutputPricePerMTok);
            Assert.Equal((0d, 0d), migrated.PricesFor(QualityTier.Standard));
            Assert.Equal((2.5, 10.0), migrated.PricesFor(QualityTier.Best));
        });
    });

    [AvaloniaFact]
    public async Task SettingsEffortOptions()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            const string body = "{\"data\":[{\"id\":\"openai/gpt-5-mini\",\"vendor\":{\"reasoning\":{\"supported\":[\"max\",\"high\",\"medium\",\"low\",\"minimal\"],\"default\":\"medium\"}}}]}";
            var bytes = Encoding.UTF8.GetBytes(body);
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });
        try
        {
            using var http = new HttpClient();
            var settings = new SettingsService(new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v3/compat", Model = "openai/gpt-5-mini" }],
                StandardEffort = "ludicrous", // a stored value the provider never listed
            });
            var vm = new SettingsViewModel(settings, http);
            vm.Providers.RefreshModelsCommand.Execute(null);
            // the fallback vocabulary contains xhigh; the provider's five-value list does not
            for (var i = 0; i < 100 && vm.Slots.EffortChoices.Any(c => c.Value == "xhigh"); i++) await Task.Delay(100);

            var labels = vm.Slots.StandardEfforts.Select(c => c.Label).ToList();
            Assert.True(labels[0] == "provider default", "effort dropdown: an empty choice means the provider default");
            Assert.True(labels.Contains("max") && labels.Contains("minimal"), "effort dropdown: takes the provider's own list");
            Assert.True(!labels.Contains("xhigh"), "effort dropdown: offers nothing the provider did not list");
            Assert.True(labels.Contains("ludicrous"), "effort dropdown: a stored value the provider dropped stays selectable");
            Assert.True(vm.Slots.EffortHint.Contains("its own provider publishes"), "effort dropdown: says where the values came from");

            Assert.True(vm.Slots.StandardEffortChoice.Value == "ludicrous", "effort dropdown: selection follows the stored value");
            vm.Slots.StandardEffortChoice = vm.Slots.StandardEfforts.First(c => c.Value == "high");
            Assert.True(vm.Slots.StandardEffort == "high", "effort dropdown: picking a value fills the field");
            vm.SaveCommand.Execute(null);
            Assert.True(settings.Settings.StandardEffort == "high", "effort dropdown: save keeps the picked effort");
            vm.Slots.StandardEffortChoice = vm.Slots.StandardEfforts[0];
            vm.SaveCommand.Execute(null);
            Assert.True(settings.Settings.StandardEffort == "", "effort dropdown: picking the default clears the setting");
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>The header model switcher: the menu lists the current tier's provider models with the
    /// active one marked, picking writes the per-tier override through the one save path, and an empty
    /// pick returns the tier to the provider's default.</summary>
    [AvaloniaFact]
    public async Task ModelSwitcher()
    {
        var prefix = LocalPrefix();
        using var server = ModelsServer(prefix, "[{\"id\":\"model-a\"},{\"id\":\"model-b\"}]");
        await WithTempHomeAsync(async dir =>
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var bare = NewTranslateVm(new AppSettings(), dir, http);
            Assert.True(bare.ModelName == "no provider connected",
                "model menu: with no provider the header button carries the first-run hint");
            await bare.LoadModelMenuAsync();
            Assert.True(bare.ModelChoices.Count == 0 && bare.ModelMenuStatus.Contains("no provider"),
                "model menu: with no provider the menu offers only its Settings row");

            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "model-a" }],
            };
            var vm = NewTranslateVm(settings, dir, http);
            Assert.True(vm.ModelName == "model-a", "model menu: the header shows the provider default when no override is set");
            var raised = new List<string>(); // #0074: the header button needs the notification, not just the new value
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);

            await vm.LoadModelMenuAsync();
            Assert.True(vm.ModelChoices.Count == 1 && vm.ModelChoices[0].Id == "model-a" && vm.ModelChoices[0].IsCurrent,
                "model menu: only user-added models are offered - here just the provider default, marked (no /models listing)");

            vm.PickModel("model-b");
            Assert.True(vm.ModelMenu.HasOverride && vm.ModelMenu.ActiveRoute.Model == "model-b" && vm.ModelName == "model-b",
                "model menu: picking a model sets a session override and republishes the header label");
            Assert.True(settings.StandardModel == "",
                "model menu: session override does not mutate saved tier settings");
            Assert.True(raised.Contains(nameof(TranslateViewModel.ModelName)),
                "model menu: picking raises PropertyChanged(ModelName), so the header button repaints (#0074)");
            Assert.True(vm.ModelChoices.Single(c => c.IsCurrent).Id == "model-b",
                "model menu: the picked row is the marked one");
            Assert.False(vm.Chrome.IsStandardTier,
                "model menu: tier pills uncheck while a session model override is active");

            vm.Chrome.SelectBestTierCommand.Execute(null);
            Assert.True(raised.Contains(nameof(TranslateViewModel.ModelName)),
                "model menu: a tier switch raises PropertyChanged(ModelName) (#0074)");
            Assert.False(vm.ModelMenu.HasOverride,
                "model menu: clicking a tier clears the session override and restores the tier route");
            Assert.True(vm.ModelName == "model-a" && vm.Chrome.IsBestTier,
                "model menu: tier switch restores the tier's configured model");
        });
    }

    [Fact]
    public void UsageViewModelPriceSettersDoNotThrowOnSaveFailure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            // Force SettingsService.Save() to fail by making settings.json a directory.
            Directory.CreateDirectory(Path.Combine(dir, "settings.json"));
            AppSettings.DirOverride = dir;

            var settings = new AppSettings();
            var service = new SettingsService(settings);
            var catalog = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new UsageViewModel(service, catalog);

            vm.InputPrice = 1.25m;
            vm.OutputPrice = 2.50m;

            Assert.Equal(1.25m, vm.InputPrice);
            Assert.Equal(2.50m, vm.OutputPrice);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UsageViewModelLiveCompletionRepricesWhenPricesChange()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-5" }],
        };
        var svc = new SettingsService(settings);
        using var vm = new UsageViewModel(svc, new EmptyCatalog());

        var entry = new HistoryEntry { PromptTokens = 1000, CompletionTokens = 500 };
        vm.SetUsage(entry, new TokenUsage(1000, 500, Estimated: false));
        Assert.DoesNotContain("$", vm.UsageLabel, StringComparison.Ordinal);

        vm.InputPrice = 10m;
        vm.OutputPrice = 20m;
        Assert.Contains("$", vm.UsageLabel, StringComparison.Ordinal);
        Assert.Equal("OpenAI · gpt-5", vm.ActiveRouteLabel);
    }

    [AvaloniaFact]
    public void ModelPickerFavoritesSortFirstAndToggleWithoutClosing()
    {
        var favs = new List<string> { "claude-3.7-sonnet" };
        var picker = new Hakata.Controls.ModelPicker
        {
            Width = 220,
            ItemsSource = new[] { "gpt-4o", "gpt-4o-mini", "claude-3.7-sonnet" },
            FavoriteModels = favs.ToList(),
        };
        picker.ToggleFavoriteCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<string>(id =>
        {
            if (id is null) return;
            if (!favs.Remove(id)) favs.Add(id);
            picker.FavoriteModels = favs.ToList();
        });

        var window = new Window { Width = 400, Height = 300, Content = picker };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            picker.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var list = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            Assert.NotNull(list);
            var shown = list.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList() ?? [];
            Assert.Equal(["claude-3.7-sonnet", "gpt-4o", "gpt-4o-mini"], shown);

            // Clicking the star button on gpt-4o-mini promotes it to favorites without closing the popup.
            var starBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(list)
                .OfType<Button>()
                .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Star gpt-4o-mini");
            Assert.NotNull(starBtn);
            starBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.True(picker.IsDropDownOpen);
            var reordered = list.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList() ?? [];
            Assert.Equal(["gpt-4o-mini", "claude-3.7-sonnet", "gpt-4o"], reordered);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SearchablePickerSupportsItemsSourceAndShowSearchFalse()
    {
        var choices = SettingsViewModel.QuickTierChoices;
        var picker = new Hakata.Controls.SearchablePicker
        {
            Width = 200,
            ShowSearch = false,
            ItemsSource = choices,
            SelectedItem = choices[1],
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SettingsViewModel.QualityTierChoice>(
                (c, _) => new TextBlock { Text = c?.Label ?? "" }),
        };
        var window = new Window { Width = 400, Height = 300, Content = picker };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, picker.SelectedIndex);

            picker.IsDropDownOpen = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(picker.IsDropDownOpen);

            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var pickerList = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<Hakata.Controls.PickerList>().FirstOrDefault();
            var list = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            var searchBox = pickerList is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(pickerList)
                .OfType<TextBox>().FirstOrDefault();
            Assert.NotNull(pickerList);
            Assert.NotNull(list);
            Assert.NotNull(searchBox);
            Assert.False(searchBox.IsVisible);

            list.SelectedIndex = 2;
            list.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = list,
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsDropDownOpen);
            Assert.Equal(choices[2], picker.SelectedItem);
            Assert.Equal(2, picker.SelectedIndex);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ModelPickerOpenAllShowsAllItemsAndClearResetsText()
    {
        var picker = new Hakata.Controls.ModelPicker
        {
            ItemsSource = new[] { "gpt-4o", "gpt-4o-mini", "claude-3.7-sonnet" },
            Text = "gpt-4o-mini",
        };
        var window = new Window { Width = 400, Height = 300, Content = picker };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            picker.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(picker.IsDropDownOpen);
            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var pickerList = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<Hakata.Controls.PickerList>().FirstOrDefault();
            var list = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            var searchBox = pickerList is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(pickerList)
                .OfType<TextBox>().FirstOrDefault();
            Assert.NotNull(pickerList);
            Assert.NotNull(list);
            Assert.NotNull(searchBox);
            var shown = list.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList() ?? [];
            Assert.Equal(["gpt-4o", "gpt-4o-mini", "claude-3.7-sonnet"], shown);

            // Typing in the popup search box narrows the list with FuzzyMatch and Enter commits it.
            searchBox.Text = "sonnet";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var filtered = list.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList() ?? [];
            Assert.Equal(["claude-3.7-sonnet"], filtered);
            searchBox.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = searchBox,
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsDropDownOpen);
            Assert.Equal("claude-3.7-sonnet", picker.Text);

            // Clear button resets Text back to empty.
            var clearBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Button>()
                .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Clear");
            Assert.NotNull(clearBtn);
            clearBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("", picker.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ModelPickerVirtualizesLargeCatalogs()
    {
        var catalog = new BatchObservableCollection<string>();
        var items = Enumerable.Range(0, 500)
            .Select(i => i < 480 ? $"provider/model-{i:D3}" : $"provider/very-long-model-identifier-{i:D3}")
            .ToList();
        var picker = new Hakata.Controls.ModelPicker { Width = 220, ItemsSource = catalog };
        var changes = 0;
        catalog.CollectionChanged += (_, _) => changes++;
        catalog.ReplaceAll(items);
        Assert.Equal(1, changes);

        var window = new Window { Width = 620, Height = 480, Content = new StackPanel { Children = { picker } } };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            picker.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(picker.IsDropDownOpen);

            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var list = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            Assert.NotNull(list);
            var realized = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(list).OfType<ListBoxItem>().Count();
            Assert.True(realized > 0 && realized < 60, $"expected virtualized rows (< 60), got {realized}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ProviderScopedSlotsAndSessionCache()
    {
        var baseA = LocalPrefix().TrimEnd('/');
        var baseB = LocalPrefix().TrimEnd('/');
        using var listenerA = ModelsServer(baseA + "/", "[{\"id\":\"a-one\"},{\"id\":\"a-two\"}]");
        using var listenerB = ModelsServer(baseB + "/", "[{\"id\":\"b-one\"},{\"id\":\"b-two\"}]");

        var settings = TwoProviderSettings(baseA, baseB, vendorModel: "v-def", openrouterModel: "or-def");
        settings.Settings.Providers[0].ExtraModels = ["v-extra"];
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var vm = new SettingsViewModel(settings, http);

        // Locally known models and fallback hints are available immediately without fetching.
        Assert.True(vm.Providers.HasMultipleProviders);
        Assert.Equal(["v-def", "v-extra"], vm.Slots.BasicProviderModels);
        Assert.Equal("default: v-def", vm.Slots.BasicFallbackHint);
        Assert.Empty(vm.Slots.SoundProviderModels);

        // Switching Standard tier's provider updates its model list & placeholder without altering typed model.
        vm.Slots.StandardModel = "custom-model";
        vm.Slots.StandardProviderChoice = vm.Slots.StandardProviders.First(p => p.Value == "openrouter");
        Assert.Equal("openrouter", vm.Slots.StandardProvider);
        Assert.Equal("custom-model", vm.Slots.StandardModel);
        Assert.Equal(["or-def"], vm.Slots.StandardProviderModels);
        Assert.Equal("default: or-def", vm.Slots.StandardFallbackHint);

        // Fetch catalogs, then verify a reopened dialog on the same SettingsService hydrates from session cache.
        vm.Providers.RefreshModelsCommand.Execute(null);
        for (var i = 0; i < 100 && vm.Providers.Rows[1].Models.Count == 0; i++) await Task.Delay(100);
        Assert.Equal(["or-def", "b-one", "b-two"], vm.Slots.StandardProviderModels);

        var reopened = new SettingsViewModel(settings, http);
        Assert.Equal(["a-one", "a-two"], reopened.Providers.Rows[0].Models);
        Assert.Equal(["b-one", "b-two"], reopened.Providers.Rows[1].Models);
        Assert.True(reopened.Providers.HasLoadedAnyCatalog);
        Assert.False(reopened.IsDirty);
    }

    [AvaloniaFact]
    public void SoundVoiceUpdatesWhenSoundModelChanges()
    {
        var settings = new SettingsService(new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "p1", BaseUrl = "https://p1.example/v1", Model = "c1" },
                new ProviderConfig { Name = "p2", BaseUrl = "https://p2.example/v1", Model = "c2" },
            ],
            SoundModel = "tts-a",
        });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var vm = new SettingsViewModel(settings, http);
        vm.Providers.Row("p1")!.SoundCatalog =
        [
            new ModelListing("tts-a", null, null, Voices: ["voice-a1", "voice-a2"], DefaultVoice: "voice-a1"),
            new ModelListing("tts-b", null, null, Voices: ["voice-b1", "voice-b2"], DefaultVoice: "voice-b2"),
        ];
        vm.OnCatalogsLoaded();
        Assert.Equal("voice-a1", vm.SoundVoice);

        // Switching to another published TTS model replaces the previous model's voice.
        vm.Slots.SoundModel = "tts-b";
        Assert.Equal("voice-b2", vm.SoundVoice);
        Assert.Equal(["voice-b1", "voice-b2"], vm.SoundVoices);

        // Switching to a provider without declared voices selects the first fallback voice ([0]).
        vm.Slots.SoundProvider = "p2";
        vm.Slots.SoundModel = "tts-1";
        Assert.Equal("alloy", vm.SoundVoice);
        Assert.Contains("alloy", vm.SoundVoices);

        // Switching TTS models always selects the new model's default/[0] voice.
        vm.SoundVoice = "nova";
        vm.Slots.SoundModel = "tts-1-hd";
        Assert.Equal("alloy", vm.SoundVoice);

        // Reopening Settings with a saved model/voice and switching models selects the new model's default or [0].
        var saved = new SettingsService(new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p1", BaseUrl = "https://p1.example/v1", Model = "c1" }],
            SoundModel = "tts-a",
            SoundVoice = "voice-shared",
        });
        var vmReopened = new SettingsViewModel(saved, http);
        vmReopened.Providers.Row("p1")!.SoundCatalog =
        [
            new ModelListing("tts-a", null, null, Voices: ["voice-shared", "voice-a2"], DefaultVoice: "voice-shared"),
            new ModelListing("tts-b", null, null, Voices: ["voice-shared", "voice-b2"], DefaultVoice: "voice-b2"),
            new ModelListing("tts-no-voices", null, null, Voices: []),
        ];
        vmReopened.OnCatalogsLoaded();
        var page = new Hakata.Views.Settings.SpeechPage { DataContext = vmReopened };
        var window = new Window { Width = 700, Height = 600, Content = page };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var modelBox = page.FindControl<Hakata.Controls.ModelPicker>("SoundModelBox");
            var voiceBox = page.FindControl<Hakata.Controls.ModelPicker>("SoundVoiceBox");
            Assert.NotNull(modelBox);
            Assert.NotNull(voiceBox);
            Assert.Equal("voice-shared", voiceBox.Text);

            // Open voice dropdown on tts-a, select a voice from the ListBox, then switch to tts-b and check realized ListBoxItems.
            voiceBox.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(voiceBox)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault();
            var voiceList = popup?.Child is null ? null : Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child)
                .OfType<ListBox>().FirstOrDefault();
            Assert.NotNull(voiceList);
            Assert.Equal(["voice-shared", "voice-a2"], voiceList.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList());
            voiceList.SelectedIndex = 1;
            voiceList.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = voiceList,
            });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(voiceBox.IsDropDownOpen);

            modelBox.Text = "tts-b";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("voice-b2", vmReopened.SoundVoice);
            Assert.Equal("voice-b2", voiceBox.Text);
            voiceBox.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(["voice-shared", "voice-b2"], voiceList.ItemsSource?.Cast<object?>().Select(x => x?.ToString()).ToList());
            var realizedVoices = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(voiceList)
                .OfType<ListBoxItem>()
                .Select(i => i.Content?.ToString() ?? (i.DataContext?.ToString() ?? ""))
                .ToList();
            Assert.Equal(["voice-shared", "voice-b2"], realizedVoices);
            voiceBox.IsDropDownOpen = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // A catalog model with no declared voices must not show phantom OpenAI fallback voices.
            modelBox.Text = "tts-no-voices";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(vmReopened.SoundVoices);
            Assert.Equal("", vmReopened.SoundVoice);
            Assert.Equal("", voiceBox.Text);

            // An unlisted non-OpenAI model on a catalog-backed provider must not show phantom OpenAI voices either.
            modelBox.Text = "custom-unlisted-tts";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(vmReopened.SoundVoices);
            Assert.Equal("", vmReopened.SoundVoice);

            // Clearing the model field on a catalog-backed provider must not invent OpenAI fallback voices.
            modelBox.Text = "";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(vmReopened.SoundVoices);
            Assert.Equal("", vmReopened.SoundVoice);

            // Switching from a larger voice list (p2 with no catalog -> 11 fallback voices) to a smaller one (2) must leave no leftover items.
            vmReopened.Providers.Row("p1")!.SoundCatalog =
            [
                new ModelListing("tts-large", null, null, Voices: ["v1", "v2", "v3", "v4", "v5", "v6", "v7", "v8", "v9", "v10", "v11"], DefaultVoice: "v1"),
                new ModelListing("tts-b", null, null, Voices: ["voice-shared", "voice-b2"], DefaultVoice: "voice-b2"),
            ];
            vmReopened.OnCatalogsLoaded();
            modelBox.Text = "tts-large";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            voiceBox.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            voiceBox.IsDropDownOpen = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            modelBox.Text = "tts-b";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            voiceBox.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var shrunkVoices = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(voiceList)
                .OfType<ListBoxItem>()
                .Select(i => i.Content?.ToString() ?? (i.DataContext?.ToString() ?? ""))
                .ToList();
            Assert.Equal(["voice-shared", "voice-b2"], shrunkVoices);
            voiceBox.IsDropDownOpen = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Removing the default provider refreshes SoundVoices for the new first provider.
            vm.Slots.SoundProvider = "";
            vm.Slots.SoundModel = "tts-a";
            Assert.Equal(["voice-a1", "voice-a2"], vm.SoundVoices);
            vm.Providers.RemoveProvider(vm.Providers.Rows[0]);
            Assert.Contains("alloy", vm.SoundVoices);
            Assert.Equal("", vm.SoundVoice);

            // A DefaultVoice outside the model's declared Voices list must be ignored in favor of Voices[0].
            vmReopened.Providers.Row("p1")!.SoundCatalog =
            [
                new ModelListing("tts-bad-default", null, null, Voices: ["real-0", "real-1"], DefaultVoice: "ghost-voice"),
            ];
            modelBox.Text = "tts-bad-default";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(["real-0", "real-1"], vmReopened.SoundVoices);
            Assert.Equal("real-0", vmReopened.SoundVoice);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DropDownWidthStaysStableOnScroll()
    {
        var models = Enumerable.Range(0, 40)
            .Select(i => i == 25
                ? "vendor/wwwwwwwwwwwwwwwwwwwwwwwwwwww"
                : i == 15
                    ? "vendor/iiiiiiiiiiiiiiiiiiiiiiiiiiiiii"
                    : $"m-{i:D2}")
            .ToList();
        var picker = new Hakata.Controls.ModelPicker
        {
            Width = 240,
            ItemsSource = models,
        };
        var window = new Window { Width = 700, Height = 600, Content = new StackPanel { Children = { picker } } };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            picker.OpenAll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var popup = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(picker)
                .OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault()!;
            var list = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(popup.Child!)
                .OfType<ListBox>().FirstOrDefault()!;
            var w0 = list.Bounds.Width;
            var pw0 = popup.Child!.Bounds.Width;

            var rows = list.ItemsSource!.Cast<object>().ToList();
            list.ScrollIntoView(rows[15]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var w15 = list.Bounds.Width;
            var pw15 = popup.Child!.Bounds.Width;

            list.ScrollIntoView(rows[25]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var w25 = list.Bounds.Width;
            var pw25 = popup.Child!.Bounds.Width;

            list.ScrollIntoView(rows[39]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var w39 = list.Bounds.Width;
            var pw39 = popup.Child!.Bounds.Width;

            Assert.True(w0 > 240 && Math.Abs(w0 - w25) < 0.5 && Math.Abs(pw0 - pw25) < 0.5 &&
                        Math.Abs(w0 - w15) < 0.5 && Math.Abs(w0 - w39) < 0.5,
                $"list widths: w0={w0}, w15={w15}, w25={w25}, w39={w39}; popup widths: pw0={pw0}, pw15={pw15}, pw25={pw25}, pw39={pw39}");
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task RequestAndNetworkSettings()
    {
        await WithTempHome(async _ =>
        {
            var defaults = new AppSettings();
            Assert.Equal(AppSettings.DefaultTemperature, defaults.Temperature);
            Assert.Equal(0, defaults.MaxTokens);
            Assert.Equal("", defaults.ProxyUrl);
            Assert.Empty(defaults.CustomHeaders);

            var raw = new AppSettings
            {
                Temperature = 5.0,
                MaxTokens = -10,
                ProxyUrl = "  http://127.0.0.1:8080  ",
                CustomHeaders =
                [
                    new CustomHeader { Name = "  X-Title  ", Value = "Hakata" },
                    new CustomHeader { Name = "   ", Value = "ignored" },
                ],
            };
            SettingsService.Normalize(raw);
            Assert.Equal(2.0, raw.Temperature);
            Assert.Equal(0, raw.MaxTokens);
            Assert.Equal("http://127.0.0.1:8080", raw.ProxyUrl);
            Assert.Single(raw.CustomHeaders);
            Assert.Equal("X-Title", raw.CustomHeaders[0].Name);
            Assert.Equal("Hakata", raw.CustomHeaders[0].Value);

            raw.Temperature = double.NaN;
            SettingsService.Normalize(raw);
            Assert.Equal(AppSettings.DefaultTemperature, raw.Temperature);

            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.com/v1", Model = "m1" }],
                Temperature = 0.7,
                MaxTokens = 1024,
                ProxyUrl = "http://127.0.0.1:8080",
                CustomHeaders = [new CustomHeader { Name = "HTTP-Referer", Value = "https://hakata.app" }],
            };
            var service = new SettingsService(settings);
            var vm = new SettingsViewModel(service);
            Assert.False(vm.IsDirty);
            Assert.Equal(0.7m, vm.Temperature);
            Assert.True(vm.LimitMaxTokens);
            Assert.Equal(1024m, vm.MaxTokens);
            Assert.True(vm.ModelsAdvancedExpanded);
            Assert.True(vm.NetworkAdvancedExpanded);
            Assert.Equal("http://127.0.0.1:8080", vm.ProxyUrl);
            Assert.Single(vm.CustomHeaders);

            vm.Temperature = 1.1m;
            Assert.True(vm.IsDirty);
            Assert.True(vm.ShowHighCreativityWarning);
            Assert.False(vm.IsBalancedFidelity);
            vm.SelectExactFidelityCommand.Execute(null);
            Assert.Equal(0.0m, vm.Temperature);
            Assert.True(vm.IsExactFidelity);
            Assert.False(vm.ShowHighCreativityWarning);
            vm.ResetTemperatureCommand.Execute(null);
            Assert.Equal(0.2m, vm.Temperature);
            Assert.True(vm.IsBalancedFidelity);

            Assert.False(vm.ShowEffortOverridesFidelity);
            vm.Slots.ReasoningEffort = "medium";
            Assert.True(vm.ShowEffortOverridesFidelity);
            vm.Slots.ReasoningEffort = "";

            vm.LimitMaxTokens = false;
            vm.SaveCommand.Execute(null);
            Assert.Equal(0, SettingsService.Load().MaxTokens);
            vm.MaxTokens = 0;
            vm.LimitMaxTokens = true;
            Assert.Equal(4096m, vm.MaxTokens);

            vm.ProxyUrl = "ftp://bad-proxy";
            vm.SaveCommand.Execute(null);
            Assert.Contains("proxy", vm.Error, StringComparison.OrdinalIgnoreCase);

            vm.ProxyUrl = "socks5://127.0.0.1:1080";
            vm.AddCustomHeaderCommand.Execute(null);
            vm.CustomHeaders[1].Value = "missing-name";
            vm.SaveCommand.Execute(null);
            Assert.Contains("header", vm.Error, StringComparison.OrdinalIgnoreCase);

            vm.CustomHeaders[1].Name = "Host";
            vm.SaveCommand.Execute(null);
            Assert.Contains("Invalid custom header", vm.Error, StringComparison.OrdinalIgnoreCase);

            vm.CustomHeaders[1].Name = "X-Custom";
            vm.CustomHeaders[1].Value = "abc";
            vm.Temperature = 0.9m;
            vm.MaxTokens = 2048m;
            vm.SaveCommand.Execute(null);
            Assert.False(vm.IsDirty);

            var loaded = SettingsService.Load();
            Assert.Equal(0.9, loaded.Temperature);
            Assert.Equal(2048, loaded.MaxTokens);
            Assert.Equal("socks5://127.0.0.1:1080", loaded.ProxyUrl);
            Assert.Equal(2, loaded.CustomHeaders.Count);
            Assert.Equal("X-Custom", loaded.CustomHeaders[1].Name);
            Assert.Equal("abc", loaded.CustomHeaders[1].Value);
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task FidelityButtonsAndPresetSelectionSaveAndDefaultModelStatusAndConcurrentCatalogCache()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Fidelity button re-click republishes Is*Fidelity even when Temperature didn't change.
            var settings = new AppSettings
            {
                Temperature = 0.2,
                Options = new TranslationOptions
                {
                    Presets =
                    [
                        new TranslationPreset { Name = "First" },
                        new TranslationPreset { Name = "Second" },
                    ],
                },
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", Model = "m1" }],
            };
            var settingsService = new SettingsService(settings);
            var saveCount = 0;
            settingsService.Saved += () => saveCount++;
            using var vm = new SettingsViewModel(settingsService, new HttpClient());

            var propChanges = new List<string?>();
            vm.PropertyChanged += (_, e) => propChanges.Add(e.PropertyName);
            vm.SelectBalancedFidelityCommand.Execute(null);
            Assert.Contains(nameof(SettingsViewModel.IsBalancedFidelity), propChanges);

            // 2. Selecting a preset row in Settings does not save, while MoveDown does.
            saveCount = 0;
            vm.Presets.SelectedPreset = vm.Presets.Items[0];
            Assert.Equal(0, saveCount);
            vm.Presets.MoveDownCommand.Execute(null);
            Assert.Equal(1, saveCount);

            // 3. Editing a provider's default model does not append duplicate pricing notes to ModelStatus.
            vm.Providers.ModelStatus = "Ready.";
            vm.Providers.Rows[0].ChatCatalog =
            [
                new ModelListing("m1", 1.0, 2.0, null),
                new ModelListing("m2", 3.0, 4.0, null),
            ];
            vm.Providers.Rows[0].Model = "m2";
            vm.Providers.Rows[0].Model = "m1";
            Assert.Equal("Ready.", vm.Providers.ModelStatus);

            // 4. Concurrent ModelCatalogCache.Set calls serialize disk writes and preserve all entries.
            var cache = new ModelCatalogCache(dir, () => false);
            var now = DateTimeOffset.UtcNow;
            var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
                cache.Set($"https://p{i}.example.com/v1", "k",
                    new CachedCatalogs([new ModelListing($"m{i}", null, null, null)], [], [], now))));
            await Task.WhenAll(tasks);

            var reloaded = new ModelCatalogCache(dir, () => false);
            for (var i = 0; i < 8; i++)
                Assert.NotNull(reloaded.Get($"https://p{i}.example.com/v1", "k"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ActiveOptionsCountAndResetOptionsState()
    {
        WithTempHome(_ =>
        {
            var settings = new AppSettings();
            var preset = new TranslationPreset
            {
                Name = "Legal",
                Context = "Contract terms",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
                SpeakerGender = Gender.Female,
                AddresseeGender = Gender.Male,
            };
            settings.Options.Presets.Add(preset);

            var dir = Path.Combine(Path.GetTempPath(), "hakata-opts-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(dir);
            try
            {
                var history = new History(dir);
                var service = new SettingsService(settings);
                var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
                using var vm = new TranslateViewModel(service, history,
                    new TranslationCoordinator(provider, settings, history), provider,
                    new FakeRecorder(), new FakePlayer());

                Assert.Equal(0, vm.ActiveOptionsCount);
                Assert.False(vm.HasActiveOptions);
                Assert.False(vm.ShowActiveOptionsBadge);
                Assert.False(vm.CanResetOptions);
                Assert.False(vm.ResetOptionsCommand.CanExecute(null));
                Assert.True(vm.Chrome.IsSpeakerUnspecified);
                Assert.True(vm.Chrome.IsAddresseeUnspecified);

                // Select preset: all 6 dimensions become active (5 non-default options + non-empty context).
                vm.Presets.SelectedPreset = preset;
                Assert.Equal(6, vm.ActiveOptionsCount);
                Assert.True(vm.HasActiveOptions);
                Assert.True(vm.ShowActiveOptionsBadge);
                Assert.Equal("6", vm.ActiveOptionsBadgeText);
                Assert.True(vm.CanResetOptions);
                Assert.False(vm.Chrome.IsSpeakerUnspecified);
                Assert.False(vm.Chrome.IsAddresseeUnspecified);
                Assert.Contains("Formality: Formal", vm.OptionsSummaryTip);
                Assert.Contains("Context set", vm.OptionsSummaryTip);

                // Opening panel hides collapsed badge; closing brings it back.
                vm.Chrome.OptionsVisible = true;
                Assert.False(vm.ShowActiveOptionsBadge);
                vm.Chrome.OptionsVisible = false;
                Assert.True(vm.ShowActiveOptionsBadge);

                // Resetting clears active preset & plain options without mutating the saved preset object.
                vm.ResetOptionsCommand.Execute(null);
                Assert.Null(vm.Presets.SelectedPreset);
                Assert.Equal("", settings.Options.Preset);
                Assert.Equal("", vm.Presets.Context);
                Assert.Equal(0, vm.ActiveOptionsCount);
                Assert.False(vm.HasActiveOptions);
                Assert.False(vm.CanResetOptions);
                Assert.False(vm.Presets.IsModified);
                Assert.True(vm.Chrome.IsSpeakerUnspecified);
                Assert.True(vm.Chrome.IsAddresseeUnspecified);
                Assert.Equal("Contract terms", preset.Context);
                Assert.Equal(Formality.Formal, preset.Formality);

                // A selected preset with all-default options and empty context still enables Reset.
                var emptyPreset = new TranslationPreset { Name = "Plain" };
                settings.Options.Presets.Add(emptyPreset);
                vm.Presets.Items.Add(emptyPreset);
                vm.Presets.SelectedPreset = emptyPreset;
                Assert.Equal(0, vm.ActiveOptionsCount);
                Assert.False(vm.HasActiveOptions);
                Assert.True(vm.CanResetOptions);
                vm.ResetOptionsCommand.Execute(null);
                Assert.Null(vm.Presets.SelectedPreset);
                Assert.False(vm.CanResetOptions);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    [AvaloniaFact]
    public void ProviderPricingDirtyTrackingCatalogLoadAndHintsWorkCleanly()
    {
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig
                {
                    Name = "OpenAI",
                    BaseUrl = "https://api.openai.com/v1/",
                    ApiKey = "sk-test",
                    Model = "gpt-4o",
                },
            ],
        };
        var service = new SettingsService(settings);
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(service, http);
        var row = vm.Providers.Rows[0];

        // Trailing slash still resolves preset PricingUrl.
        Assert.Equal("https://platform.openai.com/docs/pricing", row.PricingUrl);
        Assert.True(row.HasPricingUrl);

        // Editing price on model A and switching default model back to B keeps Settings dirty.
        row.Model = "gpt-4o-mini";
        row.InputPrice = 0.15m;
        row.OutputPrice = 0.60m;
        Assert.True(vm.IsDirty);
        row.Model = "gpt-4o";
        Assert.True(vm.IsDirty, "dirty state must track prices edited on other models too");

        // Reverting that manual price back to 0 clears IsDirty and removes the empty override.
        row.Model = "gpt-4o-mini";
        row.InputPrice = 0m;
        row.OutputPrice = 0m;
        row.Model = "gpt-4o";
        Assert.False(vm.IsDirty);
        Assert.Empty(row.ToConfig().ModelPrices);

        // Loading a catalog with published prices while Settings is already dirty must not pin IsDirty=true once user reverts.
        vm.QuickTranslatePinByDefault = true;
        Assert.True(vm.IsDirty);
        row.ChatCatalog = [new ModelListing("gpt-4o", 2.5, 10.0), new ModelListing("custom-free", null, null)];
        row.RefreshPriceHint();
        vm.OnCatalogsLoaded();
        Assert.Equal(2.5m, row.InputPrice);
        Assert.Equal(10.0m, row.OutputPrice);

        // No-op writeback of the displayed published price must not freeze it as a manual override.
        row.InputPrice = 2.5m;
        row.OutputPrice = 10.0m;
        Assert.Empty(row.ToConfig().ModelPrices);

        // Reverting the user's only edit clears IsDirty cleanly even though catalog prices loaded in between.
        vm.QuickTranslatePinByDefault = false;
        Assert.False(vm.IsDirty);

        // Provider that publishes catalog prices must not trigger "does not publish prices" status when active model lacks a listing price.
        row.Model = "custom-free";
        vm.Providers.ModelStatus = "Loaded.";
        vm.Slots.OnCatalogsLoaded(reportStatus: true);
        Assert.Equal("Loaded.", vm.Providers.ModelStatus);

        // Provider without any published catalog prices suppresses the warning once manual prices are set.
        row.ChatCatalog = [new ModelListing("gpt-4o", null, null)];
        row.Model = "gpt-4o";
        row.InputPrice = 5.0m;
        vm.Providers.ModelStatus = "Loaded.";
        vm.Slots.OnCatalogsLoaded(reportStatus: true);
        Assert.Equal("Loaded.", vm.Providers.ModelStatus);

        // UsageViewModel.PricingUrl handles trailing slashes and PricingLinkText notifies on live language change.
        var catalog = new OpenAiCompatibleProvider(http, settings);
        using var usage = new UsageViewModel(service, catalog);
        Assert.Equal("https://platform.openai.com/docs/pricing", usage.PricingUrl);
        var notified = new List<string>();
        usage.PropertyChanged += (_, e) => { if (e.PropertyName is not null) notified.Add(e.PropertyName); };
        var prevLang = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply(prevLang == "ru" ? "en" : "ru");
            Assert.Contains(nameof(UsageViewModel.PricingLinkText), notified);
        }
        finally
        {
            Loc.Instance.Apply(prevLang);
        }
    }

    [Fact]
    public void ClearingAndRetypingProviderNameDoesNotHijackDefaultSlots()
    {
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
                new ProviderConfig { Name = "Provider 2", BaseUrl = "https://api.groq.com/openai/v1", Model = "llama-3" },
            ],
            BasicProvider = "",
            StandardProvider = "",
            BestProvider = "Provider 2",
            QuickTranslateProvider = "",
            SpeechProvider = "",
            SoundProvider = "",
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);

        // Select-all + Backspace -> retype on Provider 2 must NOT hijack default ("") slots, while keeping Best bound.
        var row2 = vm.Providers.Rows[1];
        row2.Name = "";
        row2.Name = "G";
        row2.Name = "Groq";

        Assert.Equal("", vm.Slots.BasicProvider);
        Assert.Equal("", vm.Slots.StandardProvider);
        Assert.Equal("Groq", vm.Slots.BestProvider);
        Assert.Equal("", vm.Slots.QuickTranslateProvider);
        Assert.Equal("", vm.Slots.SpeechProvider);
        Assert.Equal("", vm.Slots.SoundProvider);
    }

    [Fact]
    public void SwitchingSlotProviderOrModelClearsStalePublishedPricesOnSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-stale-price-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        Directory.CreateDirectory(dir);
        AppSettings.DirOverride = dir;
        try
        {
            var settings = new AppSettings
            {
                Tier = QualityTier.Standard,
                Providers =
                [
                    new ProviderConfig { Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1", Model = "openai/gpt-4o" },
                    new ProviderConfig { Name = "Ollama", BaseUrl = "http://localhost:11434/v1", Model = "llama3" },
                ],
                StandardProvider = "OpenRouter",
                StandardModel = "openai/gpt-4o",
            };
            using var service = new SettingsService(settings);
            using var http = new HttpClient();
            using var vm = new SettingsViewModel(service, http);

            vm.Providers.Row("OpenRouter")!.ChatCatalog =
            [
                new ModelListing("openai/gpt-4o", 2.5, 10.0),
            ];
            vm.OnCatalogsLoaded();
            Assert.True(vm.Slots.HasPublishedPrices);

            // Switch active tier to free local Ollama, then Save: Ollama must NOT inherit OpenRouter's published price.
            vm.Slots.StandardProvider = "Ollama";
            vm.Slots.StandardModel = "";
            Assert.False(vm.Slots.HasPublishedPrices);

            vm.SaveCommand.Execute(null);
            var ollama = settings.Providers.First(p => p.Name == "Ollama");
            Assert.Empty(ollama.ModelPrices);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReopeningSettingsPreservesCustomAndNonDefaultSoundVoices()
    {
        using var http = new HttpClient();

        // Custom voice on a provider without a TTS catalog survives opening Settings and empty catalog load.
        var customSettings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "kokoro", BaseUrl = "http://localhost:8880/v1", Model = "c1" }],
            SoundModel = "kokoro",
            SoundVoice = "af_heart",
        };
        using (var vm = new SettingsViewModel(new SettingsService(customSettings), http))
        {
            Assert.Equal("af_heart", vm.SoundVoice);
            vm.OnCatalogsLoaded();
            Assert.Equal("af_heart", vm.SoundVoice);
        }

        // Non-default catalog voice survives opening Settings before catalog arrives and stays selected once loaded.
        var catalogSettings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p1", BaseUrl = "https://p1.example/v1", Model = "c1" }],
            SoundModel = "tts-a",
            SoundVoice = "voice-a2",
        };
        using (var vm = new SettingsViewModel(new SettingsService(catalogSettings), http))
        {
            Assert.Equal("voice-a2", vm.SoundVoice);
            vm.Providers.Row("p1")!.SoundCatalog =
            [
                new ModelListing("tts-a", null, null, Voices: ["voice-a1", "voice-a2"], DefaultVoice: "voice-a1"),
            ];
            vm.OnCatalogsLoaded();
            Assert.Equal("voice-a2", vm.SoundVoice);
        }
    }

    [Fact]
    public void PresetsDeleteAndMoveKeepQuickPresetChoicesInSync()
    {
        var p1 = new TranslationPreset { Id = "p1", Name = "First" };
        var p2 = new TranslationPreset { Id = "p2", Name = "Second" };
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
            Options = new TranslationOptions { Presets = [p1, p2] },
            QuickTranslatePresetId = "p2",
        };
        using var service = new SettingsService(settings);
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(service, http);

        // Move p2 up: QuickPresetChoices must reflect the new order immediately (p2 before p1).
        vm.Presets.SelectedPreset = p2;
        vm.Presets.MoveUpCommand.Execute(null);
        Assert.Equal(["p2", "p1"], vm.QuickPresetChoices.Where(c => c.Id is "p1" or "p2").Select(c => c.Id).ToList());

        // Delete p2 (double-click arm + confirm): QuickPresetChoices drops p2 immediately and falls back to Default.
        vm.Presets.DeletePresetCommand.Execute(null);
        vm.Presets.DeletePresetCommand.Execute(null);
        Assert.Equal(["p1"], vm.QuickPresetChoices.Where(c => c.Id is "p1" or "p2").Select(c => c.Id).ToList());
        Assert.Equal("", vm.SelectedQuickPreset.Id);
    }

    [AvaloniaFact]
    public void QuickTranslateFollowingTierAllowsSaveWithoutProviderDefaultModel()
    {
        using var http = new HttpClient();
        var svc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://p.example/v1", Model = "" }],
            BasicModel = "m-basic",
            StandardModel = "m-standard",
            BestModel = "m-best",
            QuickTranslateProvider = "",
            QuickTranslateModel = "",
        });
        using var vm = new SettingsViewModel(svc, http);
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        vm.SaveCommand.Execute(null);

        Assert.Equal("", vm.Error);
        Assert.True(closed);
    }

    [AvaloniaFact]
    public void DeleteProviderClearsBoundSlotsAndMissingProviderStaysVisible()
    {
        using var http = new HttpClient();
        var svc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini" },
                new ProviderConfig { Name = "DeepSeek", BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat" },
            ],
            BestProvider = "DeepSeek",
            BestModel = "deepseek-reasoner",
            BestEffort = "high",
        });
        using var vm = new SettingsViewModel(svc, http);

        // Removing DeepSeek resets Best cleanly so deepseek-reasoner does not leak onto OpenAI and Save succeeds.
        vm.Providers.RemoveProvider(vm.Providers.Rows[1]);
        Assert.Equal("", vm.Slots.BestProvider);
        Assert.Equal("", vm.Slots.BestModel);
        Assert.Equal("", vm.Slots.BestEffort);

        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;
        vm.SaveCommand.Execute(null);
        Assert.Equal("", vm.Error);
        Assert.True(closed);

        // A pre-existing dangling provider from disk stays visible even with only 1 provider configured,
        // and its fallback hint reports the missing provider instead of Provider 1's default model.
        var danglingSvc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini" }],
            BestProvider = "GhostProvider",
            BestModel = "",
        });
        using var danglingVm = new SettingsViewModel(danglingSvc, http);
        Assert.False(danglingVm.Providers.HasMultipleProviders);
        Assert.True(danglingVm.Slots.ShowBestProvider);
        Assert.True(danglingVm.Slots.ShowModelsProviderHeader);
        Assert.Contains("GhostProvider", danglingVm.Slots.BestFallbackHint);
        Assert.DoesNotContain("gpt-5-mini", danglingVm.Slots.BestFallbackHint);
    }

    [AvaloniaFact]
    public void QuickTranslateSlotFollowsFallbackTierProviderWhenUnset()
    {
        using var http = new HttpClient();
        var svc = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-5-mini" },
                new ProviderConfig { Name = "Anthropic", BaseUrl = "https://api.anthropic.com/v1", Model = "claude-sonnet" },
            ],
            BasicProvider = "OpenAI",
            StandardProvider = "Anthropic",
            QuickTranslateTier = QualityTier.Standard,
            QuickTranslateProvider = "",
            QuickTranslateModel = "",
        });
        using var vm = new SettingsViewModel(svc, http);
        vm.Providers.Row("OpenAI")!.Models.ReplaceAll(["gpt-5-mini"]);
        vm.Providers.Row("OpenAI")!.ChatCatalog = [new ModelListing("gpt-5-mini", null, null, ["low"])];
        vm.Providers.Row("Anthropic")!.Models.ReplaceAll(["claude-sonnet", "claude-haiku"]);
        vm.Providers.Row("Anthropic")!.ChatCatalog = [new ModelListing("claude-sonnet", null, null, ["minimal", "high"]), new ModelListing("claude-haiku", null, null, ["low"])];
        vm.Slots.OnCatalogsLoaded(reportStatus: false);

        // QuickTranslateProvider == "" inherits Standard tier's provider (Anthropic), not Providers[0] (OpenAI).
        Assert.Contains("Anthropic", vm.Slots.QuickTranslateProviders[0].Label);
        Assert.Contains("claude-haiku", vm.Slots.QuickTranslateProviderModels);
        Assert.DoesNotContain("gpt-5-mini", vm.Slots.QuickTranslateProviderModels);
        Assert.Equal(["", "minimal", "high"], vm.Slots.QuickTranslateEfforts.Select(e => e.Value).ToList());

        // Picking a model without an explicit provider routes tooltip to Anthropic (matching QuickTranslateRoute).
        vm.Slots.QuickTranslateModel = "claude-haiku";
        Assert.Contains("Anthropic", vm.Slots.QuickTranslateRouteTip);
        Assert.Contains("claude-haiku", vm.Slots.QuickTranslateRouteTip);

        // Switching QuickTranslateTier to Basic (OpenAI) refreshes provider label, models, tooltip, and efforts.
        vm.Slots.QuickTranslateModel = "";
        vm.SelectedQuickTier = SettingsViewModel.QuickTierChoices.First(t => t.Value == QualityTier.Basic);
        Assert.Contains("OpenAI", vm.Slots.QuickTranslateProviders[0].Label);
        Assert.Contains("gpt-5-mini", vm.Slots.QuickTranslateProviderModels);
        Assert.DoesNotContain("claude-haiku", vm.Slots.QuickTranslateProviderModels);
        Assert.Equal(["", "low"], vm.Slots.QuickTranslateEfforts.Select(e => e.Value).ToList());

        // Changing Basic's provider directly also updates QuickTranslate while it follows Basic.
        vm.Slots.BasicProvider = "Anthropic";
        Assert.Contains("Anthropic", vm.Slots.QuickTranslateProviders[0].Label);
        Assert.Contains("claude-haiku", vm.Slots.QuickTranslateProviderModels);
    }

    [Fact]
    public void ValidateDetailedRejectsMissingSpeechOrSoundProviderWhilePreservingModelsTabDrop()
    {
        IReadOnlyList<ProviderConfig> providers =
        [
            new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
        ];

        var missingSpeech = SettingsValidator.ValidateDetailed(
            providers,
            [(Loc.T("Tier_Standard"), "OpenAI", "gpt-4o", ProviderErrors.ModelsTab)],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: [],
            speechProvider: "DeletedStt");
        Assert.NotNull(missingSpeech);
        Assert.Equal(ProviderErrors.SpeechTab, missingSpeech!.TabIndex);
        Assert.Contains("DeletedStt", missingSpeech.Message);

        var missingSound = SettingsValidator.ValidateDetailed(
            providers,
            [(Loc.T("Tier_Standard"), "OpenAI", "gpt-4o", ProviderErrors.ModelsTab)],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: [],
            speechProvider: "OpenAI",
            soundProvider: "DeletedTts");
        Assert.NotNull(missingSound);
        Assert.Equal(ProviderErrors.SpeechTab, missingSound!.TabIndex);
        Assert.Contains("DeletedTts", missingSound.Message);

        // Stale provider on ModelsTab still drops cleanly when speech/sound providers are valid.
        var modelsDropOk = SettingsValidator.ValidateDetailed(
            providers,
            [(Loc.T("Tier_Standard"), "RemovedProvider", "gpt-4o-mini", ProviderErrors.ModelsTab)],
            speechUrl: "",
            soundUrl: "",
            proxyUrl: "",
            customHeaders: [],
            speechProvider: "OpenAI",
            soundProvider: "");
        Assert.Null(modelsDropOk);
    }

    [Fact]
    public void SettingsNormalizerAndViewModelSaveClampCacheEntriesSanitizePricesAndStripSpeechUrlQuery() => WithTempHome(_ =>
    {
        // 1. SettingsNormalizer bounds SoundCacheEntries, sanitizes speech prices, and strips query/fragment from URLs.
        var low = new AppSettings
        {
            SoundCacheEntries = -12,
            SpeechPricePerMinute = -3.5,
            SoundPricePerMChars = double.NaN,
            SpeechUrl = "  https://stt.example.com/v1/audio/transcriptions?api_key=abc#frag  ",
            SoundUrl = "  https://tts.example.com/v1/audio/speech?token=xyz#sec  ",
        };
        SettingsNormalizer.Normalize(low);
        Assert.Equal(0, low.SoundCacheEntries);
        Assert.Equal(0d, low.SpeechPricePerMinute);
        Assert.Equal(0d, low.SoundPricePerMChars);
        Assert.Equal("https://stt.example.com/v1/audio/transcriptions", low.SpeechUrl);
        Assert.Equal("https://tts.example.com/v1/audio/speech", low.SoundUrl);

        var high = new AppSettings
        {
            SoundCacheEntries = 999,
            SpeechPricePerMinute = 5_000_000_000d,
            SoundPricePerMChars = double.PositiveInfinity,
        };
        SettingsNormalizer.Normalize(high);
        Assert.Equal(AppSettings.MaxSoundCacheEntries, high.SoundCacheEntries);
        Assert.Equal(1_000_000_000d, high.SpeechPricePerMinute);
        Assert.Equal(0d, high.SoundPricePerMChars);

        // 2. SettingsViewModel.Save clamps SoundCacheEntries, sanitizes prices, and strips query/fragment from SpeechUrl/SoundUrl.
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" }],
        };
        var svc = new SettingsService(settings);
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(svc, http);

        vm.SoundCacheEntries = 450m;
        vm.SpeechPricePerMinute = -5m;
        vm.SoundPricePerMChars = 2_000_000_000m;
        vm.SpeechUrl = "https://stt.example.com/audio/transcriptions?token=leak#top";
        vm.SoundUrl = "https://tts.example.com/audio/speech?key=leak#bot";
        vm.SaveCommand.Execute(null);

        Assert.Equal("", vm.Error);
        Assert.Equal(AppSettings.MaxSoundCacheEntries, settings.SoundCacheEntries);
        Assert.Equal(0d, settings.SpeechPricePerMinute);
        Assert.Equal(1_000_000_000d, settings.SoundPricePerMChars);
        Assert.Equal("https://stt.example.com/audio/transcriptions", settings.SpeechUrl);
        Assert.Equal("https://tts.example.com/audio/speech", settings.SoundUrl);

        vm.SoundCacheEntries = -10m;
        vm.SaveCommand.Execute(null);
        Assert.Equal(0, settings.SoundCacheEntries);
    });

    [Fact]
    public void SwitchingSoundProviderFromDefaultToFirstProviderPreservesSoundVoice()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o" },
                new ProviderConfig { Name = "Other", BaseUrl = "https://other.example.com/v1", Model = "m2" },
            ],
            SoundProvider = "",
            SoundModel = "tts-a",
            SoundVoice = "custom-voice",
        };
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), http);
        vm.Providers.Row("OpenAI")!.SoundCatalog =
        [
            new ModelListing("tts-a", null, null, Voices: ["default-voice", "custom-voice"], DefaultVoice: "default-voice"),
        ];
        vm.OnCatalogsLoaded();
        Assert.Equal("custom-voice", vm.SoundVoice);

        // Switching from "" (implicit Providers[0]) to explicit "OpenAI" targets the same provider row and preserves SoundVoice.
        vm.Slots.SoundProvider = "OpenAI";
        Assert.Equal("custom-voice", vm.SoundVoice);
    }

    [AvaloniaFact]
    public async Task TestSingleRowPreservesGlobalModelStatusAndSuppressesPriceStatus()
    {
        using var http = new HttpClient(new StubMessageHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = req.RequestUri?.Host == "openrouter.example"
                ? "{\"data\":[{\"id\":\"or-chat\",\"pricing\":{\"prompt\":\"0.000002\",\"completion\":\"0.000008\"}}]}"
                : "{\"data\":[{\"id\":\"gpt-4o\"}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }));
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Tier = QualityTier.Basic,
            Providers =
            [
                new ProviderConfig { Name = "OpenRouter", BaseUrl = "https://openrouter.example/v1", ApiKey = "k1", Model = "or-chat" },
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", ApiKey = "k2", Model = "gpt-4o" },
            ],
        };
        using var vm = new SettingsViewModel(new SettingsService(settings), http);

        // 1. Per-row test on a priced catalog updates row status and stashes prices without wiping or appending to global ModelStatus.
        vm.Providers.ModelStatus = "Previous global error";
        vm.Providers.ModelStatusIsError = true;
        var pricedRow = vm.Providers.Rows[0];
        vm.Providers.TestSingleRow(pricedRow);
        for (var i = 0; i < 100 && (pricedRow.IsTesting || pricedRow.Models.Count == 0); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(pricedRow.IsTesting);
        Assert.True(pricedRow.RowStatusOk);
        Assert.Equal(Loc.T("SettingsVM_Providers_ConnectedCount", 1), pricedRow.RowStatus);
        Assert.Equal("Previous global error", vm.Providers.ModelStatus);
        Assert.True(vm.Providers.ModelStatusIsError);
        Assert.True(vm.Slots.HasPublishedPrices);
        Assert.Equal(2d, vm.Slots.PublishedInput);
        Assert.Equal(8d, vm.Slots.PublishedOutput);

        // 2. Per-row test on an unpriced cloud catalog does not leak unpublished-price hints onto global ModelStatus.
        vm.Slots.BasicProvider = "OpenAI";
        vm.Providers.ModelStatus = "Global status intact";
        vm.Providers.ModelStatusIsError = false;
        var unpricedRow = vm.Providers.Rows[1];
        vm.Providers.TestSingleRow(unpricedRow);
        for (var i = 0; i < 100 && (unpricedRow.IsTesting || unpricedRow.Models.Count == 0); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.False(unpricedRow.IsTesting);
        Assert.True(unpricedRow.RowStatusOk);
        Assert.Equal(Loc.T("SettingsVM_Providers_ConnectedCount", 1), unpricedRow.RowStatus);
        Assert.Equal("Global status intact", vm.Providers.ModelStatus);
        Assert.False(vm.Providers.ModelStatusIsError);
        Assert.False(vm.Slots.HasPublishedPrices);
    }

    [AvaloniaFact]
    public void SlotRoutingAndEffortsEdgeCasesHandlePrefixProviderNamesAndDisabledReasoningEffort()
    {
        // Prefix-overlapping provider names split cleanly on "Name · Model".
        IReadOnlyList<(string Label, IReadOnlyList<string> Models)> providers =
        [
            ("OpenAI", ["gpt-4o", "shared"]),
            ("OpenAI EU", ["gpt-4o", "eu-only"]),
        ];
        Assert.Equal(("OpenAI EU", "gpt-4o"), SlotRouting.SplitSlotText("OpenAI", "OpenAI EU · gpt-4o", providers));
        Assert.Equal(("OpenAI", "shared"), SlotRouting.SplitSlotText("OpenAI", "shared", providers));
        Assert.Equal(("OpenAI EU", "custom-model"), SlotRouting.SplitSlotText("OpenAI EU", "custom-model", providers));
        Assert.Equal("OpenAI EU · gpt-4o", SlotRouting.FormatSlotText("OpenAI EU", "gpt-4o", holderCount: 2));
        Assert.Equal("eu-only", SlotRouting.FormatSlotText("OpenAI EU", "eu-only", holderCount: 1));

        // Unknown stored effort stays selectable when provider no longer lists it.
        var effortValues = SlotRouting.BuildEffortValues(["low", "high"], "custom-effort", ["medium"]);
        Assert.Equal(["", "low", "high", "custom-effort"], effortValues);

        // When fallback tier's model publishes Parameters without reasoning_effort, QuickTranslate offers only ProviderDefault.
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers =
            [
                new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.openai.com/v1", Model = "chat-no-effort" },
            ],
            StandardModel = "chat-no-effort",
            QuickTranslateTier = QualityTier.Standard,
            QuickTranslateProvider = "",
            QuickTranslateModel = "",
        };
        using var vm = new SettingsViewModel(new SettingsService(settings), new HttpClient());
        vm.Providers.Row("OpenAI")!.ChatCatalog =
        [
            new ModelListing("chat-no-effort", null, null, Efforts: null, Parameters: ["temperature", "max_tokens"]),
        ];
        vm.OnCatalogsLoaded();

        Assert.Equal([""], vm.Slots.StandardEfforts.Select(e => e.Value).ToList());
        Assert.Equal([""], vm.Slots.QuickTranslateEfforts.Select(e => e.Value).ToList());
    }
}
