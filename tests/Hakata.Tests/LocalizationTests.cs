using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Main;
using Hakata.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

/// <summary>
/// Verifies `.resx` satellite resources, key/placeholder parity across all 6 UI languages,
/// XAML `{loc:Tr ...}` key coverage, culture resolution, live switching, and persistence.
/// </summary>
public sealed class LocalizationTests : SelfTestBase
{
    static readonly string[] AllCodes = ["en", "ja", "zh-CN", "es", "de", "fr", "ru"];

    static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "hakata.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing hakata.sln");
    }

    static Dictionary<string, string> ReadResx(string path)
    {
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in doc.Root!.Elements("data"))
        {
            var name = (string?)data.Attribute("name");
            var value = data.Element("value")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(name), $"Empty resource key in {path}");
            Assert.False(map.ContainsKey(name!), $"Duplicate resource key '{name}' in {path}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"Empty resource value for '{name}' in {path}");
            map[name!] = value!;
        }
        return map;
    }

    static HashSet<string> ExtractPlaceholders(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(text, @"\{\d+(?:[:,][^}]*)?\}"))
            set.Add(m.Value);
        return set;
    }

    [Theory]
    [InlineData("ru", 1, 0)]
    [InlineData("ru", 21, 0)]
    [InlineData("ru", 11, 2)]
    [InlineData("ru", 2, 1)]
    [InlineData("ru", 24, 1)]
    [InlineData("ru", 12, 2)]
    [InlineData("ru", 5, 2)]
    [InlineData("ru", 0, 2)]
    [InlineData("en", 1, 0)]
    [InlineData("en", 2, 1)]
    [InlineData("fr", 0, 0)]
    [InlineData("fr", 2, 1)]
    public void Loc_PluralIndex_FollowsCldrRules(string code, long n, int expected)
    {
        var forms = code == "ru" ? 3 : 2;
        Assert.Equal(expected, Loc.PluralIndex(code, n, forms));
    }

    [Fact]
    public void Loc_PluralIndex_SingleFormLocalesAlwaysUseFirstForm()
    {
        Assert.Equal(0, Loc.PluralIndex("ja", 5, 2));
        Assert.Equal(0, Loc.PluralIndex("zh-CN", 1, 1));
        Assert.Equal(1, Loc.PluralIndex("ru", 3, 2));
    }
    [Fact]
    public void Resx_AllSupportedLocales_LoadViaResourceManagerAndHaveExactKeyAndPlaceholderParity()
    {
        var root = FindRepoRoot();
        var resDir = Path.Combine(root, "src", "hakata", "Resources");

        var neutral = ReadResx(Path.Combine(resDir, "Strings.resx"));
        Assert.True(neutral.Count >= 1000, $"Expected full resource table, got {neutral.Count}");

        var neutralSet = Loc.Manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(neutralSet);

        foreach (var code in AllCodes.Where(c => c != "en"))
        {
            var fileName = $"Strings.{code}.resx";
            var map = ReadResx(Path.Combine(resDir, fileName));

            var missing = neutral.Keys.Except(map.Keys).ToList();
            var extra = map.Keys.Except(neutral.Keys).ToList();
            Assert.True(missing.Count == 0, $"{fileName} missing keys: {string.Join(", ", missing.Take(10))}");
            Assert.True(extra.Count == 0, $"{fileName} extra keys: {string.Join(", ", extra.Take(10))}");

            foreach (var (key, enValue) in neutral)
            {
                var expectedPlaceholders = ExtractPlaceholders(enValue);
                var actualPlaceholders = ExtractPlaceholders(map[key]);
                Assert.True(
                    expectedPlaceholders.SetEquals(actualPlaceholders),
                    $"{fileName} key '{key}' placeholder mismatch: expected [{string.Join(", ", expectedPlaceholders)}] got [{string.Join(", ", actualPlaceholders)}]");
            }

            var set = Loc.Manager.GetResourceSet(CultureInfo.GetCultureInfo(code), createIfNotExists: true, tryParents: false);
            Assert.NotNull(set);
        }
    }

    [Theory]
    [InlineData("VM_Quick_Done")]
    [InlineData("VM_Quick_DoneSafe")]
    [InlineData("VM_Quick_DoneTruncated")]
    public void QuickTranslateStatus_ShowsTheRealSeconds_InEveryLanguage(string key)
    {
        var resDir = Path.Combine(FindRepoRoot(), "src", "hakata", "Resources");
        foreach (var code in AllCodes)
        {
            var map = ReadResx(Path.Combine(resDir, code == "en" ? "Strings.resx" : $"Strings.{code}.resx"));
            Assert.Contains("2.7", string.Format(CultureInfo.InvariantCulture, map[key], 2.7));
        }
    }

    [Fact]
    public void Xaml_AllTrExtensionKeys_ExistInNeutralStringsResx()
    {
        var root = FindRepoRoot();
        var resDir = Path.Combine(root, "src", "hakata", "Resources");
        var neutral = ReadResx(Path.Combine(resDir, "Strings.resx"));

        var viewsDir = Path.Combine(root, "src", "hakata", "Views");
        var axamlFiles = Directory.GetFiles(viewsDir, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(axamlFiles);

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in axamlFiles)
        {
            var content = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(content, @"\{loc:Tr\s+([A-Za-z0-9_]+)\}"))
                referenced.Add(m.Groups[1].Value);
        }

        Assert.NotEmpty(referenced);
        var missing = referenced.Where(k => !neutral.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, $"Missing XAML Tr keys in Strings.resx: {string.Join(", ", missing)}");
    }

    [Fact]
    public void Loc_ResolveLanguageCode_HandlesSystemExplicitRegionalAndFallback()
    {
        Assert.Equal("en", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("ja", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("ja-JP")));
        Assert.Equal("zh-CN", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("zh-CN")));
        Assert.Equal("zh-CN", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("zh-Hans-CN")));
        Assert.Equal("es", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("es-ES")));
        Assert.Equal("de", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("fr", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("fr-FR")));
        Assert.Equal("ru", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("ru-RU")));
        Assert.Equal("en", Loc.ResolveLanguageCode("system", CultureInfo.GetCultureInfo("pt-BR")));

        Assert.Equal("ja", Loc.ResolveLanguageCode("ja"));
        Assert.Equal("ja", Loc.ResolveLanguageCode("ja-JP"));
        Assert.Equal("zh-CN", Loc.ResolveLanguageCode("zh"));
        Assert.Equal("zh-CN", Loc.ResolveLanguageCode("zh-Hans"));
        Assert.Equal("zh-CN", Loc.ResolveLanguageCode("zh-CN"));
        Assert.Equal("es", Loc.ResolveLanguageCode("ES"));
        Assert.Equal("de", Loc.ResolveLanguageCode("de_DE"));
        Assert.Equal("fr", Loc.ResolveLanguageCode("fr"));
        Assert.Equal("ru", Loc.ResolveLanguageCode("ru"));
        Assert.Equal("ru", Loc.ResolveLanguageCode("ru-RU"));
        Assert.Equal("en", Loc.ResolveLanguageCode("unknown-lang"));
        Assert.Equal("en", Loc.ResolveLanguageCode("", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("ja", Loc.ResolveLanguageCode(null, CultureInfo.GetCultureInfo("ja-JP")));
    }

    [AvaloniaFact]
    public void SettingsViewModel_LanguageSelection_PreviewsRevertsOnCancelAndPersistsOnSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-loc-vm-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Loc.Instance.Apply("en");
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                UiLanguage = "en",
            };
            var service = new SettingsService(settings);
            var applier = new LocLanguageApplier();
            using var http = new HttpClient();

            using (var vm = new SettingsViewModel(service, http, null, null, applier))
            {
                Assert.Equal("en", vm.SelectedUiLanguage.Code);
                Assert.False(vm.IsDirty);

                vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "ja");
                Assert.True(vm.IsDirty);
                Assert.Equal("ja", Loc.Instance.CurrentCode);
                Assert.NotEqual("Settings", vm.WindowTitle);

                vm.CancelCommand.Execute(null);
                Assert.Equal("en", Loc.Instance.CurrentCode);
                Assert.Equal("en", service.Settings.UiLanguage);
            }

            using (var vm = new SettingsViewModel(service, http, null, null, applier))
            {
                vm.SelectedUiLanguage = SettingsViewModel.UiLanguageChoices.First(c => c.Code == "de");
                Assert.Equal("de", Loc.Instance.CurrentCode);
                vm.SaveCommand.Execute(null);
                Assert.Equal("de", service.Settings.UiLanguage);
                Assert.Equal("de", Loc.Instance.CurrentCode);
            }

            var reloaded = SettingsService.Load();
            Assert.Equal("de", reloaded.UiLanguage);
        }
        finally
        {
            Loc.Instance.Apply("en");
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void MainWindow_LiveLanguageSwitch_UpdatesBoundControlsAndViewModelText()
    {
        WithTempHome(_ =>
        {
            Loc.Instance.Apply("en");
            using var services = AppServices.Create();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var footer = main.FindControl<MainFooter>("FooterView")!;
                var translateBtn = footer.FindControl<IconButton>("TranslateButton")!;
                Assert.Equal("Translate", translateBtn.Label);
                Assert.Equal("0 characters", main.ViewModel.CharCount);

                Loc.Instance.Apply("ja");
                Pump(8);
                Assert.Equal(Loc.T("Common_Translate"), translateBtn.Label);
                Assert.NotEqual("Translate", translateBtn.Label);
                Assert.Equal(Loc.T("VM_Translate_CharCountPlural", 0), main.ViewModel.CharCount);

                Loc.Instance.Apply("zh-CN");
                Pump(8);
                Assert.Equal(Loc.T("Common_Translate"), translateBtn.Label);
                Assert.NotEqual("Translate", translateBtn.Label);

                Loc.Instance.Apply("en");
                Pump(8);
                Assert.Equal("Translate", translateBtn.Label);
                Assert.Equal("0 characters", main.ViewModel.CharCount);
            }
            finally
            {
                Loc.Instance.Apply("en");
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SettingsWindow_LiveLanguageSwitch_UpdatesTabsControlsAndSearchIndex()
    {
        WithTempHome(_ =>
        {
            Loc.Instance.Apply("en");
            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.Providers.Add(new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" });
            settings.UiLanguage = "en";

            var window = services.GetRequiredService<SettingsWindow>();
            window.Show();
            Pump(15);
            try
            {
                var tabs = window.FindControl<TabControl>("Tabs")!;
                var glossaryTab = window.FindControl<NavTabItem>("GlossaryTab")!;
                var searchBox = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<TextBox>()
                    .First(t => t.Name == "PART_SearchBox");
                var resultsList = VisualExtensions.GetVisualDescendants(tabs)
                    .OfType<ListBox>()
                    .First(l => l.Name == "PART_SearchResults");

                Assert.Equal("Glossary", glossaryTab.Label);

                searchBox.Text = "Glossary";
                Pump(8);
                Assert.True(resultsList.IsVisible);
                Assert.True(resultsList.ItemCount > 0);

                Loc.Instance.Apply("ja");
                Pump(10);

                Assert.Equal(Loc.T("Settings_Tab_Glossary"), glossaryTab.Label);
                Assert.NotEqual("Glossary", glossaryTab.Label);

                searchBox.Text = Loc.T("Settings_Tab_Glossary");
                Pump(8);
                Assert.True(resultsList.IsVisible);
                Assert.Contains(resultsList.Items.Cast<SettingsSearchEntry>(),
                    e => e.TabLabel == Loc.T("Settings_Tab_Glossary"));
            }
            finally
            {
                Loc.Instance.Apply("en");
                window.Close();
            }
        });
    }

    [AvaloniaFact]
    public void TrayController_LiveLanguageSwitch_UpdatesNativeMenuHeaders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-loc-tray-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        MainWindow? window = null;
        try
        {
            Loc.Instance.Apply("en");
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers.Add(new ProviderConfig
            {
                Name = "OpenAI",
                BaseUrl = "https://api.example.com/v1",
                Model = "gpt-4o",
            });
            settingsService.Settings.ShowTrayIcon = true;

            window = services.GetRequiredService<MainWindow>();
            window.Show();
            Pump(10);

            using var tray = new TrayController(Application.Current!, forceShowForSession: false, () => { });
            tray.Attach(window, settingsService, Profiles.DefaultName);

            var icons = TrayIcon.GetIcons(Application.Current!);
            Assert.NotNull(icons);
            var trayIcon = Assert.Single(icons!);
            var menuItems = trayIcon.Menu!.Items
                .OfType<NativeMenuItem>()
                .Where(i => i is not NativeMenuItemSeparator)
                .ToList();
            Assert.Equal(["Hide to tray", "Quick translate", "Translate clipboard", "Settings…", "Exit"],
                menuItems.Select(i => i.Header));

            Loc.Instance.Apply("fr");
            Pump(6);
            Assert.Equal(
                [
                    Loc.T("Tray_HideToTray"),
                    Loc.T("Tray_QuickTranslate"),
                    Loc.T("Tray_TranslateClipboard"),
                    Loc.T("Tray_Settings"),
                    Loc.T("Tray_Exit"),
                ],
                menuItems.Select(i => i.Header));
        }
        finally
        {
            Loc.Instance.Apply("en");
            window?.ForceClose();
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void UiLayoutAudit_WhenEnabled()
    {
        if (Environment.GetEnvironmentVariable("HAKATA_UI_AUDIT") != "1")
            return;

        var auditDir = @"C:\Users\NM\.gemini\antigravity\brain\83a22e3a-f7fc-4ff3-a0c2-48fc0bba6f3d\scratch\ui_audit";
        Directory.CreateDirectory(auditDir);
        var report = new StringBuilder();

        WithTempHome(_ =>
        {
            Loc.Instance.Apply("en");
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers.Add(new ProviderConfig
            {
                Name = "OpenAI",
                BaseUrl = "https://api.example.com/v1",
                Model = "gpt-4o",
            });
            settingsService.Settings.OptionsVisible = true;
            settingsService.Settings.SidebarVisible = true;

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.SourceText = "Hello world, how are you today?";
            main.ViewModel.OutputText = "Bonjour le monde, comment allez-vous aujourd'hui ?";
            main.Show();
            Pump(15);

            var settingsWin = services.GetRequiredService<SettingsWindow>();
            settingsWin.Show();
            Pump(15);

            var quick = services.GetRequiredService<QuickTranslateWindow>();
            var quickVm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
            quickVm.SourceText = "Good morning";
            quickVm.OutputText = "Guten Morgen";
            quick.Show();
            Pump(15);

            try
            {
                var tabs = settingsWin.FindControl<TabControl>("Tabs")!;
                foreach (var lang in AllCodes)
                {
                    Loc.Instance.Apply(lang);
                    Pump(12);

                    RenderTo(main, main.Bounds.Size, Path.Combine(auditDir, $"main_{lang}.png"));
                    CollectTruncations(report, $"MainWindow[{lang}]", main);

                    var auditTabs = new (int Index, string Name)[]
                    {
                        (3, "display"),
                        (1, "models"),
                        (6, "glossary"),
                        (7, "security"),
                    };
                    for (var t = 0; t < tabs.ItemCount; t++)
                    {
                        tabs.SelectedIndex = t;
                        Pump(8);
                        var tabLabel = (tabs.SelectedItem as NavTabItem)?.Label ?? $"Tab{t}";
                        CollectTruncations(report, $"Settings[{lang}:{tabLabel}]", settingsWin);
                        var shotTag = auditTabs.FirstOrDefault(x => x.Index == t).Name;
                        if (shotTag is not null)
                            RenderTo(settingsWin, settingsWin.Bounds.Size, Path.Combine(auditDir, $"settings_{shotTag}_{lang}.png"));
                    }

                    RenderTo(quick, quick.Bounds.Size, Path.Combine(auditDir, $"quick_{lang}.png"));
                    CollectTruncations(report, $"QuickTranslate[{lang}]", quick);
                }

                File.WriteAllText(Path.Combine(auditDir, "truncation_report.txt"), report.ToString());
            }
            finally
            {
                Loc.Instance.Apply("en");
                quick.Close();
                settingsWin.Close();
                main.ForceClose();
            }
        });
    }

    static void CollectTruncations(StringBuilder report, string scope, Control root)
    {
        foreach (var tb in VisualExtensions.GetVisualDescendants(root).OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text))
                continue;
            if (tb.Bounds.Width <= 1 || tb.Bounds.Height <= 1)
                continue;
            if (tb.TextWrapping != TextWrapping.NoWrap && tb.TextTrimming == TextTrimming.None)
                continue;

            var collapsed = tb.TextLayout.TextLines.Any(l => l.HasCollapsed);
            var desiredTextWidth = tb.DesiredSize.Width - tb.Margin.Left - tb.Margin.Right;
            var overflowX = tb.TextTrimming == TextTrimming.None && tb.TextWrapping == TextWrapping.NoWrap &&
                          desiredTextWidth > tb.Bounds.Width + 2.0;
            if (collapsed || overflowX)
            {
                var parentName = (tb.Parent as Control)?.Name ?? tb.Parent?.GetType().Name ?? "";
                report.AppendLine(
                    $"[{scope}] {(collapsed ? "COLLAPSED" : "OVERFLOW")} w={tb.Bounds.Width:0.#} desired={tb.DesiredSize.Width:0.#} parent={parentName} text=\"{tb.Text}\"");
            }
        }
    }

    sealed class DummyObservable : Observable
    {
        public int Calls { get; set; }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference CreateWeakSubscriber(List<string> firedProps)
    {
        var vm = new DummyObservable();
        Loc.SubscribeWeak(vm, x => x.Calls++);
        Loc.BindProperties(vm, "FirstProp", "SecondProp");
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) firedProps.Add(e.PropertyName);
        };
        Loc.Instance.Apply("ja");
        Assert.Equal(1, vm.Calls);
        Assert.Equal(["FirstProp", "SecondProp"], firedProps);
        return new WeakReference(vm);
    }

    [AvaloniaFact]
    public void Loc_SubscribeWeakAndBindProperties_FireAndAllowGc()
    {
        try
        {
            Loc.Instance.Apply("en");
            var fired = new List<string>();
            var wr = CreateWeakSubscriber(fired);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(wr.IsAlive);
            fired.Clear();
            Loc.Instance.Apply("de");
            Assert.Empty(fired);
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    }

    [Fact]
    public void Loc_RegisterPluralRule_AllowsCustomLanguageRulesWithoutHardcoding()
    {
        Loc.RegisterPluralRule("uk", Loc.EastSlavicPluralRule);
        Assert.Equal(0, Loc.PluralIndex("uk", 1, 3));
        Assert.Equal(1, Loc.PluralIndex("uk", 2, 3));
        Assert.Equal(2, Loc.PluralIndex("uk", 5, 3));

        Loc.RegisterPluralRule("pt-BR", Loc.ZeroOrOnePluralRule);
        Assert.Equal(0, Loc.PluralIndex("pt-BR", 0, 2));
        Assert.Equal(1, Loc.PluralIndex("pt-BR", 2, 2));
    }

    [Fact]
    public void Loc_PluralForms_SupportsZeroPrefixAndRegularForms()
    {
        var forms = new Loc.PluralForms("=0:No items|{0} item|{0} items");
        Assert.True(forms.HasZeroForm);
        Assert.Equal("No items", forms.ZeroText);
        Assert.Equal(["{0} item", "{0} items"], forms.Texts);
    }

    [AvaloniaFact]
    public void LocChoice_SupportsFixedLabelWithoutLocalizationKey()
    {
        try
        {
            var fixedChoice = new LocChoice<string>("ja", null, "日本語");
            Assert.Equal("日本語", fixedChoice.Label);
            Assert.Equal("日本語", fixedChoice.ToString());

            var dynamicChoice = new LocChoice<string>("sys", "Settings_Display_Language_System");
            Loc.Instance.Apply("en");
            var enLabel = dynamicChoice.Label;
            Loc.Instance.Apply("ja");
            var jaLabel = dynamicChoice.Label;
            Assert.NotEqual(enLabel, jaLabel);
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    }

    [AvaloniaFact]
    public void Loc_FormattingHelpers_UseActiveCultureAndSyncThreadCulture()
    {
        try
        {
            Loc.Instance.Apply("de");
            Assert.Equal("de", CultureInfo.CurrentCulture.Name);
            Assert.Equal("de", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("1.234,56", Loc.Number(1234.56m, "N2"));
            Assert.Equal(new DateTime(2026, 3, 5).ToString("d", CultureInfo.GetCultureInfo("de")),
                Loc.Date(new DateTime(2026, 3, 5)));

            Loc.Instance.Apply("en");
            Assert.Equal("1,234.56", Loc.Number(1234.56m, "N2"));
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    }

    [AvaloniaFact]
    public void Loc_ApplySystemAfterPreviewRestoresInitialSystemLocale()
    {
        var initialSystem = Loc.ResolveLanguageCode(Loc.SystemCode);
        var other = initialSystem == "fr" ? "de" : "fr";
        try
        {
            Loc.Instance.Apply(other);
            Assert.Equal(other, Loc.Instance.CurrentCode);

            // Resolving "system" must still return to the initial OS UI locale even after Apply() mutated CurrentUICulture.
            Assert.Equal(initialSystem, Loc.ResolveLanguageCode(Loc.SystemCode));
            Loc.Instance.Apply(Loc.SystemCode);
            Assert.Equal(initialSystem, Loc.Instance.CurrentCode);
        }
        finally
        {
            Loc.Instance.Apply("en");
        }
    }

    [AvaloniaFact]
    public void FrenchZeroCountTwoKeyPluralUsesSingular()
    {
        var prev = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("fr");
            var result = Loc.Plural("VM_Translate_CharCountSingular", "VM_Translate_CharCountPlural", 0);
            Assert.Equal(Loc.Instance.Format("VM_Translate_CharCountSingular", 0), result);
        }
        finally
        {
            Loc.Instance.Apply(prev);
        }
    }

    [Fact]
    public void ProfilePasswordResources_AllCulturesUseProfileScopeWithoutHistoryWording()
    {
        var root = FindRepoRoot();
        var resDir = Path.Combine(root, "src", "hakata", "Resources");
        string[] keys =
        [
            "Dialog_HistoryPasswordTitle",
            "Dialog_UnlockHistoryTitle",
            "Settings_Profiles_SetPassword_Tip",
            "Settings_Profiles_ChangePassword_Tip",
            "Settings_Profiles_Password_ReadKeyError",
        ];
        string[] staleFragments = ["history", "Verlauf", "historial", "historique", "履歴", "истори", "历史"];

        foreach (var code in AllCodes)
        {
            var fileName = code == "en" ? "Strings.resx" : $"Strings.{code}.resx";
            var map = ReadResx(Path.Combine(resDir, fileName));

            Assert.Equal(map["Settings_Profiles_Password_Title"], map["Dialog_HistoryPasswordTitle"]);
            Assert.Equal(map["Dialog_UnlockProfileTitle"], map["Dialog_UnlockHistoryTitle"]);
            Assert.Contains("{0}", map["Settings_Profiles_Password_ReadKeyError"]);

            foreach (var key in keys)
            {
                var value = map[key];
                foreach (var fragment in staleFragments)
                {
                    Assert.DoesNotContain(fragment, value, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    static void AssertNoLayoutOverflow(string scope, Control root, Func<TextBlock, bool>? allowCollapsed = null)
    {
        var failures = new List<string>();
        foreach (var tb in VisualExtensions.GetVisualDescendants(root).OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text))
                continue;
            if (tb.Bounds.Width <= 1 || tb.Bounds.Height <= 1)
                continue;
            if (tb.Name == "PART_Watermark")
                continue;

            var right = tb.TranslatePoint(new Point(tb.Bounds.Width, 0), root)?.X ?? 0;
            if (right > root.Bounds.Width + 1.5)
            {
                failures.Add($"[{scope}] CLIPPED_RIGHT right={right:0.#} rootW={root.Bounds.Width:0.#} text=\"{tb.Text}\"");
                continue;
            }

            if (tb.TextWrapping != TextWrapping.NoWrap && tb.TextTrimming == TextTrimming.None)
                continue;

            var collapsed = tb.TextLayout.TextLines.Any(l => l.HasCollapsed);
            if (collapsed && allowCollapsed?.Invoke(tb) == true)
                continue;

            var desiredTextWidth = tb.DesiredSize.Width - tb.Margin.Left - tb.Margin.Right;
            var overflowX = tb.TextTrimming == TextTrimming.None && tb.TextWrapping == TextWrapping.NoWrap &&
                          desiredTextWidth > tb.Bounds.Width + 2.0;
            if (collapsed || overflowX)
            {
                var parentName = (tb.Parent as Control)?.Name ?? tb.Parent?.GetType().Name ?? "";
                failures.Add($"[{scope}] {(collapsed ? "COLLAPSED" : "OVERFLOW")} w={tb.Bounds.Width:0.#} desired={tb.DesiredSize.Width:0.#} parent={parentName} text=\"{tb.Text}\"");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [AvaloniaFact]
    public void OnboardingWindow_AllSevenLocales_LiveSwitchAndLayoutBounds()
    {
        var prev = Loc.Instance.CurrentCode;
        var settings = new AppSettings { PersistenceDisabled = true, UiLanguage = "en" };
        using var vm = new OnboardingViewModel(new SettingsService(settings), languageApplier: new LocLanguageApplier());
        vm.ApiKey = "sk-layout-check";
        vm.Model = "gpt-6.2-sol";

        var win = new OnboardingWindow(vm);
        win.Show();
        Pump(8);
        try
        {
            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);

                vm.Step = 0;
                Pump(6);
                Assert.Equal(Loc.T("Onboarding_Action_GetStarted"), vm.PrimaryButtonText);
                Assert.Equal(Loc.T("Onboarding_StepIndicator", 1, 3), vm.StepIndicatorText);
                AssertNoLayoutOverflow($"Onboarding[{lang}:Step0]", win);

                vm.Step = 1;
                Pump(6);
                Assert.Equal(Loc.T("Onboarding_Action_Continue"), vm.PrimaryButtonText);
                Assert.Equal(Loc.T("Onboarding_StepIndicator", 2, 3), vm.StepIndicatorText);

                var getKeyText = VisualExtensions.GetVisualDescendants(win)
                    .OfType<TextBlock>()
                    .First(tb => tb.IsEffectivelyVisible && tb.Text == Loc.T("Onboarding_Provider_GetKey"));
                var getKeyBtn = VisualExtensions.GetVisualAncestors(getKeyText).OfType<Button>().First();
                var apiKeyGrid = VisualExtensions.GetVisualAncestors(getKeyBtn).OfType<Grid>().First();
                var apiKeyLabel = apiKeyGrid.Children.OfType<TextBlock>().First();

                var labelRight = apiKeyLabel.TranslatePoint(new Point(apiKeyLabel.Bounds.Width, 0), win)!.Value.X;
                var getKeyLeft = getKeyBtn.TranslatePoint(new Point(0, 0), win)!.Value.X;
                var getKeyRight = getKeyBtn.TranslatePoint(new Point(getKeyBtn.Bounds.Width, 0), win)!.Value.X;
                var gridRight = apiKeyGrid.TranslatePoint(new Point(apiKeyGrid.Bounds.Width, 0), win)!.Value.X;

                Assert.True(apiKeyLabel.Bounds.Width >= 40, $"[{lang}] ApiKeyFieldLabel too narrow: {apiKeyLabel.Bounds.Width:0.#}");
                Assert.True(getKeyText.Bounds.Width > 0 && getKeyText.Bounds.Height > 0);
                Assert.False(getKeyText.TextLayout.TextLines.Any(l => l.HasCollapsed), $"[{lang}] GetKey collapsed");
                Assert.True(labelRight <= getKeyLeft - 7.5, $"[{lang}] ApiKeyFieldLabel ({labelRight:0.#}) overlaps/crowds GetKey ({getKeyLeft:0.#})");
                Assert.True(getKeyRight <= gridRight + 1.0, $"[{lang}] GetKey ({getKeyRight:0.#}) overflows row grid ({gridRight:0.#})");

                AssertNoLayoutOverflow($"Onboarding[{lang}:Step1]", win, allowCollapsed: tb => ReferenceEquals(tb, apiKeyLabel));

                vm.Step = 2;
                Pump(6);
                Assert.Equal(Loc.T("Onboarding_Action_Finish"), vm.PrimaryButtonText);
                Assert.Equal(Loc.T("Onboarding_StepIndicator", 3, 3), vm.StepIndicatorText);
                Assert.Equal(Loc.T("Onboarding_Sample_TryButton"), vm.SampleButtonLabel);
                AssertNoLayoutOverflow($"Onboarding[{lang}:Step2]", win);
            }
        }
        finally
        {
            Loc.Instance.Apply(prev);
            win.Close();
        }
    }

    sealed class LocStubInstaller : IUpdateInstaller
    {
        public bool IsAvailable => true;
        public bool CanStage => true;
        public bool HasPendingUpdate { get; set; }
        public string? PendingVersion { get; set; }
        public Func<CancellationToken, Task<string?>> DownloadHandler { get; set; } = _ => Task.FromResult<string?>(null);

        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>("9.9.9");
        public Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default) => DownloadHandler(cancellationToken);
        public bool WaitExitThenApply() => true;
        public UpdateOutcome DiscardPending() => UpdateOutcome.Succeeded;
    }

    [AvaloniaFact]
    public async Task UpdaterWindow_AllSevenLocales_StatesAndLiveSwitchLayout()
    {
        var prev = Loc.Instance.CurrentCode;
        var installer = new LocStubInstaller();
        var resp = new UpdateResponse("v9.9.9", "https://github.com/hakata-project/hakata/releases/tag/v9.9.9", "## Changes\n- Improved localization layout\n- Faster startup");
        var vm = new UpdateViewModel(resp, new AppMetadata(), installer);
        var win = new UpdaterWindow(vm);
        win.Show();
        Pump(8);
        try
        {
            // Ready state across all 7 locales
            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);
                Pump(6);
                Assert.Equal(UpdateViewState.Ready, vm.State);
                Assert.Equal(Loc.T("VM_Update_Heading"), vm.Heading);
                Assert.Equal(Loc.T("Updater_DownloadUpdate"), vm.DownloadButtonLabel);
                Assert.Equal(Loc.T("VM_Update_Ignore"), vm.IgnoreText);
                Assert.Equal(Loc.T("Common_Close"), vm.CloseButtonText);
                AssertNoLayoutOverflow($"Updater[{lang}:Ready]", win);
            }

            // DownloadFailed state across all 7 locales
            Loc.Instance.Apply("en");
            installer.DownloadHandler = _ => Task.FromResult<string?>(null);
            await vm.DownloadCommand.ExecuteAsync(null);
            Pump(4);
            Assert.Equal(UpdateViewState.DownloadFailed, vm.State);

            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);
                Pump(6);
                Assert.Equal(Loc.T("VM_Update_StateDownloadFailed"), vm.StateText);
                Assert.Equal(Loc.T("Updater_RetryDownload"), vm.DownloadButtonLabel);
                AssertNoLayoutOverflow($"Updater[{lang}:DownloadFailed]", win);
            }

            // Staged state across all 7 locales
            Loc.Instance.Apply("en");
            installer.DownloadHandler = _ => Task.FromResult<string?>("9.9.9");
            await vm.DownloadCommand.ExecuteAsync(null);
            Pump(4);
            Assert.Equal(UpdateViewState.Staged, vm.State);

            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);
                Pump(6);
                Assert.Equal(Loc.T("VM_Update_StateStaged", "9.9.9"), vm.StateText);
                Assert.Equal(Loc.T("VM_Update_DiscardDownload"), vm.IgnoreText);
                Assert.True(vm.ShowRestart);
                AssertNoLayoutOverflow($"Updater[{lang}:Staged]", win);
            }
        }
        finally
        {
            Loc.Instance.Apply(prev);
            win.Close();
        }
    }

    sealed class LocStubUpdateService : IUpdateService
    {
        public Func<CancellationToken, Task<UpdateResponse?>> CheckHandler { get; set; } = _ => Task.FromResult<UpdateResponse?>(null);
        public Task<UpdateResponse?> CheckForUpdates() => CheckHandler(CancellationToken.None);
        public Task<UpdateResponse?> CheckForUpdates(CancellationToken cancellationToken) => CheckHandler(cancellationToken);
    }

    [AvaloniaFact]
    public async Task AboutPage_AllSevenLocales_CheckingRetryAndUpdateLayoutBounds()
    {
        var ct = TestContext.Current.CancellationToken;
        var prev = Loc.Instance.CurrentCode;
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkRelease = new TaskCompletionSource<UpdateResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubUpdates = new LocStubUpdateService
        {
            CheckHandler = async token =>
            {
                checkStarted.TrySetResult();
                await using var reg = token.Register(() => checkRelease.TrySetCanceled(token));
                return await checkRelease.Task;
            },
        };

        using var vm = new AboutViewModel(new AppMetadata(), stubUpdates, new AppSettings { PersistenceDisabled = true });
        var page = new AboutPage { DataContext = vm };
        var host = new Window { Width = 684, Height = 560, Content = page };
        host.Show();
        Pump(8);
        try
        {
            var checkBtn = VisualExtensions.GetVisualDescendants(page)
                .OfType<IconButton>()
                .First(b => b.Command == vm.CheckCommand);
            var progressBar = VisualExtensions.GetVisualDescendants(page)
                .OfType<ProgressBar>()
                .First();

            // 1. IsChecking shows ProgressBar and disables Check button
            Loc.Instance.Apply("en");
            var checkingTask = vm.CheckCommand.ExecuteAsync(null);
            await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Pump(4);

            Assert.True(vm.IsChecking);
            Assert.True(progressBar.IsVisible);
            Assert.True(progressBar.Bounds.Height > 0);
            Assert.False(checkBtn.IsEnabled);

            // 2. Failure switches Check button label & AutomationProperties.Name to Footer_Retry across all 7 locales
            checkRelease.TrySetException(new HttpRequestException("Not found", null, HttpStatusCode.NotFound));
            await checkingTask;
            Pump(4);

            Assert.False(vm.IsChecking);
            Assert.False(progressBar.IsVisible);
            Assert.True(vm.StatusIsError);

            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);
                Pump(6);
                Assert.Equal(Loc.T("Footer_Retry"), checkBtn.Label);
                Assert.Equal(Loc.T("Footer_Retry"), AutomationProperties.GetName(checkBtn));
                AssertNoLayoutOverflow($"AboutPage[{lang}:Retry]", host);
            }

            // 3. Recovery with found update displays UpdateSummary + What's new cleanly across all 7 locales
            Loc.Instance.Apply("en");
            stubUpdates.CheckHandler = _ => Task.FromResult<UpdateResponse?>(
                new UpdateResponse("9.9.9", "https://github.com/hakata-project/hakata/releases/tag/v9.9.9", "notes"));
            await vm.CheckCommand.ExecuteAsync(null);
            Pump(4);

            Assert.False(vm.StatusIsError);
            Assert.True(vm.HasUpdate);

            foreach (var lang in AllCodes)
            {
                Loc.Instance.Apply(lang);
                Pump(6);
                Assert.Equal(Loc.T("Settings_About_CheckUpdates_Label"), checkBtn.Label);
                Assert.Equal(Loc.T("Settings_About_CheckUpdates_Label"), AutomationProperties.GetName(checkBtn));
                Assert.Equal(Loc.T("SettingsVM_About_UpdateAvailable", "9.9.9", vm.VersionLabel), vm.UpdateSummary);
                AssertNoLayoutOverflow($"AboutPage[{lang}:UpdateAvailable]", host);
            }
        }
        finally
        {
            Loc.Instance.Apply(prev);
            host.Close();
        }
    }

    [Fact]
    public void Resx_GermanQuickTranslateModifiers_UseStrgConsistently()
    {
        var root = FindRepoRoot();
        var de = ReadResx(Path.Combine(root, "src", "hakata", "Resources", "Strings.de.resx"));

        var mixedCtrlKeys = de
            .Where(kv => (kv.Key.StartsWith("Quick_", StringComparison.Ordinal) || kv.Key.StartsWith("VM_Quick_", StringComparison.Ordinal)) &&
                         kv.Value.Contains("Ctrl+", StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();

        Assert.Empty(mixedCtrlKeys);
    }
}
