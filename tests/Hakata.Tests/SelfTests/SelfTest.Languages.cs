using System;
using System.IO;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>The language list, and what becomes of the languages and codes that it no longer has.</summary>
public partial class SelfTest
{
    [Theory]
    [InlineData("es_ar", "es")]
    [InlineData("ES_AR ", "es")]
    [InlineData("de_ch", "de")]
    [InlineData("en_au", "en_gb")]
    [InlineData("en_ca", "en")]
    [InlineData("pt_ao", "pt_pt")]
    [InlineData("zh_hk", "zh_tw")]
    [InlineData("zh_sg", "zh_cn")]
    [InlineData("fa_tj", "tg")]
    [InlineData("ak", "tw")]
    [InlineData("bh", "bho")]
    [InlineData("sx", "st")]
    [InlineData("nb", "no")]
    [InlineData("fil", "tl")]
    [InlineData("ns", "nso")]
    [InlineData("mo", "ro")]
    [InlineData("ms_arab", "ms")]
    [InlineData("pt_br", "pt_br")]
    // languages that the list no longer has, and what was never one
    [InlineData("nv", null)]
    [InlineData("se_fi", null)]
    [InlineData("klingon", null)]
    [InlineData("auto", null)]
    [InlineData("*", null)]
    public void AnEarlierLanguageCodeIsReplacedByTheOneInUse(string code, string? expected)
    {
        Assert.Equal(expected, Languages.CanonicalIso(code));
        Assert.Equal(Languages.All.FirstOrDefault(l => l.Iso == expected).Name ?? code, Languages.NameOf(code));
    }

    [Theory]
    [InlineData("nso", "nso")]
    [InlineData("es-MX", "es")]
    [InlineData("sr_latn", "sr")]
    [InlineData("nb", "no")]
    [InlineData("zh_hans", "zh_cn")]
    [InlineData("tlh", "tlh")]
    public void ADetectedLanguageGetsACodeOfTheList(string answer, string expected) =>
        Assert.Equal(expected, OpenAiCompatibleProvider.NormalizeDetectedIso(answer));

    [Fact]
    public void TheDetectorKnowsOnlyLanguagesOfTheList()
    {
        using var stream = typeof(LocalLanguageDetector).Assembly.GetManifestResourceStream("hakata.Assets.LanguageTables.txt")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var iso = line.Split(' ', 3)[1];
            Assert.Contains(Languages.All, l => l.Iso == iso);
        }
    }

    [Fact]
    public void SettingsMoveToTheLanguageCodesInUse()
    {
        var settings = new AppSettings
        {
            SourceLang = "de_at",
            TargetLang = "es_ar",
            QuickTranslateTargetLang = "en_au",
            QuickTranslateFallbackLang = "nb",
            FavoriteLanguages = ["es_mx", "ja", "es_ar", "ns"],
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "fr_be", TargetIso = "pt_ao" },
                new LanguageRouteRule { SourceIso = "*", TargetIso = "nb" },
            ],
        };
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "a", Target = "b", From = "en_ie", To = "es_ar" });
        SettingsService.Normalize(settings);

        Assert.Equal("de", settings.SourceLang);
        Assert.Equal("es", settings.TargetLang);
        Assert.Equal("en_gb", settings.QuickTranslateTargetLang);
        Assert.Equal("no", settings.QuickTranslateFallbackLang);
        Assert.Equal(["es", "ja", "nso"], settings.FavoriteLanguages);
        Assert.Equal([("fr", "pt_pt"), ("*", "no")], settings.LanguageRouteRules.Select(r => (r.SourceIso, r.TargetIso)));
        Assert.True(settings.Options.Glossary[0] is { From: "en_gb", To: "es" });

        var imported = Assert.Single(GlossaryTransfer.ParseNewEntries("""[{"Source":"a","Target":"b","From":"nb","To":"zh_hk"}]""", []));
        Assert.Equal(("no", "zh_tw"), (imported.From, imported.To));
    }

    [Fact]
    public void SettingsForgetTheLanguagesThatTheListNoLongerHas()
    {
        var settings = new AppSettings
        {
            SourceLang = "nds",
            TargetLang = "nv",
            QuickTranslateTargetLang = "wa",
            QuickTranslateFallbackLang = "nv",
            FavoriteLanguages = ["nv", "ja"],
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "fr", TargetIso = "nds" },
                new LanguageRouteRule { SourceIso = "nv", TargetIso = "en" },
                new LanguageRouteRule { SourceIso = "*", TargetIso = "de" },
            ],
        };
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "a", Target = "b", To = "nv" });
        SettingsService.Normalize(settings);

        Assert.Equal("auto", settings.SourceLang);
        Assert.Equal("en", settings.TargetLang);
        Assert.Equal("", settings.QuickTranslateTargetLang);
        Assert.Equal("", settings.QuickTranslateFallbackLang);
        Assert.Equal(["ja"], settings.FavoriteLanguages);
        Assert.Equal([("*", "de")], settings.LanguageRouteRules.Select(r => (r.SourceIso, r.TargetIso)));
        // a glossary rule is the user's own text, so it stays
        Assert.Equal("nv", Assert.Single(settings.Options.Glossary).To);
    }

    [Theory]
    [InlineData("en", "nv", "en")]
    [InlineData("es_mx", "es_ar", "es")]
    public void SettingsDoNotEndUpWithTheSameLanguageTwice(string source, string target, string expectedTarget)
    {
        var settings = new AppSettings { SourceLang = source, TargetLang = target };
        SettingsService.Normalize(settings);
        Assert.Equal(("auto", expectedTarget), (settings.SourceLang, settings.TargetLang));
    }

    [Fact]
    public void ADetectedLanguageWithoutANameIsLeftToTheModel()
    {
        Assert.Contains("from German into English", Prompts.TranslateSystem("de", "en", new TranslationOptions(), QualityTier.Standard));
        Assert.Contains("Detect the language", Prompts.TranslateSystem("to", "en", new TranslationOptions(), QualityTier.Standard));
    }

    [Fact]
    public void AnUnknownSourceInHistoryIsNotPickedAsTheTarget()
    {
        HistoryEntry[] history = [new() { From = "nds", To = "ru" }, new() { From = "de", To = "ru" }];
        Assert.Equal("de", LocalLanguageDetector.ResolveSmartTarget("ru", "ru", new AppSettings { TargetLang = "ru" }, history));
    }

    [Fact]
    public void RouteRulesThatNowShareASourceCanStillBeSaved()
    {
        static LanguageRouteRule Rule(string source, string target) => new() { SourceIso = source, TargetIso = target };
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" }],
            LanguageRouteRules =
            [
                Rule("es_mx", "en"), Rule("es", "ru"), // "es" itself was always sent to Russian
                Rule("en_au", "fr"), Rule("en_nz", "de"),
                Rule("pt_ao", "pt_pt"), Rule("pt_mz", "it"),
                Rule("fr", "fr_ca"), Rule("de", "de_at"), Rule("de_ch", "ja"),
            ],
        };
        SettingsService.Normalize(settings);

        Assert.Equal([false, true, true, false, true, true, true, true, true], settings.LanguageRouteRules.Select(r => r.Enabled));
        Assert.Equal("ru", settings.ResolveLanguageRouteRule("es"));
        Assert.Equal("fr", settings.ResolveLanguageRouteRule("en_gb"));
        Assert.Equal("it", settings.ResolveLanguageRouteRule("pt_pt"));
        Assert.Equal("ja", settings.ResolveLanguageRouteRule("de"));

        var vm = new SettingsViewModel(new SettingsService(settings));
        var enabled = vm.LanguageRouteRules.Where(r => r.Enabled).Select(r => r.Source?.Iso).ToList();
        Assert.Equal(enabled.Distinct(), enabled);
    }

    [Fact]
    public void AHistoryEntryWithAnEarlierCodeOpensInTheLanguageInUse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-languages-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true, TargetLang = "ja" };
            using var history = new History(dir);
            var entry = new HistoryEntry { From = "en_au", To = "es_ar", Source = "one", Output = "uno" };
            history.Add(entry);
            using var http = new System.Net.Http.HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.History.SelectedEntry = entry;

            Assert.Equal("one", vm.InputText);
            Assert.Equal("en_gb", vm.SourceSelected?.Iso);
            Assert.Equal("es", vm.TargetSelected?.Iso);
            Assert.Equal("English (UK) → Spanish", entry.Route);

            // the boxes name the languages that the next request uses
            var removed = new HistoryEntry { From = "nds", To = "nv", Source = "Moin", Output = "Yáʼátʼééh" };
            history.Add(removed);
            vm.History.SelectedEntry = removed;
            Assert.Equal("Yáʼátʼééh", vm.OutputText);
            Assert.Equal("auto", vm.SourceSelected?.Iso);
            Assert.Equal("ja", vm.TargetSelected?.Iso);
            // else alternatives in Japanese would be saved to it
            Assert.True(vm.IsStale);
            Assert.False(vm.ExtrasEnabled);
            vm.History.SelectedEntry = entry;
            Assert.False(vm.IsStale);
            Assert.True(vm.ExtrasEnabled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
