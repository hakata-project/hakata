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
    // the list of 1.5.0, without "und", which is not a language
    const string EarlierCodes = """
        ab ace ach aa af ak sq alz am ar ar_dz ar_eg ar_iq ar_jo ar_kw ar_lb ar_ly ar_ma ar_ps ar_qa ar_sa ar_sy
        ar_tn ar_ae an hy as av ae ava ay az ban bal bm bci ba eu btk bar be bem bn bn_bd bn_in bew bho bh bcl
        bi bs br bg my bua yue ca ceb ch ce chr ny zh zh_hk zh_mo zh_cn zh_sg zh_tw cu chk cv kw co cr crh hr
        hr_ba hr_hr cs da din dv doi dov nl nl_aw nl_be nl_cw nl_nl nl_sr dyu dz en en_au en_ca en_in en_ie
        en_nz en_ph en_sg en_za en_gb en_us eo et ee fo fj fil fi fon fr fr_be fr_ca fr_ci fr_fr fr_sn fr_ch fy
        fur ff gaa gl lg ka de de_at de_de de_li de_lu hac el kl gn gu ht ha haw he hz hil hi hi_fj hi_in ho hu
        hrx iba is io ig ilo id ia ie isv iu ik ga it it_it it_sm it_ch it_va jam ja jv cpe kn kr ks kk kha km
        ki rw rn ktu kv kg kok ko ko_kp ko_kr kj ku ckb sdh ky lo ltg la lv lij li lim ln lt lmo lu luo lb mk
        mad mai mak mg ms ms_bn ms_id ms_arab ms_my ms_sg ml mt gv mi mr mh mwr mo mn cnr nqo nhe na nv ndc ng
        new ne nd se ns no nb nn nus oc or oj om os pi pag pap ps fa fa_af fa_ir fa_tj pl pt pt_ao pt_br pt_cv
        pt_mz pt_pt pa qu qu_bo qu_ec qu_pe kek rom ro rm ru ru_by ru_kz ru_kg ru_ru se_fi se_no se_se sm sg sa
        sat sc sco gd sr sr_ba sr_sp sh st shn sn ii scn szl sd si ss sk sl so sb nr sma es es_ar es_bo es_cl
        es_co es_cr es_cu es_do es_ec es_sv es_gq es_gt es_hn es_mx es_ni es_pa es_py es_pe es_pr es_es es_uy
        es_ve su sus sx sw sv sv_fi sv_se gsw de_ch syr tl ty tg ta ta_in ta_my ta_sg ta_lk tt te tet th bo ti
        tiv tpi to ts tn tum tr tr_cy tr_tr tk tyv tw udm uk ur ur_in ur_pk ug uz ve vec vi vo vro wa war cy
        wo xh sah yi yo yua zap diq za zu
        """;

    [Fact]
    public void EveryEarlierLanguageCodeStillHasAName()
    {
        foreach (var code in EarlierCodes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var canonical = Languages.CanonicalIso(code);
            Assert.True(canonical is not null, code);
            Assert.Equal(canonical, Languages.CanonicalIso(canonical));
            Assert.NotEqual(code, Languages.NameOf(code));
        }
        Assert.Null(Languages.CanonicalIso("und"));
        Assert.Equal(Languages.All.Length, Languages.All.Select(l => l.Name).Distinct().Count());
        Assert.DoesNotContain(Languages.All, l => Languages.IsUnlisted(l.Iso));
    }

    [Theory]
    [InlineData("es_ar", "es")]
    [InlineData("ES_AR ", "es")]
    [InlineData("de_ch", "de")]
    [InlineData("en_au", "en_gb")]
    [InlineData("en_ca", "en")]
    [InlineData("pt_ao", "pt_pt")]
    [InlineData("zh_hk", "zh_tw")]
    [InlineData("zh_sg", "zh_cn")]
    [InlineData("se_fi", "se")]
    [InlineData("nb", "no")]
    [InlineData("fil", "tl")]
    [InlineData("ns", "nso")]
    [InlineData("mo", "ro")]
    [InlineData("ms_arab", "ms_arab")]
    [InlineData("nv", "nv")]
    [InlineData("pt_br", "pt_br")]
    [InlineData("klingon", null)]
    [InlineData("auto", null)]
    [InlineData("*", null)]
    public void AnEarlierLanguageCodeIsReplacedByTheOneInUse(string code, string? expected) =>
        Assert.Equal(expected, Languages.CanonicalIso(code));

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
            FavoriteLanguages = ["es_mx", "nv", "es_ar", "ns"],
            LanguageRouteRules =
            [
                new LanguageRouteRule { SourceIso = "fr_be", TargetIso = "pt_ao" },
                new LanguageRouteRule { SourceIso = "*", TargetIso = "nv" },
            ],
        };
        settings.Options.Glossary.Add(new GlossaryEntry { Source = "a", Target = "b", From = "en_ie", To = "es_ar" });
        SettingsService.Normalize(settings);

        Assert.Equal("de", settings.SourceLang);
        Assert.Equal("es", settings.TargetLang);
        Assert.Equal("en_gb", settings.QuickTranslateTargetLang);
        Assert.Equal("no", settings.QuickTranslateFallbackLang);
        Assert.Equal(["es", "nv", "nso"], settings.FavoriteLanguages);
        Assert.Equal([("fr", "pt_pt"), ("*", "nv")], settings.LanguageRouteRules.Select(r => (r.SourceIso, r.TargetIso)));
        Assert.True(settings.Options.Glossary[0] is { From: "en_gb", To: "es" });

        var imported = Assert.Single(GlossaryTransfer.ParseNewEntries("""[{"Source":"a","Target":"b","From":"nb","To":"zh_hk"}]""", []));
        Assert.Equal(("no", "zh_tw"), (imported.From, imported.To));
    }

    [Fact]
    public void AnUnlistedLanguageIsOfferedOnlyToThoseWhoUseIt()
    {
        Assert.DoesNotContain(LanguageCatalog.Build([], includeAuto: false, new AppSettings()), l => l.Iso == "nv");

        AppSettings[] users =
        [
            new() { TargetLang = "nv" },
            new() { SourceLang = "nv" },
            new() { QuickTranslateTargetLang = "nv" },
            new() { QuickTranslateFallbackLang = "nv" },
            new() { FavoriteLanguages = ["nv"] },
            new() { LanguageRouteRules = [new LanguageRouteRule { SourceIso = "*", TargetIso = "nv" }] },
        ];
        foreach (var settings in users)
        {
            var item = Assert.Single(LanguageCatalog.Build([], includeAuto: false, settings), l => l.Iso == "nv");
            Assert.Equal("Navajo", item.Name);
        }
        Assert.Contains(LanguageCatalog.Build([new HistoryEntry { To = "nv" }], includeAuto: false), l => l.Iso == "nv");
        // a source may be only a wrong guess
        Assert.DoesNotContain(LanguageCatalog.Build([new HistoryEntry { From = "kw", To = "en" }], includeAuto: false), l => l.Iso == "kw");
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
    public void AnUnlistedLanguageStaysChosenInEveryWindow()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" }],
            TargetLang = "nv",
            QuickTranslateTargetLang = "wa",
            LanguageRouteRules = [new LanguageRouteRule { SourceIso = "fr", TargetIso = "nds" }],
        };
        var service = new SettingsService(settings);
        using var http = new System.Net.Http.HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var main = new TranslateViewModel(service, history, coordinator, provider, new FakeRecorder(), new FakePlayer());
        using var quick = new QuickTranslateViewModel(service, coordinator);
        var settingsVm = new SettingsViewModel(service);

        Assert.Equal("nv", main.TargetSelected?.Iso);
        Assert.Equal("wa", quick.TargetSelected?.Iso);
        Assert.Equal("wa", settingsVm.SelectedQuickTargetLang.Iso);
        Assert.Equal("nds", Assert.Single(settingsVm.BuildLanguageRouteRules()).TargetIso);
        Assert.Contains(settingsVm.Glossary.RuleLanguages, l => l.Iso == "nv");
    }

    [Fact]
    public void AnUnlistedLanguageStaysChosenWithoutItsStar()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = "https://p.example.com/v1", ApiKey = "k", Model = "m" }],
            TargetLang = "en",
            FavoriteLanguages = ["ja", "nv"],
        };
        var service = new SettingsService(settings);
        using var http = new System.Net.Http.HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var history = new History();
        using var coordinator = new TranslationCoordinator(provider, settings, history);
        using var main = new TranslateViewModel(service, history, coordinator, provider, new FakeRecorder(), new FakePlayer());
        using var quick = new QuickTranslateViewModel(service, coordinator);
        main.TargetSelected = main.TargetLanguages.First(l => l.Iso == "nv");
        quick.TargetSelected = quick.TargetLanguages.First(l => l.Iso == "nv");

        service.ToggleFavoriteLanguage("nv", report: null, out _);

        Assert.DoesNotContain(main.TargetLanguages, l => l.Iso == "nv");
        Assert.DoesNotContain(quick.TargetLanguages, l => l.Iso == "nv");
        Assert.Equal("nv", main.TargetSelected?.Iso);
        Assert.Equal("nv", quick.TargetSelected?.Iso);
    }

    [Fact]
    public void AGuessedUnlistedSourceInHistoryIsNotPickedAsTheTarget()
    {
        HistoryEntry[] history = [new() { From = "nds", To = "ru" }, new() { From = "de", To = "ru" }];
        Assert.Equal("de", LocalLanguageDetector.ResolveSmartTarget("ru", "ru", new AppSettings { TargetLang = "ru" }, history));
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

            // an earlier version detected Low German, which the list no longer has
            var detected = new HistoryEntry { From = "nds", To = "en", Source = "Moin", Output = "Hello" };
            history.Add(detected);
            vm.History.SelectedEntry = detected;
            Assert.Equal("nds", vm.SourceSelected?.Iso);
            Assert.True(vm.SwapCommand.CanExecute(null));
            vm.SwapCommand.Execute(null);
            Assert.Equal("nds", vm.TargetSelected?.Iso);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
