using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

/// <summary>Experimental "Translate only changes" toggles for cloud and local models.</summary>
public partial class SelfTest
{
    static bool HasAnyMarkLine(string body) =>
        SourceOf(body).Split('\n').Any(line => IsMarkLine(line.TrimEnd('\r')));

    static string FindHakataRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "hakata.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing hakata.sln");
    }

    static Dictionary<string, string> ReadStringsResx(string path)
    {
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in doc.Root!.Elements("data"))
        {
            var name = (string?)data.Attribute("name");
            var value = data.Element("value")?.Value;
            if (!string.IsNullOrWhiteSpace(name) && value is not null)
                map[name] = value;
        }
        return map;
    }

    // ---- 1. defaults, old settings.json, persistence, helper routing ---------------------

    [Fact]
    public void TranslateOnlyChanged_DefaultsAreFalseAndOldSettingsFileLoadsBothFalse() => WithTempHome(dir =>
    {
        var fresh = new AppSettings();
        Assert.False(fresh.TranslateOnlyChangedCloud);
        Assert.False(fresh.TranslateOnlyChangedLocal);

        var cloudRoute = new ProviderRoute("cloud", "https://api.example.com/v1", "k", "m", "");
        var localRoute = new ProviderRoute("local", LocalUrl, "", "m", "");
        Assert.False(fresh.TranslateOnlyChangedFor(cloudRoute));
        Assert.False(fresh.TranslateOnlyChangedFor(localRoute));

        // Old settings.json without either toggle field
        const string oldJson = """
            {
              "Providers": [{ "Name": "OpenAI", "BaseUrl": "https://api.example.com/v1", "Model": "gpt-4o" }],
              "ChunkThreshold": 20000,
              "LocalChunkThreshold": 2500
            }
            """;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), oldJson);

        var loadedOld = SettingsService.Load();
        Assert.False(loadedOld.TranslateOnlyChangedCloud);
        Assert.False(loadedOld.TranslateOnlyChangedLocal);
        Assert.False(loadedOld.TranslateOnlyChangedFor(cloudRoute));
        Assert.False(loadedOld.TranslateOnlyChangedFor(localRoute));

        // Persist each combination independently
        foreach (var (cloud, local) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            loadedOld.TranslateOnlyChangedCloud = cloud;
            loadedOld.TranslateOnlyChangedLocal = local;
            new SettingsService(loadedOld).Save();

            var reloaded = SettingsService.Load();
            Assert.Equal(cloud, reloaded.TranslateOnlyChangedCloud);
            Assert.Equal(local, reloaded.TranslateOnlyChangedLocal);
            Assert.Equal(cloud, reloaded.TranslateOnlyChangedFor(cloudRoute));
            Assert.Equal(local, reloaded.TranslateOnlyChangedFor(localRoute));
        }
    });

    // ---- 2. SettingsViewModel roundtrip, dirty tracking, cancel ---------------------

    [Fact]
    public void TranslateOnlyChanged_SettingsViewModel_RoundtripsAndTracksDirty()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            StandardProvider = "p",
            StandardModel = "m",
        };
        using var vm = new SettingsViewModel(new SettingsService(settings));
        Assert.False(vm.TranslateOnlyChangedCloud);
        Assert.False(vm.TranslateOnlyChangedLocal);
        Assert.False(vm.IsDirty);

        vm.TranslateOnlyChangedCloud = true;
        Assert.True(vm.IsDirty);
        vm.TranslateOnlyChangedCloud = false;
        Assert.False(vm.IsDirty);

        vm.TranslateOnlyChangedLocal = true;
        Assert.True(vm.IsDirty);
        vm.CancelCommand.Execute(null);
        Assert.False(settings.TranslateOnlyChangedLocal);

        vm.TranslateOnlyChangedCloud = true;
        vm.TranslateOnlyChangedLocal = true;
        vm.SaveCommand.Execute(null);
        Assert.True(settings.TranslateOnlyChangedCloud);
        Assert.True(settings.TranslateOnlyChangedLocal);
        Assert.False(vm.IsDirty);

        using var vm2 = new SettingsViewModel(new SettingsService(settings));
        Assert.True(vm2.TranslateOnlyChangedCloud);
        Assert.True(vm2.TranslateOnlyChangedLocal);
        vm2.TranslateOnlyChangedCloud = false;
        vm2.SaveCommand.Execute(null);
        Assert.False(settings.TranslateOnlyChangedCloud);
        Assert.True(settings.TranslateOnlyChangedLocal);

        // Saving Settings on a Stable build preserves Midnight flags untouched.
        settings.TranslateOnlyChangedCloud = true;
        settings.TranslateOnlyChangedLocal = true;
        using var stableHttp = new HttpClient();
        using var stableVm = new SettingsViewModel(new SettingsService(settings), stableHttp, new AppMetadata { Version = Velopack.SemanticVersion.Parse("1.5.0") });
        Assert.False(stableVm.ShowExperimentalTab);
        stableVm.SaveCommand.Execute(null);
        Assert.True(settings.TranslateOnlyChangedCloud);
        Assert.True(settings.TranslateOnlyChangedLocal);
    }

    // ---- 3. Midnight-only Experimental tab visibility, bindings, search index, and all 7 locales ---------------------

    [AvaloniaFact]
    public void TranslateOnlyChanged_ExperimentalTab_MidnightOnlyVisibilitySearchAndLocalization() => WithTempHome(dir =>
    {
        Loc.Instance.Apply("en");
        try
        {
            // 1. DI build check mirrors AppMetadata.IsCurrentBeta and TranslationPage never holds the toggles.
            using (var services = AppServices.Create())
            {
                var settingsSvc = services.GetRequiredService<SettingsService>();
                settingsSvc.Settings.Providers.Add(new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" });
                settingsSvc.Settings.SettingsTab = AppSettings.ExperimentalTabIndex;

                var window = services.GetRequiredService<SettingsWindow>();
                window.Show();
                Pump(15);
                try
                {
                    var vm = Assert.IsType<SettingsViewModel>(window.DataContext);
                    var experimentalTab = window.FindControl<NavTabItem>("ExperimentalTab")!;
                    Assert.Equal(AppMetadata.IsCurrentBeta, vm.About.IsBeta);
                    Assert.Equal(AppMetadata.IsCurrentBeta, vm.ShowExperimentalTab);
                    Assert.Equal(AppMetadata.IsCurrentBeta, experimentalTab.IsVisible);

                    var translationPage = window.FindControl<TranslationPage>("TranslationPageView")!;
                    Assert.Null(translationPage.FindControl<SettingsRow>("TranslateOnlyChangedCloudRow"));
                    Assert.Null(translationPage.FindControl<SettingsRow>("TranslateOnlyChangedLocalRow"));
                }
                finally
                {
                    window.Close();
                }
            }

            // 1b. Stable build (1.5.0) with a provider configured: ExperimentalTab hidden, TranslationPage has no toggles, search excludes it.
            var stableMeta = new AppMetadata { Version = Velopack.SemanticVersion.Parse("1.5.0") };
            var stableSettings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                SettingsTab = AppSettings.ExperimentalTabIndex,
            };
            using (var http = new HttpClient())
            using (var history = new History(dir))
            {
                var stableService = new SettingsService(stableSettings);
                var stableVm = new SettingsViewModel(stableService, http, stableMeta);
                var window = new SettingsWindow(stableVm, history, stableService);
                window.Show();
                Pump(15);
                try
                {
                    Assert.False(stableVm.About.IsBeta);
                    Assert.False(stableVm.ShowExperimentalTab);
                    Assert.Equal(AppSettings.AboutTabIndex, stableVm.SettingsTab);

                    var tabs = window.FindControl<TabControl>("Tabs")!;
                    var experimentalTab = window.FindControl<NavTabItem>("ExperimentalTab")!;
                    Assert.False(experimentalTab.IsVisible);

                    var translationPage = window.FindControl<TranslationPage>("TranslationPageView")!;
                    Assert.Null(translationPage.FindControl<SettingsRow>("TranslateOnlyChangedCloudRow"));
                    Assert.Null(translationPage.FindControl<SettingsRow>("TranslateOnlyChangedLocalRow"));

                    var index = SettingsSearchIndex.Build(tabs);
                    var results = SettingsSearchIndex.Search(index, "Translate only changes");
                    Assert.DoesNotContain(results, e => ReferenceEquals(e.Tab, experimentalTab));
                    Assert.DoesNotContain(results, e => e.Title.Contains("Translate only changes", StringComparison.OrdinalIgnoreCase));
                }
                finally
                {
                    window.Close();
                }
            }

            // 2. Hakata Midnight build (1.6.0-beta.1) with a provider configured: ExperimentalTab visible, toggles work, search finds both.
            var midnightMeta = new AppMetadata { Version = Velopack.SemanticVersion.Parse("1.6.0-beta.1") };
            var configuredSettings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                SettingsTab = AppSettings.ExperimentalTabIndex,
            };
            using (var http = new HttpClient())
            using (var history = new History(dir))
            {
                var settingsService = new SettingsService(configuredSettings);
                var midnightVm = new SettingsViewModel(settingsService, http, midnightMeta);
                var midnightWindow = new SettingsWindow(midnightVm, history, settingsService);
                midnightWindow.Show();
                Pump(15);
                try
                {
                    Assert.True(midnightVm.About.IsBeta);
                    Assert.True(midnightVm.ShowExperimentalTab);
                    Assert.Equal(AppSettings.ExperimentalTabIndex, midnightVm.SettingsTab);

                    var tabs = midnightWindow.FindControl<TabControl>("Tabs")!;
                    var experimentalTab = midnightWindow.FindControl<NavTabItem>("ExperimentalTab")!;
                    Assert.True(experimentalTab.IsVisible);
                    tabs.SelectedItem = experimentalTab;
                    Pump(10);

                    var page = midnightWindow.FindControl<ExperimentalPage>("ExperimentalPageView")!;
                    var header = page.GetVisualDescendants().OfType<SettingsPageHeader>().Single();
                    Assert.False(string.IsNullOrWhiteSpace(header.HelpExplanation));
                    var cloudRow = page.FindControl<SettingsRow>("TranslateOnlyChangedCloudRow")!;
                    var cloudToggle = page.FindControl<ToggleSwitch>("TranslateOnlyChangedCloudToggle")!;
                    var localRow = page.FindControl<SettingsRow>("TranslateOnlyChangedLocalRow")!;
                    var localToggle = page.FindControl<ToggleSwitch>("TranslateOnlyChangedLocalToggle")!;

                    Assert.True(midnightVm.ChunkLongInput);
                    Assert.True(cloudRow.IsVisible);
                    Assert.True(localRow.IsVisible);
                    Assert.False(cloudToggle.IsChecked);
                    Assert.False(localToggle.IsChecked);

                    midnightVm.ChunkLongInput = false;
                    Pump(6);
                    Assert.True(cloudRow.IsVisible);
                    Assert.False(localRow.IsVisible);

                    midnightVm.ChunkLongInput = true;
                    Pump(6);
                    Assert.True(cloudRow.IsVisible);
                    Assert.True(localRow.IsVisible);

                    cloudToggle.IsChecked = true;
                    localToggle.IsChecked = true;
                    Pump(4);
                    Assert.True(midnightVm.TranslateOnlyChangedCloud);
                    Assert.True(midnightVm.TranslateOnlyChangedLocal);

                    var index = SettingsSearchIndex.Build(tabs);
                    var results = SettingsSearchIndex.Search(index, "Translate only changes");
                    Assert.Contains(results, e => ReferenceEquals(e.Target, cloudRow) && ReferenceEquals(e.Tab, experimentalTab));
                    Assert.Contains(results, e => ReferenceEquals(e.Target, localRow) && ReferenceEquals(e.Tab, experimentalTab));
                }
                finally
                {
                    midnightWindow.Close();
                }

                // 3. Hakata Midnight on first run (no provider): ExperimentalTab stays hidden.
                var firstRunService = new SettingsService(new AppSettings { PersistenceDisabled = true });
                var firstRunVm = new SettingsViewModel(firstRunService, http, midnightMeta);
                var firstRunWindow = new SettingsWindow(firstRunVm, history, firstRunService);
                try
                {
                    Assert.True(firstRunVm.IsFirstRun);
                    Assert.False(firstRunVm.ShowExperimentalTab);
                    Assert.False(firstRunWindow.FindControl<NavTabItem>("ExperimentalTab")!.IsVisible);
                }
                finally
                {
                    firstRunWindow.Close();
                }
            }

            // 4. All 7 locales have all 8 keys, zero em dashes, exact RU wording, and no redundant experimental prefix on toggle descriptions.
            var resDir = Path.Combine(FindHakataRepoRoot(), "src", "hakata", "Resources");
            var en = ReadStringsResx(Path.Combine(resDir, "Strings.resx"));
            Assert.Equal(
                "Unstable features under testing, available only in Hakata Midnight. Off by default, may change or be removed. Use at your own risk.",
                en["Settings_Experimental_Subtitle"]);
            var ru = ReadStringsResx(Path.Combine(resDir, "Strings.ru.resx"));
            Assert.Equal("Эксперименты", ru["Settings_Tab_Experimental"]);
            Assert.Equal("Экспериментальные функции", ru["Settings_Experimental_Title"]);
            Assert.Equal(
                "Нестабильные функции на проверке, доступные только в Hakata Midnight. По умолчанию выключены, могут измениться или исчезнуть. Используйте на свой страх и риск.",
                ru["Settings_Experimental_Subtitle"]);
            Assert.Equal("Переводить только изменённое: облачные модели", ru["Settings_Translation_OnlyChangedCloud_Title"]);
            Assert.Equal(
                "Экономит токены после правки. Если модель не справляется с таким запросом, весь текст переводится заново, и эта правка обходится дороже.",
                ru["Settings_Translation_OnlyChangedCloud_Desc"]);
            Assert.Equal("Переводить только изменённое: локальные модели", ru["Settings_Translation_OnlyChangedLocal_Title"]);
            Assert.Equal(
                "Быстрее, но остальной текст остаётся в старом переводе: могут не совпасть род героев, обращение на «ты» или «вы» и термины.",
                ru["Settings_Translation_OnlyChangedLocal_Desc"]);

            string[] keys =
            [
                "Settings_Tab_Experimental",
                "Settings_Experimental_Title",
                "Settings_Experimental_Subtitle",
                "Settings_Experimental_Help",
                "Settings_Translation_OnlyChangedCloud_Title",
                "Settings_Translation_OnlyChangedCloud_Desc",
                "Settings_Translation_OnlyChangedLocal_Title",
                "Settings_Translation_OnlyChangedLocal_Desc",
            ];
            var disallowedExperimentalPrefix = new Dictionary<string, string>
            {
                ["Strings.resx"] = "Experimental feature.",
                ["Strings.ru.resx"] = "Экспериментальная функция.",
                ["Strings.de.resx"] = "Experimentelle Funktion.",
                ["Strings.es.resx"] = "Función experimental.",
                ["Strings.fr.resx"] = "Fonctionnalité expérimentale.",
                ["Strings.ja.resx"] = "実験的機能。",
                ["Strings.zh-CN.resx"] = "实验性功能。",
            };
            foreach (var (file, prefix) in disallowedExperimentalPrefix)
            {
                var map = ReadStringsResx(Path.Combine(resDir, file));
                foreach (var key in keys)
                {
                    Assert.True(map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val), $"{file} missing {key}");
                    Assert.DoesNotContain('\u2014', val);
                    if (key.StartsWith("Settings_Translation_OnlyChanged", StringComparison.Ordinal) && key.EndsWith("_Desc", StringComparison.Ordinal))
                        Assert.DoesNotContain(prefix, val, StringComparison.OrdinalIgnoreCase);
                }
            }
            Assert.Contains("Tokens", ReadStringsResx(Path.Combine(resDir, "Strings.de.resx"))["Settings_Translation_OnlyChangedCloud_Desc"]);
            Assert.Contains("token", ReadStringsResx(Path.Combine(resDir, "Strings.zh-CN.resx"))["Settings_Translation_OnlyChangedCloud_Desc"]);
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    });

    // ---- 3b. Stable build ignores saved true flags for both cloud and local ---------------------

    [Fact]
    public async Task TranslateOnlyChanged_StableBuild_IgnoresSavedTrueFlagsForCloudAndLocal()
    {
        // Cloud unsplit and split: plain unmarked requests, no B1/R4, no edit reuse, exact restore still works
        foreach (var threshold in new[] { 20_000, 500 })
        {
            await WithCosts(
                Echo(),
                async (vm, http, _, _, coordinator) =>
                {
                    coordinator.MaxChunkChars = null;
                    var v1 = ManyParagraphs(12);
                    var v2 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");

                    await Translate(vm, v1);
                    var firstCount = http.Bodies.Count;
                    Assert.All(http.Bodies, b =>
                    {
                        Assert.False(HasAnyMarkLine(b));
                        Assert.DoesNotContain("code line", b);
                    });

                    await Translate(vm, v2);
                    Assert.Equal(firstCount, http.Bodies.Count - firstCount);
                    Assert.All(http.Bodies.Skip(firstCount), b =>
                    {
                        Assert.False(IsEditFirstRequest(b));
                        Assert.False(IsEditSecondRequest(b));
                        Assert.False(HasAnyMarkLine(b));
                    });

                    var beforeRestore = http.Bodies.Count;
                    await Translate(vm, v1);
                    Assert.Equal(beforeRestore, http.Bodies.Count);
                    Assert.Equal(Translated(v1), vm.OutputText);
                },
                s =>
                {
                    s.Transliteration = false;
                    s.ChunkThreshold = threshold;
                    s.TranslateOnlyChangedCloud = true;
                    s.TranslateOnlyChangedLocal = true;
                },
                isMidnight: false);
        }

        // Local split: all chunks retranslated after edit, no reuse, exact restore still works
        await WithCosts(
            Echo(),
            async (vm, http, _, _, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(9);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await Translate(vm, v1);
                var firstCount = http.Bodies.Count;
                Assert.True(firstCount >= 3);

                await Translate(vm, v2);
                Assert.Equal(firstCount, http.Bodies.Count - firstCount);
                Assert.All(http.Bodies, b =>
                {
                    Assert.False(HasAnyMarkLine(b));
                    Assert.False(IsEditFirstRequest(b));
                    Assert.False(IsEditSecondRequest(b));
                });

                var beforeRestore = http.Bodies.Count;
                await Translate(vm, v1);
                Assert.Equal(beforeRestore, http.Bodies.Count);
                Assert.Equal(Translated(v1), vm.OutputText);
            },
            s =>
            {
                s.Transliteration = false;
                s.Providers[0].BaseUrl = LocalUrl;
                s.ChunkThreshold = 20_000;
                s.LocalChunkThreshold = 900;
                s.TranslateOnlyChangedCloud = true;
                s.TranslateOnlyChangedLocal = true;
            },
            isMidnight: false);
    }

    [Fact]
    public Task TranslateOnlyChanged_DefaultMidnightFlag_FollowsCurrentBuildVersion() => WithCosts(
        Echo(),
        async (vm, http, _, _, coordinator) =>
        {
            Assert.Equal(new AppMetadata().IsBeta, AppMetadata.IsCurrentBeta);
            coordinator.MaxChunkChars = null;
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");

            await Translate(vm, v1);
            await Translate(vm, v2);

            if (AppMetadata.IsCurrentBeta)
            {
                Assert.True(HasAnyMarkLine(http.Bodies[0]));
                Assert.Contains(http.Bodies.Skip(1), IsEditFirstRequest);
            }
            else
            {
                Assert.False(HasAnyMarkLine(http.Bodies[0]));
                Assert.All(http.Bodies.Skip(1), b =>
                {
                    Assert.False(IsEditFirstRequest(b));
                    Assert.False(HasAnyMarkLine(b));
                });
            }
        },
        s =>
        {
            s.Transliteration = false;
            s.ChunkThreshold = 20_000;
            s.TranslateOnlyChangedCloud = true;
        },
        isMidnight: null);

    // ---- 4. cloud OFF: plain unmarked requests, no edit prompts, ignores local flag ---------------------

    [Theory]
    [InlineData(20_000)]
    [InlineData(500)]
    public Task TranslateOnlyChanged_CloudOff_SendsPlainUnmarkedRequestsAndNoEditPrompts(int threshold) => WithCosts(
        Echo(),
        async (vm, http, _, _, coordinator) =>
        {
            coordinator.MaxChunkChars = null;
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");

            await Translate(vm, v1);
            var afterFirst = http.Bodies.Count;
            Assert.True(afterFirst >= 1);
            Assert.All(http.Bodies, body =>
            {
                Assert.False(HasAnyMarkLine(body));
                Assert.DoesNotContain("code line", body);
            });
            if (threshold == 20_000)
            {
                Assert.Single(http.Bodies);
                var user = ContentOf(http.Bodies[0], "user");
                var fence = user[1..user.IndexOf('>')];
                Assert.Equal(Prompts.SourceRecord(v1, "de", fence), user);
            }

            await Translate(vm, v2);
            var secondBodies = http.Bodies.Skip(afterFirst).ToList();
            Assert.Equal(afterFirst, secondBodies.Count);
            Assert.All(secondBodies, body =>
            {
                Assert.False(IsEditFirstRequest(body));
                Assert.False(IsEditSecondRequest(body));
                Assert.False(HasAnyMarkLine(body));
                Assert.DoesNotContain("code line", body);
            });
            var sentAll = string.Join("\n", secondBodies.Select(SourceOf));
            Assert.Contains("Paragraph 1. Some words", sentAll);
            Assert.Contains("Paragraph 6. Edited words", sentAll);
            Assert.Contains("Paragraph 12. Some words", sentAll);
            Assert.Equal(Translated(v2), vm.OutputText);
        },
        s =>
        {
            s.Transliteration = false;
            s.ChunkThreshold = threshold;
            s.TranslateOnlyChangedCloud = false;
            s.TranslateOnlyChangedLocal = true;
        }, isMidnight: true);

    // ---- 5. cloud ON: marks and B1+R4 edit flow ---------------------

    [Fact]
    public Task TranslateOnlyChanged_CloudOn_MarksAndUsesEditFlow() => WithCosts(
        Echo(),
        async (vm, http, _, _, coordinator) =>
        {
            coordinator.MaxChunkChars = null;
            var v1 = ManyParagraphs(12);
            var v2 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");

            await Translate(vm, v1);
            Assert.Single(http.Bodies);
            Assert.True(HasAnyMarkLine(http.Bodies[0]));
            Assert.Contains("code line", ContentOf(http.Bodies[0], "system"));

            await Translate(vm, v2);
            Assert.Equal(3, http.Bodies.Count);
            Assert.True(IsEditFirstRequest(http.Bodies[1]));
            Assert.True(IsEditSecondRequest(http.Bodies[2]));
            var sent = MissingTextOf(http.Bodies[1]);
            Assert.Contains("Paragraph 6. Edited words", sent);
            Assert.DoesNotContain("Paragraph 1. Some words", sent);
            Assert.Equal(Translated(v2), vm.OutputText);
        },
        s =>
        {
            s.Transliteration = false;
            s.ChunkThreshold = 20_000;
            s.TranslateOnlyChangedCloud = true;
            s.TranslateOnlyChangedLocal = false;
        }, isMidnight: true);

    // ---- 6. cloud OFF: does not reuse parts from unfinished edited run ---------------------

    [Fact]
    public Task TranslateOnlyChanged_CloudOff_DoesNotReusePartsFromUnfinishedEditedRun()
    {
        var sent = 0;
        return WithCosts(
            (body, _) => Task.FromResult(++sent == 2
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : TextAnswer(Translated(SourceOf(body)))),
            async (vm, http, history, _, _) =>
            {
                await Translate(vm, LongText);
                Assert.True(vm.IsError);
                Assert.Single(history.Entries);
                var afterFirst = http.Bodies.Count;

                var v2 = LongText.Replace("Third sentence", "Another sentence");
                await Translate(vm, v2);

                Assert.False(vm.IsError);
                Assert.Equal(afterFirst + 3, http.Bodies.Count);
                Assert.All(http.Bodies, b => Assert.False(HasAnyMarkLine(b)));
                var sentAll = string.Join("\n", http.Bodies.Skip(afterFirst).Select(SourceOf));
                Assert.Contains("First sentence", sentAll);
                Assert.Contains("Second sentence", sentAll);
                Assert.Contains("Another sentence", sentAll);
                Assert.Equal(Translated(v2), vm.OutputText);
            },
            s =>
            {
                s.Transliteration = false;
                Chunked(s);
                s.TranslateOnlyChangedCloud = false;
            }, isMidnight: true);
    }

    // ---- 7. cloud OFF: resumes interrupted same text and restores earlier completed version ---------------------

    [Fact]
    public Task TranslateOnlyChanged_CloudOff_ResumesInterruptedSameTextAndRestoresEarlierVersion()
    {
        // Sub-case A: split cloud text OFF, fail on chunk 2 -> retry same text reuses chunk 0; stop + restart also resumes
        var sent = 0;
        var runA = WithRestarts(
            async (body, ct) =>
            {
                var n = ++sent;
                if (n == 2) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (n == 5) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer(Translated(SourceOf(body)));
            },
            async (start, http, settings) =>
            {
                settings.TranslateOnlyChangedCloud = false;
                settings.TranslateOnlyChangedLocal = false;

                var first = start();
                await Translate(first.Vm, LongText);
                Assert.True(first.Vm.IsError);
                Assert.Equal(2, http.Bodies.Count);

                await Translate(first.Vm, LongText);
                Assert.False(first.Vm.IsError);
                Assert.Equal(4, http.Bodies.Count); // chunk 0 reused, chunks 1 and 2 sent
                var retrySent = string.Join("\n", http.Bodies.Skip(2).Select(SourceOf));
                Assert.DoesNotContain("First sentence", retrySent);
                Assert.Contains("Second sentence", retrySent);
                Assert.Contains("Third sentence", retrySent);
                Assert.Contains("PRECEDING CONTEXT", ContentOf(http.Bodies[2], "user"));
                Assert.All(http.Bodies, b => Assert.False(HasAnyMarkLine(b)));
                Assert.Equal(Translated(LongText), first.Vm.OutputText);

                // Sub-case A2: Stop mid-run + restart with same text resumes without resending chunk 0
                sent = 3;
                var v2 = LongText.Replace("Third sentence", "Updated sentence");
                var second = start();
                second.Vm.InputText = v2;
                var task = second.Vm.TranslateAsync();
                await UntilTrue(() => sent == 5);
                second.Vm.StopCommand.Execute(null);
                await task;

                var beforeResume = http.Bodies.Count;
                var third = start();
                await Translate(third.Vm, v2);
                Assert.Equal(beforeResume + 2, http.Bodies.Count);
                Assert.DoesNotContain("First sentence", string.Join("\n", http.Bodies.Skip(beforeResume).Select(SourceOf)));
                Assert.Equal(Translated(v2), third.Vm.OutputText);

                // Sub-case B: exact earlier completed version restore on split text with cloud OFF -> 0 requests
                var beforeRestore = http.Bodies.Count;
                await Translate(third.Vm, LongText);
                Assert.Equal(beforeRestore, http.Bodies.Count);
                Assert.Equal(Translated(LongText), third.Vm.OutputText);
            });

        // Sub-case C: unsplit cloud text > 1500 chars translated with cloud ON, then toggle OFF, return to v1 -> 0 requests
        var runC = WithCosts(
            Echo(),
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await Translate(vm, v1);
                await Translate(vm, v2);
                Assert.Equal(3, http.Bodies.Count);

                settings.TranslateOnlyChangedCloud = false;
                var beforeUndo = http.Bodies.Count;
                await Translate(vm, v1);
                Assert.Equal(beforeUndo, http.Bodies.Count);
                Assert.Equal(Translated(v1), vm.OutputText);
            },
            s =>
            {
                s.Transliteration = false;
                s.ChunkThreshold = 20_000;
                s.TranslateOnlyChangedCloud = true;
            }, isMidnight: true);

        return Task.WhenAll(runA, runC);
    }

    // ---- 8. local OFF: no edit reuse (including unfinished), ignores cloud flag ---------------------

    [Fact]
    public Task TranslateOnlyChanged_LocalOff_DoesNotReusePartsAfterEditIncludingUnfinished()
    {
        var failSecond = false;
        var calls = 0;
        return WithCosts(
            (body, _) =>
            {
                if (failSecond && ++calls == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, _, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(9); // ~1800 chars, LocalChunkThreshold=900 -> MaxChunkChars=540 -> multiple chunks
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                await Translate(vm, v1);
                var firstCount = http.Bodies.Count;
                Assert.True(firstCount >= 3);

                await Translate(vm, v2);
                var secondCount = http.Bodies.Count - firstCount;
                Assert.Equal(firstCount, secondCount);
                Assert.All(http.Bodies, b =>
                {
                    Assert.False(HasAnyMarkLine(b));
                    Assert.False(IsEditFirstRequest(b));
                    Assert.False(IsEditSecondRequest(b));
                });
                Assert.Equal(Translated(v2), vm.OutputText);

                // Unfinished v3 fails on chunk 2, then edited v4 must retranslate all chunks
                failSecond = true;
                calls = 0;
                var v3 = v2.Replace("Paragraph 1. Some words", "Paragraph 1. Draft words");
                await Translate(vm, v3);
                Assert.True(vm.IsError);

                failSecond = false;
                var beforeV4 = http.Bodies.Count;
                var v4 = v3.Replace("Paragraph 9. Some words", "Paragraph 9. Final words");
                await Translate(vm, v4);
                Assert.False(vm.IsError);
                Assert.Equal(firstCount, http.Bodies.Count - beforeV4);
                Assert.Contains("Paragraph 1. Draft words", string.Join("\n", http.Bodies.Skip(beforeV4).Select(SourceOf)));
                Assert.Equal(Translated(v4), vm.OutputText);
            },
            s =>
            {
                s.Transliteration = false;
                s.Providers[0].BaseUrl = LocalUrl;
                s.ChunkThreshold = 20_000;
                s.LocalChunkThreshold = 900;
                s.TranslateOnlyChangedCloud = true;
                s.TranslateOnlyChangedLocal = false;
            }, isMidnight: true);
    }

    // ---- 9. local ON: reuses unchanged chunks, no marks, no edit prompts ---------------------

    [Fact]
    public Task TranslateOnlyChanged_LocalOn_ReusesUnchangedChunksAfterEdit() => WithCosts(
        Echo(),
        async (vm, http, _, _, coordinator) =>
        {
            coordinator.MaxChunkChars = null;
            var v1 = ManyParagraphs(9);
            var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

            await Translate(vm, v1);
            var firstCount = http.Bodies.Count;
            Assert.True(firstCount >= 3);

            await Translate(vm, v2);
            var editBodies = http.Bodies.Skip(firstCount).ToList();
            Assert.Single(editBodies);
            Assert.Contains("Paragraph 5. Edited words", SourceOf(editBodies[0]));
            Assert.DoesNotContain("Paragraph 1. Some words", SourceOf(editBodies[0]));
            Assert.DoesNotContain("Paragraph 9. Some words", SourceOf(editBodies[0]));
            Assert.All(http.Bodies, b =>
            {
                Assert.False(HasAnyMarkLine(b));
                Assert.False(IsEditFirstRequest(b));
                Assert.False(IsEditSecondRequest(b));
            });
            Assert.Equal(Translated(v2), vm.OutputText);
        },
        s =>
        {
            s.Transliteration = false;
            s.Providers[0].BaseUrl = LocalUrl;
            s.ChunkThreshold = 20_000;
            s.LocalChunkThreshold = 900;
            s.TranslateOnlyChangedCloud = false;
            s.TranslateOnlyChangedLocal = true;
        }, isMidnight: true);

    // ---- 10. local OFF: resumes interrupted same text and restores earlier completed version ---------------------

    [Fact]
    public Task TranslateOnlyChanged_LocalOff_ResumesInterruptedSameTextAndRestoresEarlierVersion()
    {
        var sent = 0;
        return WithRestarts(
            async (body, ct) =>
            {
                var n = ++sent;
                if (n == 2) await Task.Delay(Timeout.Infinite, ct);
                return TextAnswer(Translated(SourceOf(body)));
            },
            async (start, http, settings) =>
            {
                settings.Providers[0].BaseUrl = LocalUrl;
                settings.ChunkThreshold = 20_000;
                settings.LocalChunkThreshold = 900;
                settings.TranslateOnlyChangedCloud = false;
                settings.TranslateOnlyChangedLocal = false;

                var v1 = ManyParagraphs(9);
                var first = start();
                first.Coordinator.MaxChunkChars = null;
                first.Vm.InputText = v1;
                var task = first.Vm.TranslateAsync();
                await UntilTrue(() => sent == 2);
                first.Vm.StopCommand.Execute(null);
                await task;

                var beforeResume = http.Bodies.Count;
                var second = start();
                second.Coordinator.MaxChunkChars = null;
                await Translate(second.Vm, v1);
                var resumedCount = http.Bodies.Count - beforeResume;
                var totalChunks = TextChunker.Split(v1, TextChunker.MaxChunkCharsFor(900)).Count;
                Assert.Equal(totalChunks - 1, resumedCount);
                Assert.DoesNotContain("Paragraph 1. Some words", string.Join("\n", http.Bodies.Skip(beforeResume).Select(SourceOf)));
                Assert.Equal(Translated(v1), second.Vm.OutputText);

                var beforeV2 = http.Bodies.Count;
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");
                await Translate(second.Vm, v2);
                Assert.Equal(totalChunks, http.Bodies.Count - beforeV2);
                Assert.Equal(Translated(v2), second.Vm.OutputText);

                // Exact earlier version restore -> 0 requests
                var beforeRestore = http.Bodies.Count;
                await Translate(second.Vm, v1);
                Assert.Equal(beforeRestore, http.Bodies.Count);
                Assert.Equal(Translated(v1), second.Vm.OutputText);
            });
    }

    // ---- 11. toggling between runs (cloud and local) ---------------------

    [Fact]
    public async Task TranslateOnlyChanged_ToggleBetweenRuns_CloudAndLocal()
    {
        // Cloud: ON -> OFF -> ON -> edit with B1+R4
        await WithCosts(
            Echo(),
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(12);
                var v2 = v1.Replace("Paragraph 3. Some words", "Paragraph 3. Off words");
                var v3 = v2.Replace("Paragraph 4. Some words", "Paragraph 4. Back on words");
                var v4 = v3.Replace("Paragraph 6. Some words", "Paragraph 6. Edit words");

                settings.TranslateOnlyChangedCloud = true;
                await Translate(vm, v1);
                Assert.True(HasAnyMarkLine(http.Bodies[^1]));

                settings.TranslateOnlyChangedCloud = false;
                await Translate(vm, v2);
                Assert.False(HasAnyMarkLine(http.Bodies[^1]));
                Assert.False(IsEditFirstRequest(http.Bodies[^1]));
                Assert.Contains("Paragraph 1. Some words", SourceOf(http.Bodies[^1]));

                settings.TranslateOnlyChangedCloud = true;
                await Translate(vm, v3);
                Assert.True(HasAnyMarkLine(http.Bodies[^1]));
                Assert.Contains("Paragraph 1. Some words", SourceOf(http.Bodies[^1]));

                var beforeV4 = http.Bodies.Count;
                await Translate(vm, v4);
                Assert.Equal(beforeV4 + 2, http.Bodies.Count);
                Assert.True(IsEditFirstRequest(http.Bodies[beforeV4]));
                Assert.True(IsEditSecondRequest(http.Bodies[beforeV4 + 1]));
                Assert.Equal(Translated(v4), vm.OutputText);
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 20_000; }, isMidnight: true);

        // Local: OFF -> ON (reuses) -> OFF (sends all)
        await WithCosts(
            Echo(),
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(9);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Second words");
                var v3 = v2.Replace("Paragraph 5. Second words", "Paragraph 5. Third words");
                var v4 = v3.Replace("Paragraph 5. Third words", "Paragraph 5. Fourth words");

                settings.TranslateOnlyChangedLocal = false;
                await Translate(vm, v1);
                var chunkCount = http.Bodies.Count;
                Assert.True(chunkCount >= 3);

                await Translate(vm, v2);
                Assert.Equal(chunkCount * 2, http.Bodies.Count);

                settings.TranslateOnlyChangedLocal = true;
                var beforeV3 = http.Bodies.Count;
                await Translate(vm, v3);
                Assert.Equal(beforeV3 + 1, http.Bodies.Count);

                settings.TranslateOnlyChangedLocal = false;
                var beforeV4 = http.Bodies.Count;
                await Translate(vm, v4);
                Assert.Equal(beforeV4 + chunkCount, http.Bodies.Count);
            },
            s =>
            {
                s.Transliteration = false;
                s.Providers[0].BaseUrl = LocalUrl;
                s.ChunkThreshold = 20_000;
                s.LocalChunkThreshold = 900;
            }, isMidnight: true);
    }

    // ---- 12. toggling during a run uses the value captured at the start ---------------------

    [Fact]
    public async Task TranslateOnlyChanged_ToggleDuringRun_UsesValueFromStart()
    {
        // 1. Cloud ON -> flip OFF on chunk 1 -> chunks 2 and 3 still carry marks; next edited run has none
        AppSettings? s1 = null;
        var c1 = 0;
        await WithCosts(
            (body, _) =>
            {
                if (++c1 == 1) s1!.TranslateOnlyChangedCloud = false;
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                s1 = settings;
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(40);
                await Translate(vm, v1);
                Assert.True(http.Bodies.Count >= 3);
                Assert.All(http.Bodies, b => Assert.True(HasAnyMarkLine(b)));

                var beforeV2 = http.Bodies.Count;
                var v2 = v1.Replace("Paragraph 20. Some words", "Paragraph 20. Edited words");
                await Translate(vm, v2);
                Assert.All(http.Bodies.Skip(beforeV2), b =>
                {
                    Assert.False(HasAnyMarkLine(b));
                    Assert.False(IsEditFirstRequest(b));
                    Assert.False(IsEditSecondRequest(b));
                });
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 5_000; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);

        // 2. Cloud OFF -> flip ON on chunk 1 -> chunks 2 and 3 still carry no marks; next run carries marks
        AppSettings? s2 = null;
        var c2 = 0;
        await WithCosts(
            (body, _) =>
            {
                if (++c2 == 1) s2!.TranslateOnlyChangedCloud = true;
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                s2 = settings;
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(40);
                await Translate(vm, v1);
                Assert.True(http.Bodies.Count >= 3);
                Assert.All(http.Bodies, b => Assert.False(HasAnyMarkLine(b)));

                var beforeV2 = http.Bodies.Count;
                var v2 = v1.Replace("Paragraph 20. Some words", "Paragraph 20. Edited words");
                await Translate(vm, v2);
                Assert.Contains(http.Bodies.Skip(beforeV2), b => IsEditFirstRequest(b) || HasAnyMarkLine(b));
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 5_000; s.TranslateOnlyChangedCloud = false; }, isMidnight: true);

        // 3. Cloud ON in B1+R4 edit -> flip OFF inside B1 -> R4 still runs and GARBAGE fallback still carries marks
        AppSettings? s3 = null;
        await WithCosts(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                {
                    s3!.TranslateOnlyChangedCloud = false;
                    return Task.FromResult(TextAnswer(EditFirstEchoAnswer(body)));
                }
                if (IsEditSecondRequest(body))
                    return Task.FromResult(TextAnswer("GARBAGE"));
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                s3 = settings;
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(12);
                var v2 = v1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");
                var v3 = v2.Replace("Paragraph 7. Some words", "Paragraph 7. Next words");

                await Translate(vm, v1);
                Assert.Single(http.Bodies);

                await Translate(vm, v2);
                Assert.Equal(4, http.Bodies.Count); // v1 + B1 + R4(GARBAGE) + marked fallback
                Assert.True(IsEditFirstRequest(http.Bodies[1]));
                Assert.True(IsEditSecondRequest(http.Bodies[2]));
                Assert.True(HasAnyMarkLine(http.Bodies[3]));

                await Translate(vm, v3);
                Assert.Equal(5, http.Bodies.Count);
                Assert.False(HasAnyMarkLine(http.Bodies[4]));
                Assert.False(IsEditFirstRequest(http.Bodies[4]));
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 20_000; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);

        // 4. Local OFF -> flip ON inside chunk 1 of edited v2 -> all chunks of v2 still sent; next edit v3 reuses
        AppSettings? s4 = null;
        var flipLocalOn = false;
        await WithCosts(
            (body, _) =>
            {
                if (flipLocalOn)
                {
                    flipLocalOn = false;
                    s4!.TranslateOnlyChangedLocal = true;
                }
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                s4 = settings;
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(9);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");
                var v3 = v2.Replace("Paragraph 5. Edited words", "Paragraph 5. Third words");

                await Translate(vm, v1);
                var chunkCount = http.Bodies.Count;
                Assert.True(chunkCount >= 3);

                flipLocalOn = true;
                var beforeV2 = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(chunkCount, http.Bodies.Count - beforeV2);

                var beforeV3 = http.Bodies.Count;
                await Translate(vm, v3);
                Assert.Equal(1, http.Bodies.Count - beforeV3);
            },
            s =>
            {
                s.Transliteration = false;
                s.Providers[0].BaseUrl = LocalUrl;
                s.ChunkThreshold = 20_000;
                s.LocalChunkThreshold = 900;
                s.TranslateOnlyChangedLocal = false;
            }, isMidnight: true);

        // 5. Local ON -> flip OFF inside edited chunk of v2 -> trailing unchanged chunks still reused in v2; next edit v3 sends all
        AppSettings? s5 = null;
        var flipLocalOff = false;
        await WithCosts(
            (body, _) =>
            {
                if (flipLocalOff)
                {
                    flipLocalOff = false;
                    s5!.TranslateOnlyChangedLocal = false;
                }
                return Task.FromResult(TextAnswer(Translated(SourceOf(body))));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                s5 = settings;
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(9);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");
                var v3 = v2.Replace("Paragraph 5. Edited words", "Paragraph 5. Third words");

                await Translate(vm, v1);
                var chunkCount = http.Bodies.Count;
                Assert.True(chunkCount >= 3);

                flipLocalOff = true;
                var beforeV2 = http.Bodies.Count;
                await Translate(vm, v2);
                Assert.Equal(1, http.Bodies.Count - beforeV2);

                var beforeV3 = http.Bodies.Count;
                await Translate(vm, v3);
                Assert.Equal(chunkCount, http.Bodies.Count - beforeV3);
            },
            s =>
            {
                s.Transliteration = false;
                s.Providers[0].BaseUrl = LocalUrl;
                s.ChunkThreshold = 20_000;
                s.LocalChunkThreshold = 900;
                s.TranslateOnlyChangedLocal = true;
            }, isMidnight: true);
    }

    // ---- 13. cloud OFF unsplit (>1500 chars) stays newest run and supports exact restore ---------------------

    [Fact]
    public async Task TranslateOnlyChanged_CloudOffUnsplit_UpdatesNewestAndSupportsExactRestore()
    {
        // Sub-case A: v1 (Cloud ON, 10 paras) -> v2 (Cloud OFF, edit P1) -> v3 (Cloud ON, edit P10)
        // v3 must not skip v2 and reuse stale r1 parts from v1.
        var tagA = "";
        await WithCosts(
            (body, _) =>
            {
                if (IsEditFirstRequest(body))
                {
                    var user = ContentOf(body, "user");
                    var nonce = NonceOfRequest(body);
                    var srcUnits = ParseCodeBlocks(ExtractTagBlock(user, $"source_text-{nonce}"));
                    var missing = MissingCodesOf(user);
                    return Task.FromResult(TextAnswer(string.Join("\n\n", missing.Select(code => $"[[{code}]]\n{tagA}" + srcUnits[code]))));
                }
                if (IsEditSecondRequest(body))
                    return Task.FromResult(TextAnswer("NONE"));
                var ans = string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                    line.Length == 0 || IsMarkLine(line) ? line : tagA + line));
                return Task.FromResult(TextAnswer(ans));
            },
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 1. Some words", "Paragraph 1. Off words");
                var v3 = v2.Replace("Paragraph 10. Some words", "Paragraph 10. Final words");

                settings.TranslateOnlyChangedCloud = true;
                tagA = "r1 ";
                await Translate(vm, v1);
                Assert.Contains("r1 Paragraph 5.", vm.OutputText);

                settings.TranslateOnlyChangedCloud = false;
                tagA = "r2 ";
                await Translate(vm, v2);
                Assert.Contains("r2 Paragraph 5.", vm.OutputText);

                settings.TranslateOnlyChangedCloud = true;
                tagA = "r3 ";
                var beforeV3 = http.Bodies.Count;
                await Translate(vm, v3);
                Assert.Equal(beforeV3 + 1, http.Bodies.Count);
                Assert.True(HasAnyMarkLine(http.Bodies[^1]));
                Assert.DoesNotContain("r1 ", vm.OutputText);
                Assert.Contains("r3 Paragraph 5.", vm.OutputText);
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 20_000; }, isMidnight: true);

        // Sub-case B: v1 (Cloud ON, r1) -> v1 fresh (Cloud OFF, r2) -> v2 (Cloud OFF, r3) -> undo to v1 (Cloud OFF)
        // Must restore r2 (newest v1), not stale r1.
        var tagB = "";
        await WithCosts(
            (body, _) => Task.FromResult(TextAnswer(string.Join('\n', SourceOf(body).Split('\n').Select(line =>
                line.Length == 0 || IsMarkLine(line) ? line : tagB + line)))),
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Second words");

                settings.TranslateOnlyChangedCloud = true;
                tagB = "r1 ";
                await Translate(vm, v1);
                Assert.Contains("r1 Paragraph 5.", vm.OutputText);

                settings.TranslateOnlyChangedCloud = false;
                tagB = "r2 ";
                await Translate(vm, v1);
                Assert.Contains("r2 Paragraph 5.", vm.OutputText);

                tagB = "r3 ";
                await Translate(vm, v2);
                Assert.Contains("r3 Paragraph 5.", vm.OutputText);

                var beforeUndo = http.Bodies.Count;
                await Translate(vm, v1);
                Assert.Equal(beforeUndo, http.Bodies.Count);
                Assert.DoesNotContain("r1 ", vm.OutputText);
                Assert.Contains("r2 Paragraph 5.", vm.OutputText);
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 20_000; }, isMidnight: true);

        // Sub-case C: v1 (Cloud OFF, unsplit >1500) -> v2 (Cloud OFF, edit P5) -> undo to v1 (Cloud OFF) -> 0 requests.
        await WithCosts(
            Echo(),
            async (vm, http, _, settings, coordinator) =>
            {
                coordinator.MaxChunkChars = null;
                var v1 = ManyParagraphs(10);
                var v2 = v1.Replace("Paragraph 5. Some words", "Paragraph 5. Edited words");

                settings.TranslateOnlyChangedCloud = false;
                await Translate(vm, v1);
                var v1Output = vm.OutputText;
                await Translate(vm, v2);
                Assert.Equal(2, http.Bodies.Count);

                await Translate(vm, v1);
                Assert.Equal(2, http.Bodies.Count);
                Assert.Equal(v1Output, vm.OutputText);
            },
            s => { s.Transliteration = false; s.ChunkThreshold = 20_000; }, isMidnight: true);
    }

    // ---- 14. SettingsSearchIndex hides invisible rows (TranslateOnlyChangedLocalRow when ChunkLongInput is OFF) ----

    [AvaloniaFact]
    public void TranslateOnlyChanged_SettingsSearch_HidesLocalRowWhenAutoSplitOff() => WithTempHome(dir =>
    {
        Loc.Instance.Apply("en");
        try
        {
            var midnightMeta = new AppMetadata { Version = Velopack.SemanticVersion.Parse("1.6.0-beta.1") };
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                SettingsTab = 0, // start on another tab so unselected-tab visibility is also verified
            };
            using var http = new HttpClient();
            using var history = new History(dir);
            var svc = new SettingsService(settings);
            var vm = new SettingsViewModel(svc, http, midnightMeta);
            var window = new SettingsWindow(vm, history, svc);
            window.Show();
            Pump(15);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var page = window.FindControl<ExperimentalPage>("ExperimentalPageView")!;
                var cloudRow = page.FindControl<SettingsRow>("TranslateOnlyChangedCloudRow")!;
                var localRow = page.FindControl<SettingsRow>("TranslateOnlyChangedLocalRow")!;
                var index = SettingsSearchIndex.Build(tabs);

                // Auto-split ON (even while viewing another tab): both cloud and local rows appear
                Assert.True(vm.ChunkLongInput);
                var onResults = SettingsSearchIndex.Search(index, "Translate only changes");
                Assert.Contains(onResults, e => ReferenceEquals(e.Target, cloudRow));
                Assert.Contains(onResults, e => ReferenceEquals(e.Target, localRow));

                // Auto-split OFF: local row is hidden and excluded from search results, cloud row stays
                vm.ChunkLongInput = false;
                Pump(8);
                var offResults = SettingsSearchIndex.Search(index, "Translate only changes");
                Assert.Contains(offResults, e => ReferenceEquals(e.Target, cloudRow));
                Assert.DoesNotContain(offResults, e => ReferenceEquals(e.Target, localRow));

                // Collapsed DisclosureToggle sections (e.g. Custom headers on ProvidersPage) must remain searchable
                var disclosureResults = SettingsSearchIndex.Search(index, "Custom headers");
                Assert.Contains(disclosureResults, e => e.Title.Contains("Custom headers", StringComparison.OrdinalIgnoreCase));

                // Turning auto-split back ON restores local row in search results
                vm.ChunkLongInput = true;
                Pump(8);
                var backOnResults = SettingsSearchIndex.Search(index, "Translate only changes");
                Assert.Contains(backOnResults, e => ReferenceEquals(e.Target, localRow));

                // Contextual ProfilesPage action buttons remain searchable even when currently hidden,
                // and remain searchable during multi-select when ProfileInspectorSection is hidden
                var profilesPage = window.FindControl<ProfilesPage>("ProfilesPageView")!;
                var switchBtn = profilesPage.FindControl<IconButton>("SwitchProfileButton")!;
                var focusBtn = profilesPage.FindControl<IconButton>("FocusProfileButton")!;
                var resetBtn = profilesPage.FindControl<IconButton>("ResetProfileButton")!;
                var inspector = profilesPage.FindControl<Border>("ProfileInspectorSection")!;
                switchBtn.IsVisible = false;
                focusBtn.IsVisible = false;
                resetBtn.IsVisible = false;
                Assert.Contains(SettingsSearchIndex.Search(index, "Switch profile"), e => ReferenceEquals(e.Target, switchBtn));
                Assert.Contains(SettingsSearchIndex.Search(index, "Focus profile"), e => ReferenceEquals(e.Target, focusBtn));
                Assert.Contains(SettingsSearchIndex.Search(index, "Reset profile"), e => ReferenceEquals(e.Target, resetBtn));

                inspector.IsVisible = false;
                Assert.Contains(SettingsSearchIndex.Search(index, "Delete profile"), e => e.Target.Name == "DeleteProfileButton");
                Assert.Contains(SettingsSearchIndex.Search(index, "Open profile folder"), e => e.Target.Name == "OpenFolderButton");
                Assert.Contains(SettingsSearchIndex.Search(index, "Switch profile"), e => ReferenceEquals(e.Target, switchBtn));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    });

    [Fact]
    public async Task TranslateOnlyChanged_LocalAutoSplitOff_DoesNotChunkOrBlindlyReuse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-local-nosplit-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "Local", BaseUrl = LocalUrl, Model = "m" }],
                StandardProvider = "Local",
                StandardModel = "m",
                ChunkThreshold = 0, // Auto-split OFF (TranslateOnlyChangedLocalRow is hidden)
                LocalChunkThreshold = 2500,
                TranslateOnlyChangedLocal = true, // left true from before Auto-split was turned OFF
            };
            var sentTexts = new List<string>();
            var chunkCalls = 0;
            var provider = new RecordingProvider(
                onTranslate: (text, _, _) => { sentTexts.Add(text); return "TR:" + text; },
                onChunk: (text, _, _, _) => { chunkCalls++; sentTexts.Add(text); return "TR:" + text; });
            using var history = new History(dir);
            using var coordinator = new TranslationCoordinator(provider, settings, history) { IsMidnight = true };

            // > MarkedPieceChars (1500), local endpoint, auto-split OFF -> must never split or blindly reuse
            var v1 = string.Join("\n\n", Enumerable.Range(1, 10).Select(i => $"Paragraph {i}: " + new string('a', 155) + "."));
            var v2 = v1 + "\n\nAppended paragraph with new context.";

            await coordinator.TranslateAsync(v1, "en", "ru", QualityTier.Standard, _ => { });
            await coordinator.TranslateAsync(v2, "en", "ru", QualityTier.Standard, _ => { });

            Assert.Equal(0, chunkCalls);
            Assert.Equal(2, sentTexts.Count);
            Assert.Equal(v1, sentTexts[0]);
            Assert.Equal(v2, sentTexts[1]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class RecordingProvider(
        Func<string, string, string, string> onTranslate,
        Func<string, string, string, ChunkContext, string> onChunk) : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to, TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            var res = onTranslate(text, from, to);
            onUsage?.Invoke(TokenUsage.EstimatedFor(text, res));
            onCut?.Invoke(false);
            yield return res;
        }

        public async IAsyncEnumerable<string> TranslateChunkAsync(string text, string from, string to, TranslationOptions options, QualityTier tier, ChunkContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            var res = onChunk(text, from, to, context);
            onUsage?.Invoke(TokenUsage.EstimatedFor(text, res));
            onCut?.Invoke(false);
            yield return res;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("en");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<string> TransliterationAsync(string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("");
    }
}
