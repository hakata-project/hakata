using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Xunit;

namespace Hakata;

public partial class SelfTest
{
    [Theory]
    // Latin with and without diacritics
    [InlineData("How are you doing today, my friend?", "en")]
    [InlineData("Hello, thank you for your help with this project.", "en")]
    [InlineData("Wie geht es dir heute? Ich bin sehr gut.", "de")]
    [InlineData("Das ist nicht möglich, aber wir können es versuchen.", "de")]
    [InlineData("Bonjour, comment allez-vous aujourd'hui ? Merci beaucoup.", "fr")]
    [InlineData("C'est une très bonne idée pour le projet.", "fr")]
    [InlineData("Buenos días, ¿cómo estás hoy? Muchas gracias amigo.", "es")]
    [InlineData("Para hacer esto con más cuidado, tengo que pensar.", "es")]
    [InlineData("Olá, tudo bem? Muito obrigado pela sua ajuda hoje.", "pt")]
    [InlineData("Não posso fazer isso agora, mas vou tentar amanhã.", "pt")]
    [InlineData("Ciao, come stai oggi? Grazie mille per il tuo aiuto.", "it")]
    [InlineData("Questo è molto importante per tutti noi.", "it")]
    [InlineData("Hoe gaat het met jou vandaag? Bedankt voor je hulp.", "nl")]
    [InlineData("Dit is niet wat ik had verwacht voor het project.", "nl")]
    [InlineData("Cześć, jak się masz? Dziękuję bardzo za pomoc.", "pl")]
    [InlineData("To jest bardzo dobre rozwiązanie dla nas wszystkich.", "pl")]
    [InlineData("Ahoj, jak se máš? Děkuji moc za pomoc.", "cs")]
    [InlineData("Ahoj, ako sa máš? Ďakujem veľmi pekne za pomoc.", "sk")]
    [InlineData("Merhaba, nasılsın? Yardımın için çok teşekkür ederim.", "tr")]
    [InlineData("Bună ziua, ce mai faci? Mulțumesc foarte mult pentru ajutor.", "ro")]
    [InlineData("Szia, hogy vagy? Köszönöm szépen a segítséget.", "hu")]
    [InlineData("Hei, mitä kuuluu? Kiitos paljon avusta tänään.", "fi")]
    [InlineData("Hej, hur mår du idag? Tack så mycket för hjälpen.", "sv")]
    [InlineData("Hej, hvordan har du det? Mange tak for hjælpen.", "da")]
    [InlineData("Hei, hvordan har du det i dag? Tusen takk for hjelpen.", "no")]
    [InlineData("Halo, apa kabar? Terima kasih banyak untuk bantuan anda.", "id")]
    [InlineData("Xin chào, bạn có khỏe không? Cảm ơn bạn rất nhiều.", "vi")]
    // Cyrillic (including phrases WITHOUT exclusive letters like ы/э/ё/ї)
    [InlineData("Привет, как дела? Спасибо за помощь!", "ru")]
    [InlineData("Это очень хорошо, что вы можете сделать это сегодня.", "ru")]
    [InlineData("Привіт, як справи? Дуже дякую за допомогу!", "uk")]
    [InlineData("Прывітанне, як справы? Вялікі дзякуй за дапамогу!", "be")]
    [InlineData("Здравей, как си днес? Благодаря много за помощта!", "bg")]
    [InlineData("Здраво, како си данас? Хвала пуно на помоћи!", "sr")]
    // Arabic script
    [InlineData("مرحبا، كيف حالك اليوم؟ شكرا جزيلا على المساعدة.", "ar")]
    [InlineData("سلام، حال شما چطور است؟ خیلی ممنون از کمک شما.", "fa")]
    [InlineData("سلام، آپ کیسے ہیں؟ آپ کی مدد کا بہت شکریہ۔", "ur")]
    // Unique scripts
    [InlineData("こんにちは、元気ですか？", "ja")]
    [InlineData("TypeScriptのUIを少し直してからGitHubにPull Requestを出したい", "ja")]
    [InlineData("Проверил API и SDK в VS Code на Windows 11 через PowerShell", "ru")]
    [InlineData("안녕하세요, 오늘 기분이 어때요?", "ko")]
    [InlineData("你好，你今天怎么样？", "zh")]
    [InlineData("Γεια σου, τι κάνεις σήμερα;", "el")]
    [InlineData("שלום, מה שלומך היום?", "he")]
    [InlineData("สวัสดีครับ วันนี้เป็นอย่างไรบ้าง", "th")]
    [InlineData("नमस्ते, आज आप कैसे हैं?", "hi")]
    [InlineData("გამარჯობა, როგორ ხარ დღეს?", "ka")]
    [InlineData("Բարև ձեզ, ինչպես եք այսօր:", "hy")]
    // Short phrases without special diacritics / exclusive letters
    [InlineData("wie geht es", "de")]
    [InlineData("comment allez vous", "fr")]
    [InlineData("muchas gracias amigo", "es")]
    [InlineData("muito obrigado amigo", "pt")]
    [InlineData("grazie mille amico", "it")]
    [InlineData("dank je wel", "nl")]
    [InlineData("terima kasih banyak", "id")]
    [InlineData("привет как дела", "ru")]
    [InlineData("дякую за допомогу", "uk")]
    [InlineData("благодаря много", "bg")]
    [InlineData("хвала пуно", "sr")]
    [InlineData("Xin chào, tôi là sinh viên", "vi")]
    [InlineData("¿Qué?", "es")]
    // a greeting is the whole text more often than not
    [InlineData("hello", "en")]
    [InlineData("Thanks!", "en")]
    [InlineData("Привет", "ru")]
    [InlineData("Спасибо!", "ru")]
    [InlineData("Bonjour !", "fr")]
    [InlineData("hola", "es")]
    [InlineData("Merhaba!", "tr")]
    [InlineData("Danke!", "de")]
    [InlineData("مرحبا", "ar")]
    [InlineData("İstanbul çok güzel", "tr")]
    public void LocalLanguageDetectorIdentifiesMajorLanguagesWithoutTokens(string text, string expectedIso)
    {
        var result = LocalLanguageDetector.Detect(text);

        Assert.NotNull(result);
        Assert.Equal(expectedIso, result.Iso);
        Assert.InRange(result.Confidence, 0.55, 1.0);
    }

    [Fact]
    public void LocalLanguageDetectorIgnoresUrlsAndReturnsNullWhenAmbiguous()
    {
        Assert.Null(LocalLanguageDetector.Detect(""));
        Assert.Null(LocalLanguageDetector.Detect("   "));
        Assert.Null(LocalLanguageDetector.Detect("1234567890"));
        Assert.Null(LocalLanguageDetector.Detect("https://example.com/docs/english/path"));
        Assert.Null(LocalLanguageDetector.Detect("ok"));
        Assert.Null(LocalLanguageDetector.Detect("bank"));
        Assert.Null(LocalLanguageDetector.Detect("TypeScript GitHub Pull Request Docker"));
        Assert.Null(LocalLanguageDetector.Detect("iPhone 17 Pro Max"));
        Assert.Null(LocalLanguageDetector.Detect("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"));
        Assert.Null(LocalLanguageDetector.Detect("123 kx_16C7e42F292c6912E7710c838347Ae178B4a"));

        var withUrl = LocalLanguageDetector.Detect("https://example.com/en/docs Привет, как дела? Спасибо!");
        Assert.NotNull(withUrl);
        Assert.Equal("ru", withUrl.Iso);
    }

    [Fact]
    public void LocalLanguageDetectorFlagsIncompatibleScripts()
    {
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Привет, как дела", "ja"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Привет, как дела", "en"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Hello world", "ru"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Hello world", "ja"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("こんにちは", "en"));

        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Привет, как дела", "ru"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("こんにちは", "ja"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Hello world", "en_us"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Привет, как дела", "auto"));
    }

    [Fact]
    public void LocalLanguageDetectorCheckScriptAndDetectCombinesMismatchAndDetection()
    {
        Assert.False(LocalLanguageDetector.CheckScriptAndDetect("Hello world today", "en", out var compatibleDet));
        Assert.Null(compatibleDet);

        Assert.True(LocalLanguageDetector.CheckScriptAndDetect("Привет, как дела? Спасибо!", "en", out var ruDet));
        Assert.NotNull(ruDet);
        Assert.Equal("ru", ruDet.Iso);

        Assert.True(LocalLanguageDetector.CheckScriptAndDetect("How are you doing today, my friend?", "ru", out var enDet));
        Assert.NotNull(enDet);
        Assert.Equal("en", enDet.Iso);

        // Chat log with Japanese usernames and predominantly Russian body must detect Russian, not Japanese.
        const string chatLog =
            "[10:15 AM] ユーザー太郎: Привет, как дела? Сегодня отличная погода и всё работает как надо.\n" +
            "[10:18 AM] 青空花子 [MOD]: Да, всё в порядке — уже проверили сборку и все тесты прошли успешно.";
        var chatDet = LocalLanguageDetector.Detect(chatLog);
        Assert.NotNull(chatDet);
        Assert.Equal("ru", chatDet.Iso);
        Assert.True(LocalLanguageDetector.CheckScriptAndDetect(chatLog, "ja", out var mismatchChatDet));
        Assert.NotNull(mismatchChatDet);
        Assert.Equal("ru", mismatchChatDet.Iso);

        // Minority Japanese/Korean username inside English or Russian prose must not hijack detection,
        // and non-Latin usernames must not trigger the Latin-diacritics penalty against English.
        Assert.Equal("en", LocalLanguageDetector.Detect("[10:15 AM] ユーザー太郎: The build succeeded and all tests passed without any errors.")?.Iso);
        Assert.Equal("en", LocalLanguageDetector.Detect("ユーザー: Hello, how are you?")?.Iso);
        Assert.Equal("ru", LocalLanguageDetector.Detect("[10:15 AM] 김철수: Привет, как дела сегодня? Надеюсь, всё хорошо!")?.Iso);

        // Parenthesized/quoted URLs do not leak English path segments into detection.
        Assert.Equal("ru", LocalLanguageDetector.Detect("(https://example.com/english/documentation/reference/guide) Привет, как дела?")?.Iso);

        // Japanese text containing kanji + kana is incompatible with Chinese ("zh").
        Assert.True(LocalLanguageDetector.CheckScriptAndDetect("今日は東京へ行きます。天気はとてもいいですね。", "zh", out var jaOverZh));
        Assert.NotNull(jaOverZh);
        Assert.Equal("ja", jaOverZh.Iso);

        // Balanced mixed-script text defers to LLM detection instead of guessing.
        Assert.Null(LocalLanguageDetector.Detect("[10:18 AM] ユーザー青空花子です: Привет мир"));
    }

    [Fact]
    public void LocalLanguageDetectorAllocatesZeroBytesOnHotPaths()
    {
        const string enSample = "How are you doing today, my friend? Thank you for your help with this project.";
        const string urlSample = "https://example.com/docs/path Привет, как дела? Спасибо большое за помощь!";
        const string jaSample = "こんにちは、元気ですか？今日はいい天気ですね。";
        const string jaUrlSample = "https://zh.wikipedia.org/wiki/电脑 将来を見据えて計画を立てています。";
        const string zhSample = "我的电脑出了故障，必须重新安装操作系统和驱动程序。";
        const string markupSample = "<a title=\"a > b\" href=\"https://example.com/en/docs\" download>Bitte lesen Sie das <b>[Handbuch](/en/guide)</b> heute.</a>";
        const string inlineMixedSample = "Пожалуйста, проверьте логи. Please <b>check</b> [the](/a) [logs](/b) now.";
        const string vocalizedArSample = "مَرْحَبًا، كَيْفَ حَالُكَ اليَوْمَ؟ شُكْرًا جَزِيلًا عَلَى المُسَاعَدَةِ.";

        // Warm up static ctor and JIT.
        Assert.Equal("en", LocalLanguageDetector.DetectUnambiguous(enSample));
        Assert.Equal("ru", LocalLanguageDetector.DetectUnambiguous(urlSample));
        Assert.Equal("ja", LocalLanguageDetector.DetectUnambiguous(jaSample));
        Assert.Equal("ja", LocalLanguageDetector.DetectUnambiguous(jaUrlSample));
        Assert.Equal("zh", LocalLanguageDetector.DetectUnambiguous(zhSample));
        Assert.Equal("de", LocalLanguageDetector.DetectUnambiguous(markupSample));
        Assert.Equal("ru", LocalLanguageDetector.DetectUnambiguous(inlineMixedSample));
        Assert.Equal("ar", LocalLanguageDetector.DetectUnambiguous(vocalizedArSample));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible(enSample, "en"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible(zhSample, "zh-CN"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Салом, чӣ хел шумо?", "fa-TJ"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Zdravo, kako si?", "sr-Latn-RS"));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var r1 = LocalLanguageDetector.DetectUnambiguous(enSample);
        var r2 = LocalLanguageDetector.DetectUnambiguous(urlSample);
        var r3 = LocalLanguageDetector.DetectUnambiguous(jaSample);
        var r3Url = LocalLanguageDetector.DetectUnambiguous(jaUrlSample);
        var r4 = LocalLanguageDetector.DetectUnambiguous(zhSample);
        var r5 = LocalLanguageDetector.DetectUnambiguous(markupSample);
        var r5Mixed = LocalLanguageDetector.DetectUnambiguous(inlineMixedSample);
        var r6 = LocalLanguageDetector.DetectUnambiguous(vocalizedArSample);
        var incompatible = LocalLanguageDetector.IsScriptIncompatible(enSample, "en");
        var incompatibleZh = LocalLanguageDetector.IsScriptIncompatible(zhSample, "zh-CN");
        var incompatibleTg = LocalLanguageDetector.IsScriptIncompatible("Салом, чӣ хел шумо?", "fa-TJ");
        var incompatibleSr = LocalLanguageDetector.IsScriptIncompatible("Zdravo, kako si?", "sr-Latn-RS");
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal("en", r1);
        Assert.Equal("ru", r2);
        Assert.Equal("ja", r3);
        Assert.Equal("ja", r3Url);
        Assert.Equal("zh", r4);
        Assert.Equal("de", r5);
        Assert.Equal("ru", r5Mixed);
        Assert.Equal("ar", r6);
        Assert.False(incompatible);
        Assert.False(incompatibleZh);
        Assert.False(incompatibleTg);
        Assert.False(incompatibleSr);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void LocalLanguageDetector_RecognizesTurkishCapitalDottedI()
    {
        var det = LocalLanguageDetector.Detect("İstanbul çok güzel");
        Assert.NotNull(det);
        Assert.Equal("tr", det!.Iso);
    }

    [Fact]
    public void LocalLanguageDetectorSharedScriptsDeferToLlmAndDualScriptsDoNotMismatch()
    {
        // Shared scripts (Devanagari, Hebrew, Bengali, Ethiopic) must stay below 0.80 so preflight defers
        // minority languages (Marathi, Nepali, Yiddish, Assamese, Tigrinya) to LLM detection instead of locking to 1.0.
        var dev = LocalLanguageDetector.Detect("तुम्ही कसे आहात? आज हवामान छान आहे.");
        Assert.NotNull(dev);
        Assert.True(dev!.Confidence < 0.80);
        var marathiPreflight = TranslationRouteResolver.ResolvePreflight(
            new AppSettings(), "तुम्ही कसे आहात? आज हवामान छान आहे.", "auto", "hi", isQuickTranslate: false, allowRouteRule: false);
        Assert.Equal("auto", marathiPreflight.From);
        Assert.Null(marathiPreflight.SameLanguageIso);

        var heb = LocalLanguageDetector.Detect("אַ גוטן טאָג, ווי גייט עס דיר היינט?");
        Assert.NotNull(heb);
        Assert.True(heb!.Confidence < 0.80);
        var yiddishPreflight = TranslationRouteResolver.ResolvePreflight(
            new AppSettings(), "אַ גוטן טאָג, ווי גייט עס דיר היינט?", "auto", "he", isQuickTranslate: false, allowRouteRule: false);
        Assert.Equal("auto", yiddishPreflight.From);
        Assert.Null(yiddishPreflight.SameLanguageIso);

        // Divehi (Thaana), Kurmanji Kurdish (Latin), Latin Serbian, and Latin Uzbek must not falsely mismatch.
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("އައްސަލާމު ޢަލައިކުމް ކިހިނެއްތަ", "dv"));
        Assert.Equal("dv", LocalLanguageDetector.DetectUnambiguous("އައްސަލާމު ޢަލައިކުމް ކިހިނެއްތަ"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Silav, tu çawa yî îro?", "ku"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Zdravo, kako si danas? Hvala puno!", "sr"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Salom, bugun qalaysiz? Katta rahmat!", "uz"));
    }

    [Fact]
    public void LocalLanguageDetectorCapsShortPureHanConfidenceBelowAutoRouteThreshold()
    {
        var kanji = LocalLanguageDetector.Detect("設定画面");
        Assert.NotNull(kanji);
        Assert.Equal("zh", kanji.Iso);
        Assert.True(kanji.Confidence < 0.75, $"Short pure-Han compound should defer to LLM (got {kanji.Confidence})");

        var longChinese = LocalLanguageDetector.Detect("今天天气非常好，我们一起去公园散步然后吃午饭吧");
        Assert.NotNull(longChinese);
        Assert.Equal("zh", longChinese.Iso);
        Assert.True(longChinese.Confidence >= 0.9);
    }

    [Theory]
    [InlineData("Včera jsem dlouho hledal klíče od bytu a nakonec jsem je našel v kapse kabátu. Sousedka se mi smála, protože se jí to stalo minulý týden také. Příště je budu dávat na poličku u dveří.", "cs")]
    [InlineData("Včera som dlho hľadal kľúče od bytu a nakoniec som ich našiel vo vrecku kabáta. Susedka sa mi smiala, pretože sa jej to stalo minulý týždeň tiež. Nabudúce ich budem dávať na poličku pri dverách.", "sk")]
    [InlineData("I går ledte jeg længe efter nøglerne til lejligheden, og til sidst fandt jeg dem i jakkelommen. Naboen grinede ad mig, fordi det samme skete for hende i sidste uge. Næste gang lægger jeg dem på hylden ved døren.", "da")]
    [InlineData("I går lette jeg lenge etter nøklene til leiligheten, og til slutt fant jeg dem i jakkelommen. Naboen lo av meg, fordi det samme skjedde med henne forrige uke. Neste gang legger jeg dem på hyllen ved døren.", "no")]
    [InlineData("Tegnap sokáig kerestem a lakás kulcsait, és végül a kabátom zsebében találtam meg őket. A szomszéd nevetett rajtam, mert múlt héten vele is ez történt. Legközelebb az ajtó melletti polcra teszem.", "hu")]
    [InlineData("Eilen etsin pitkään asunnon avaimia ja lopulta löysin ne takin taskusta. Naapuri nauroi minulle, koska hänelle kävi samoin viime viikolla. Ensi kerralla laitan ne hyllylle oven viereen.", "fi")]
    [InlineData("Учора я довго шукав ключі від квартири і врешті знайшов їх у кишені пальта. Сусідка сміялася з мене, бо минулого тижня з нею сталося те саме. Наступного разу кластиму їх на полицю біля дверей.", "uk")]
    [InlineData("Вчера дълго търсих ключовете от апартамента и накрая ги намерих в джоба на палтото. Съседката ми се смееше, защото миналата седмица ѝ се случи същото. Следващия път ще ги оставям на рафта до вратата.", "bg")]
    [InlineData("Ayer estuve mucho tiempo buscando las llaves del piso y al final las encontré en el bolsillo del abrigo. La vecina se rio de mí, porque la semana pasada le pasó lo mismo.", "es")]
    // languages the detector used to take for their neighbours
    [InlineData("Dje kërkova gjatë çelësat e shtëpisë dhe në fund i gjeta në xhepin e palltos. Fqinja qeshi me mua, sepse edhe asaj i ndodhi e njëjta gjë javën e kaluar.", "sq")]
    [InlineData("Өчигдөр би байрныхаа түлхүүрийг удаан хайсан, эцэст нь пальтоныхоо халааснаас олсон. Хөрш маань намайг шоолж инээсэн, учир нь өнгөрсөн долоо хоногт түүнд ч бас ийм зүйл тохиолдсон.", "mn")]
    [InlineData("Dünən mənzilin açarlarını uzun müddət axtardım və axırda onları paltomun cibində tapdım. Qonşum mənə güldü, çünki keçən həftə onun da başına eyni şey gəlmişdi.", "az")]
    public void LocalLanguageDetectorIsConfidentAboutACleanText(string text, string expectedIso)
    {
        var result = LocalLanguageDetector.Detect(text);

        Assert.NotNull(result);
        Assert.Equal(expectedIso, result.Iso);
        Assert.True(result.Confidence >= 0.80, $"A clean text should not need the paid request (got {result.Confidence})");
    }

    [Theory]
    // the official languages of Europe that the checks above leave out, and Swiss German
    [InlineData("Õhtuti jalutame koeraga mööda metsarada koduni.", "et")]
    [InlineData("Vakariņās ēdām krējumā sautētas sēnes ar jaunajiem kartupeļiem.", "lv")]
    [InlineData("Vakarais su šunimi vaikštinėjame miško takeliu.", "lt")]
    [InlineData("Včeraj smo se dolgo sprehajali ob reki in se pogovarjali.", "sl")]
    [InlineData("Nesër në mëngjes do të shkojmë së bashku në treg.", "sq")]
    [InlineData("Библиотекарката ми препорача возбудлив историски роман.", "mk")]
    [InlineData("Við ætlum að ganga upp á fjallið á morgun ef veðrið leyfir.", "is")]
    [InlineData("Tá an aimsir go hálainn inniu, rachaimid ag siúl cois farraige.", "ga")]
    [InlineData("Għada filgħodu se mmorru flimkien nixtru l-ħobż mill-furnar.", "mt")]
    [InlineData("Demà al matí anirem tots junts a comprar al mercat del poble.", "ca")]
    [InlineData("Onte pola tarde estivemos paseando xuntos pola beira do río.", "gl")]
    [InlineData("Bihar goizean elkarrekin joango gara herriko azokara erostera.", "eu")]
    [InlineData("Mae'r tywydd yn braf heddiw, felly awn ni am dro i'r mynydd.", "cy")]
    [InlineData("Muer de Moien gi mir zesummen an d'Stad fir Brout ze kafen.", "lb")]
    [InlineData("Mir gönd hüt Abig zäme go ässe, chunsch au mit?", "gsw")]
    public void LocalLanguageDetectorIsConfidentAboutTheLanguagesOfEurope(string text, string expectedIso)
    {
        var result = LocalLanguageDetector.Detect(text);

        Assert.NotNull(result);
        Assert.Equal(expectedIso, result.Iso);
        Assert.True(result.Confidence >= 0.80, $"A clean text should not need the paid request (got {result.Confidence})");
    }

    [Theory]
    // everyday phrases that a table or a greeting of a small relative can easily put in doubt
    [InlineData("Come stai?", "it")]
    [InlineData("Wie geht's?", "de")]
    [InlineData("Takk", "no")]
    [InlineData("Vielen Dank", "de")] // Dutch has both words too
    public void LocalLanguageDetectorKnowsAnEverydayPhrase(string text, string expectedIso)
    {
        var result = LocalLanguageDetector.Detect(text);

        Assert.NotNull(result);
        Assert.Equal(expectedIso, result.Iso);
        Assert.True(result.Confidence >= 0.75, $"got {result.Confidence}");
    }

    [Theory]
    [InlineData("Oprostite!")] // Croatian as well as Slovenian
    [InlineData("Oprostite, govorite li engleski?")] // Croatian
    [InlineData("Prosim")] // Czech without its accent as well as Slovenian
    public void LocalLanguageDetectorDoesNotTakeAPhraseOfAnotherLanguageForSlovenian(string text)
    {
        var result = LocalLanguageDetector.Detect(text);

        Assert.False(result is { Iso: "sl", Confidence: >= 0.75 }, $"got {result?.Confidence}");
    }

    [Theory]
    [InlineData("Pourquoi ça ne marche pas ?")]
    [InlineData("Dlaczego to nie działa?")]
    [InlineData("Почему это не работает?")]
    [InlineData("Hvorfor virker det ikke?")] // close to a relative, but far from the English of the code
    [InlineData("Kenapa ini tidak berfungsi?")]
    [InlineData("Zakaj to ne deluje?")]
    [InlineData("Hvorfor fungerer ikke dette?")]
    [InlineData("Hallo Herr Meyer, der Dienst startet nach dem Update nicht mehr. Bitte prüfen Sie die Einstellungen und senden Sie mir das Ergebnis bis morgen.")]
    public void LocalLanguageDetectorAsksTheModelAboutCodeWithAMessage(string message)
    {
        var code = string.Join('\n', Enumerable.Range(1, 14)
            .Select(i => $"public static int Handler{i}(Request request) {{ return request.Items.Count + {i}; }}"));
        var longCode = string.Join('\n', Enumerable.Repeat(code, 20));

        foreach (var text in new[] { $"{code}\n\n{message}", $"{message}\n\n{code}", $"{code}\n{message}\n{code}" })
            Assert.True(LocalLanguageDetector.Detect(text) is null or { Confidence: < 0.75 }, text);

        // of a long text not everything is read, but its end always is
        Assert.True(LocalLanguageDetector.Detect($"{longCode}\n\n{message}") is null or { Confidence: < 0.75 });
    }

    [Theory]
    [InlineData("Mwaramutse, amakuru yawe? Ndashaka kumenya igihe inama izatangirira ejo mu gitondo. Murakoze cyane ku bufasha bwanyu.")] // Kinyarwanda
    [InlineData("Moni, muli bwanji? Ndikufuna kudziwa nthawi imene msonkhano udzayambe mawa m'mawa. Zikomo kwambiri chifukwa cha thandizo lanu.")] // Chichewa
    [InlineData("Bhai kal office aana hai kya? Mujhe aapse kuch zaroori baat karni hai, please time batao.")] // Hindi in Latin letters
    public void LocalLanguageDetectorIsNotSureAboutALanguageItDoesNotKnow(string text)
    {
        Assert.True(LocalLanguageDetector.Detect(text) is null or { Confidence: < 0.75 });
    }

    [Theory]
    [InlineData("tak")] // "yes" in Polish, "so" in Czech, "thanks" in Danish
    [InlineData("السلام علیکم")] // Urdu and Persian as well as Arabic
    public void LocalLanguageDetectorIsNotSureAboutAGreetingOfSeveralLanguages(string text)
    {
        Assert.True(LocalLanguageDetector.Detect(text) is null or { Confidence: < 0.75 });
    }

    [Theory]
    [InlineData("Jučer sam dugo tražio ključeve od stana i na kraju sam ih našao u džepu kaputa. Susjeda mi se smijala, jer se i njoj prošli tjedan dogodilo isto.")]
    [InlineData("Juče sam dugo tražio ključeve od stana i na kraju sam ih našao u džepu kaputa. Komšinica mi se smejala, jer se i njoj prošle nedelje desilo isto.")]
    [InlineData("Poslije posla ćemo svratiti u čaršiju na kahvu, ako ne bude padala kiša.")] // Bosnian
    public void LocalLanguageDetectorAsksTheModelToTellCroatianFromLatinSerbian(string text)
    {
        Assert.True(LocalLanguageDetector.Detect(text) is { Confidence: < 0.75 });
    }

    [Fact]
    public void LocalLanguageDetectorDoesNotTakeOneForeignNameForTheLanguage()
    {
        Assert.Equal("en", LocalLanguageDetector.Detect("Please ask Nguyễn Văn Thọ about the report, he has the final numbers.")?.Iso);
    }

    [Fact]
    public void LocalLanguageDetectorIsSurerAboutALanguageOfTheUser()
    {
        const string czech = "Dobrý den, mám dotaz"; // Slovak is close behind
        var plain = LocalLanguageDetector.Detect(czech);
        Assert.Equal("cs", plain?.Iso);
        Assert.True(plain!.Confidence < 0.80, $"got {plain.Confidence}");

        var own = LocalLanguageDetector.Detect(czech, new HashSet<string> { "cs" });
        Assert.Equal("cs", own?.Iso);
        Assert.True(own!.Confidence >= 0.80, $"got {own.Confidence}");

        // a rival that the user works with too is as likely as before
        Assert.True(LocalLanguageDetector.Detect(czech, new HashSet<string> { "cs", "sk" })!.Confidence < 0.80);
        Assert.Equal(plain, LocalLanguageDetector.Detect(czech, new HashSet<string> { "sk", "de" }));

        var all = Languages.All.Select(l => l.Iso).ToHashSet();
        Assert.Null(LocalLanguageDetector.Detect("iPhone 17 Pro Max", all));
        // English, so every rival is one that the user does not work with
        Assert.Null(LocalLanguageDetector.Detect("TypeScript GitHub Pull Request Docker", new HashSet<string> { "en" }));
        const string croatian = "Jučer sam dugo tražio ključeve od stana i na kraju sam ih našao u džepu kaputa.";
        Assert.True(LocalLanguageDetector.Detect(croatian, new HashSet<string> { "hr" }) is { Confidence: < 0.75 });
    }

    [Fact]
    public void OwnLanguagesAreThoseOfTheSettingsAndThoseThatHistoryHasTwice()
    {
        var settings = new AppSettings { TargetLang = "de", QuickTranslateTargetLang = "pt_br", FavoriteLanguages = ["fil"] };
        var history = new[]
        {
            new HistoryEntry { From = "cs", To = "fr", Source = "Ahoj" },
            new HistoryEntry { From = "cs", To = "sr", Source = "Díky" },
            new HistoryEntry { From = "it", To = "it", Source = "Ciao" },
            // the same text again says nothing new: it can have been detected wrongly both times
            new HistoryEntry { From = "nl", To = "de", Source = "Hoi" },
            new HistoryEntry { From = "nl", To = "de", Source = "Hoi" },
        };

        var own = LanguageCatalog.OwnLanguages(settings, history);

        Assert.Equal(["cs", "de", "pt", "tl"], own.Order());

        own = LanguageCatalog.OwnLanguages(settings, [.. history, new HistoryEntry { From = "sr", To = "fr", Source = "Zdravo" }]);

        Assert.Equal(["cs", "de", "fr", "hr", "pt", "sr", "tl"], own.Order());
    }

    [Fact]
    public void TheUsersLanguagesDoNotDecideThatATextNeedsNoTranslation()
    {
        const string norwegian = "Betalingsmåtene dine i Google Pay"; // close to Danish, which the user works with
        var own = new HashSet<string> { "da", "en", "ru" };
        PreflightRouteResult Preflight(string from, string to) => TranslationRouteResolver.ResolvePreflight(
            new AppSettings(), norwegian, from, to, isQuickTranslate: false, allowRouteRule: false, ownLanguages: own);

        foreach (var from in new[] { "auto", "ru" }) // "ru": another script is selected than the text is in
        {
            var intoDanish = Preflight(from, "da");
            Assert.Equal("auto", intoDanish.From);
            Assert.Null(intoDanish.SameLanguageIso);
        }
        // into another language the user's Danish is still the likelier one
        Assert.Equal("da", Preflight("auto", "fr").From);
    }
    [Fact]
    public void LocalLanguageDetectorDoesNotCallALongTextMixedForOneLineWithLoanWords()
    {
        // alone "Account geïnitialiseerd" looks English, but it is not far from Dutch
        const string dutch =
            "Gisteren heb ik lang naar de sleutels van het appartement gezocht en uiteindelijk vond ik ze in mijn jaszak. " +
            "De buurvrouw lachte me uit, omdat haar vorige week hetzelfde was overkomen. " +
            "De volgende keer leg ik ze op de plank bij de deur.\nAccount geïnitialiseerd";

        var result = LocalLanguageDetector.Detect(dutch);

        Assert.Equal("nl", result?.Iso);
        Assert.True(result!.Confidence >= 0.80, $"got {result.Confidence}");
    }

    [Fact]
    public void LocalLanguageDetectorDoesNotCallBokmalAndNynorskMixed()
    {
        const string norwegian =
            "Jeg lette lenge etter nøklene til leiligheten i går, og til slutt fant jeg dem i jakkelommen. " +
            "Naboen lo av meg, fordi det samme skjedde med henne forrige uke.\n" +
            "Eg leita lenge etter nøklane til leilegheita i går, og til slutt fann eg dei i jakkelomma. " +
            "Naboen lo av meg, fordi det same hende med henne førre veka.";

        var result = LocalLanguageDetector.Detect(norwegian);

        Assert.Equal("no", result?.Iso);
        Assert.True(result!.Confidence >= 0.80, $"got {result.Confidence}");
    }

    [Theory]
    [InlineData("The deployment to production failed with a timeout exception on the database migration step. Надо откатить релиз и проверить конфиг.")]
    [InlineData("We need to update the configuration file before deploying to staging. Нам нужно обновить файл конфигурации перед выкладкой на стейджинг.")]
    [InlineData("Please review the pull request and check why the build pipeline failed on Windows runners after the latest commit. Проверь логи сборки.")]
    [InlineData("Hello world. Привет мир.")]
    [InlineData("public int Compute(int x) {\n    // Проверяем переполнение перед умножением\n    return checked(x * 2);\n}")]
    [InlineData("const retry = async (fn) => {\n  // リトライ回数の上限をチェックする\n  return await fn();\n};")]
    [InlineData("Use あ for testing")]
    [InlineData("The build failed on CI because the timeout was exceeded. テストが失敗しましたので確認してください。")]
    [InlineData("Please check the deployment logs on staging and verify the database connection. 서버 로그를 확인해 주세요.")]
    [InlineData("Please check the deployment logs on staging and verify the database connection. 请检查生产环境日志并确认数据库连接。")]
    [InlineData("Будь ласка, перевірте логи сервера перед запуском.\nامروز هوا در پارک خیلی خوب است.")]
    [InlineData("Please check the server logs before deploying.\nلطفاً قبل از انتشار، گزارش‌های سرور را بررسی کنید.")]
    [InlineData("The deployment to production failed with a timeout exception on the database migration step. يجب مراجعة السجلات الآن.")]
    [InlineData("Вчера приключихме всички тестове.\n今朝は元気ですか？")]
    [InlineData("어제 모든 테스트를 완료했습니다. Terminamos todos os testes ontem.")]
    [InlineData("Καλημέρα σας, πώς είστε σήμερα; Please check the server logs before deploying.")]
    [InlineData("result = compute + value + offset + length + status;\n// Проверяем переполнение перед умножением")]
    [InlineData("There are 5 errors — 2 warnings — 3 timeouts — 4 failures. Проверьте логи сборки.")]
    [InlineData("テストです。check logs")]
    [InlineData("今天公园的天气非常好。 今日は公園の天気がとてもいいですね。")]
    [InlineData("今天公园的天气非常好。 デプロイ前にサーバーログを確認してください。")]
    [InlineData("Пожалуйста, проверьте логи сервера перед запуском.\n你今天早上好吗？")]
    [InlineData("لطفاً قبل از انتشار، گزارش‌های سرور را بررسی کنید.\n今朝は元気ですか？")]
    public void LocalLanguageDetectorDefersCrossScriptMixedTextsToModel(string text)
    {
        var result = LocalLanguageDetector.Detect(text);
        Assert.True(result is null or { Confidence: < 0.75 }, $"Expected null or <0.75, got {result} for: {text}");
    }

    [Fact]
    public void LocalLanguageDetectorKeepsTechTermsInNonLatinProseConfident()
    {
        var shortRu = LocalLanguageDetector.Detect("Я обновил docker и nginx на сервере");
        Assert.NotNull(shortRu);
        Assert.Equal("ru", shortRu.Iso);
        Assert.True(shortRu.Confidence > 0.65, $"Single tech terms should not cap as mixed, got {shortRu}");

        foreach (var (text, expectedIso) in new[]
        {
            ("Я обновил docker и nginx на сервере, теперь всё работает стабильно.", "ru"),
            ("Проверил API и SDK в VS Code на Windows 11 через PowerShell", "ru"),
            ("TypeScriptのUIを少し直してからGitHubにPull Requestを出したい", "ja"),
            ("GitHubのUI", "ja"),
        })
        {
            var result = LocalLanguageDetector.Detect(text);
            Assert.NotNull(result);
            Assert.Equal(expectedIso, result.Iso);
            Assert.True(result.Confidence >= 0.80, $"Expected confident {expectedIso}, got {result} for: {text}");
        }
    }

    [Theory]
    [InlineData("The build succeeded and all tests passed today. La compilación fue exitosa y todas las pruebas pasaron hoy.")]
    [InlineData("Bitte prüfen Sie die Einstellungen vor dem Neustart. Also check the timeout configuration.")]
    [InlineData("The server stopped responding after the update. Der Server antwortet nach dem Update nicht mehr.")]
    [InlineData("Please verify the settings and send me the report. Veuillez vérifier les paramètres et m'envoyer le rapport.")]
    [InlineData("Como você está esta manhã? Wir haben gestern alle Tests beendet.")]
    [InlineData("Hôm qua chúng tôi đã hoàn thành tất cả các bài kiểm tra. Comment allez-vous ce matin ?")]
    [InlineData("Comment allez-vous ce matin ? Hôm qua chúng tôi đã hoàn thành tất cả các bài kiểm tra.")]
    [InlineData("We hebben gisteren alle tests afgerond. Veuillez vérifier les journaux du serveur avant le déploiement.")]
    [InlineData("كيف حالك هذا الصباح؟ امروز هوا در پارک خیلی خوب است.")]
    [InlineData("The build succeeded and all tests passed today on the main branch la compilación fue exitosa y todas las pruebas pasaron hoy")]
    public void LocalLanguageDetectorDefersSingleLineSameScriptMixedTexts(string text)
    {
        var result = LocalLanguageDetector.Detect(text);
        Assert.True(result is null or { Confidence: < 0.75 }, $"Expected null or <0.75, got {result} for: {text}");
    }

    [Theory]
    [InlineData("Más información también mañana", "es")]
    [InlineData("Teşekkürler, görüşürüz, çok güzel", "tr")]
    [InlineData("Cảm ơn bạn rất nhiều", "vi")]
    [InlineData("Für größere Änderungen über Lösungen", "de")]
    [InlineData("Příliš žluťoučký kůň úpěl ďábelské ódy, děkuji za vaši pomoc.", "cs")]
    [InlineData("Ďakujem veľmi pekne za vašu pomoc", "sk")]
    [InlineData("Não é possível amanhã também", "pt")]
    [InlineData("Ещё один жёлтый файл найдён", "ru")]
    public void LocalLanguageDetectorHandlesUnicodeNfdLikeNfc(string text, string expectedIso)
    {
        var nfc = LocalLanguageDetector.Detect(text.Normalize(System.Text.NormalizationForm.FormC));
        var nfd = LocalLanguageDetector.Detect(text.Normalize(System.Text.NormalizationForm.FormD));

        Assert.NotNull(nfc);
        Assert.Equal(expectedIso, nfc.Iso);
        Assert.NotNull(nfd);
        Assert.Equal(expectedIso, nfd.Iso);
        Assert.True(nfd.Confidence >= 0.80, $"NFD degraded: nfc={nfc}, nfd={nfd}");
        Assert.Equal(nfc, nfd);
    }

    [Fact]
    public void LocalLanguageDetectorIgnoresMarkdownHtmlLinksAndFilePaths()
    {
        // "Siehe [Handbuch]" has only capitalized words (NamesOnlyLead) once the English URL is stripped,
        // so it must never be hijacked as English (either null or de).
        var mdDe = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](https://example.com/english/documentation/reference/getting-started/configuration-guide).");
        Assert.True(mdDe is null or { Iso: "de" }, $"Expected null or de, got {mdDe}");

        var mdDeFull = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](https://example.com/english/documentation/reference/getting-started/configuration-guide) vor dem Start.");
        Assert.NotNull(mdDeFull);
        Assert.Equal("de", mdDeFull.Iso);
        Assert.True(mdDeFull.Confidence >= 0.80, $"got {mdDeFull}");

        var mdPreflight = TranslationRouteResolver.ResolvePreflight(
            new AppSettings(),
            "Siehe [Handbuch](https://example.com/english/documentation/reference/getting-started/configuration-guide).",
            "auto", "en", isQuickTranslate: false, allowRouteRule: false);
        Assert.Null(mdPreflight.SameLanguageIso);

        var htmlDe = LocalLanguageDetector.Detect(
            "<a href=\"https://example.com/english/documentation/reference/guide\">Hallo Welt</a>");
        Assert.NotNull(htmlDe);
        Assert.Equal("de", htmlDe.Iso);

        var htmlPreflight = TranslationRouteResolver.ResolvePreflight(
            new AppSettings(),
            "<a href=\"https://example.com/english/documentation/reference/guide\">Hallo Welt</a>",
            "auto", "en", isQuickTranslate: false, allowRouteRule: false);
        Assert.Null(htmlPreflight.SameLanguageIso);

        var htmlFr = LocalLanguageDetector.Detect(
            "<div class=\"container main-wrapper\" data-test=\"primary-header\"><p>Bonjour le monde</p></div>");
        Assert.NotNull(htmlFr);
        Assert.Equal("fr", htmlFr.Iso);

        var mdRu = LocalLanguageDetector.Detect(
            "Открой [документацию](https://example.com/en/documentation/reference/getting-started/installation-guide) и посмотри.");
        Assert.NotNull(mdRu);
        Assert.Equal("ru", mdRu.Iso);
        Assert.True(mdRu.Confidence >= 0.80, $"got {mdRu}");

        Assert.True(LocalLanguageDetector.Detect("/usr/local/share/applications/configuration/settings.json") is null or { Confidence: < 0.75 });
        Assert.True(LocalLanguageDetector.Detect(@"C:\Users\Administrator\Documents\Projects\TranslationService\Configuration\Settings.json") is null or { Confidence: < 0.75 });
        Assert.Null(LocalLanguageDetector.Detect("URL:https://example.com/english/documentation/reference/guide"));

        // Slash enumerations and math comparisons in prose stay intact.
        Assert.Equal("en", LocalLanguageDetector.Detect("Please choose yes/no before continuing with the setup.")?.Iso);
        Assert.Equal("en", LocalLanguageDetector.Detect("He/she/it will arrive tomorrow morning at the station.")?.Iso);
        Assert.Equal("ru", LocalLanguageDetector.Detect("Выберите он/она/оно в настройках профиля сегодня.")?.Iso);
        Assert.Equal("en", LocalLanguageDetector.Detect("Check if 2 < 3 and 5 > 4 before saving the document.")?.Iso);

        // Quoted '>' inside HTML attributes and multi-line HTML tags must not leak English attributes.
        var htmlQuotedGt = LocalLanguageDetector.Detect(
            "<a title=\"a > b\" data-help=\"click here to read the full English documentation guide\" href=\"https://example.com/en/docs\">Hallo Welt, wie geht es dir heute?</a>");
        Assert.NotNull(htmlQuotedGt);
        Assert.Equal("de", htmlQuotedGt.Iso);
        Assert.True(htmlQuotedGt.Confidence >= 0.80, $"got {htmlQuotedGt}");

        var htmlQuotedGtShort = LocalLanguageDetector.Detect(
            "<a title=\"1 > 0\" alt=\"Click here to open the English configuration reference guide\" href=\"https://example.com/en/docs\">Hallo Welt</a>");
        Assert.NotNull(htmlQuotedGtShort);
        Assert.Equal("de", htmlQuotedGtShort.Iso);

        var htmlMultiline = LocalLanguageDetector.Detect(
            "<a\n  href=\"https://example.com/english/documentation/reference/guide\"\n  class=\"primary english navigation button link container\">\nHallo Welt, wie geht es dir?\n</a>");
        Assert.NotNull(htmlMultiline);
        Assert.Equal("de", htmlMultiline.Iso);
        Assert.True(htmlMultiline.Confidence >= 0.80, $"got {htmlMultiline}");

        // Tight math comparisons in prose ("a<b ... c>d") must not be swallowed as HTML tags.
        var mathRu = LocalLanguageDetector.Detect(
            "a<b, пожалуйста проверьте все настройки сервера и конфигурации перед запуском при c>d.");
        Assert.NotNull(mathRu);
        Assert.Equal("ru", mathRu.Iso);
        Assert.True(mathRu.Confidence >= 0.95, $"got {mathRu}");

        var mathDe = LocalLanguageDetector.Detect(
            "Wenn x<y und wir die Einstellungen vor dem Neustart sorgfältig prüfen bis a>b, funktioniert alles wieder.");
        Assert.NotNull(mathDe);
        Assert.Equal("de", mathDe.Iso);
        Assert.True(mathDe.Confidence >= 0.95, $"got {mathDe}");

        // Relative and anchor Markdown links and backtick-wrapped paths/URLs must not hijack detection.
        var mdRelDe = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](/docs/english/reference/getting-started/configuration-guide.md) vor dem Start.");
        Assert.NotNull(mdRelDe);
        Assert.Equal("de", mdRelDe.Iso);
        Assert.True(mdRelDe.Confidence >= 0.80, $"got {mdRelDe}");

        var mdSingleSlash = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](/english-getting-started-configuration-reference-guide.html).");
        Assert.True(mdSingleSlash is null or { Iso: "de" }, $"Expected null or de, got {mdSingleSlash}");

        var mdAnchor = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](#getting-started-with-the-english-configuration-reference-guide).");
        Assert.True(mdAnchor is null or { Iso: "de" }, $"Expected null or de, got {mdAnchor}");

        Assert.Null(LocalLanguageDetector.Detect("`/etc/hosts` `/var/log` `~/config/settings` `./config/settings`"));

        var backtickWww = LocalLanguageDetector.Detect(
            "Öffne `www.example.com/english-getting-started-guide` bitte.");
        Assert.NotNull(backtickWww);
        Assert.Equal("de", backtickWww.Iso);
    }

    [Fact]
    public void LocalLanguageDetectorDefersLongPureKanjiWithoutChineseMarkers()
    {
        foreach (var kanji in new[]
        {
            "東京都知事選挙投票結果速報発表",
            "個人情報保護方針利用規約同意確認画面",
            "日本銀行金融政策決定会合金利引上決定",
            "処理完了確認画面表示設定変更通知",
            "龍谷大学経済学部卒業記念講演開催通知",
            "龍馬伝特別展示会入場券先行販売開始",
            "<a href=\"https://example.com/视频\">東京都知事選挙投票結果速報発表</a>",
            "[東京都知事選挙投票結果速報発表](https://example.com/视频)",
        })
        {
            var det = LocalLanguageDetector.Detect(kanji);
            Assert.True(det is null or { Confidence: < 0.75 }, $"Expected <0.75 for pure kanji '{kanji}', got {det}");

            var pf = TranslationRouteResolver.ResolvePreflight(
                new AppSettings(), kanji, "auto", "zh", isQuickTranslate: false, allowRouteRule: false);
            Assert.Null(pf.SameLanguageIso);
        }

        foreach (var chinese in new[]
        {
            "今天的天气非常好，我们下班后一起去公园散步然后吃晚饭吧。",
            "今天的天氣非常好，我們下班後一起去公園散步然後吃晚飯吧。",
            "这个问题很复杂，你怎么看呢？请告诉我你的想法。",
            "我的电脑出了故障，必须重新安装操作系统和驱动程序。",
            "昨天所有的测试都已经全部完成了，结果非常理想。",
            "今天天气非常好，大家一起去公园散步然后吃午饭。",
            "今天的天氣非常好，大家一起去公園散步，風景非常美麗。",
        })
        {
            var det = LocalLanguageDetector.Detect(chinese);
            Assert.NotNull(det);
            Assert.Equal("zh", det.Iso);
            Assert.True(det.Confidence >= 0.90, $"Expected >=0.90 for Chinese '{chinese}', got {det}");
        }

        // Japanese prose using kanji like 這 (這う / 這い上がる) must not be falsely flagged as JA+ZH mixed.
        foreach (var japanese in new[]
        {
            "床を這う虫を見つけて驚きました。",
            "どん底から這い上がる物語がとても好きです。",
        })
        {
            var det = LocalLanguageDetector.Detect(japanese);
            Assert.NotNull(det);
            Assert.Equal("ja", det.Iso);
            Assert.True(det.Confidence >= 0.90, $"Expected >=0.90 for Japanese '{japanese}', got {det}");
        }
    }

    [Theory]
    [InlineData("将来を見据えて計画を立てています。")]
    [InlineData("据え置き型のゲーム機を購入しました。")]
    [InlineData("新しい机を部屋の中央に据えることにしました。")]
    [InlineData("https://zh.wikipedia.org/wiki/电脑 将来を見据えて計画を立てています。")]
    [InlineData("[リンク](https://example.com/视频) 将来を見据えて計画を立てています。")]
    [InlineData("<a href=\"https://example.com/视频\">将来を見据えて計画を立てています。</a>")]
    public void LocalLanguageDetectorKeepsJapaneseProseContainingJoyoKanjiConfident(string japanese)
    {
        var det = LocalLanguageDetector.Detect(japanese);
        Assert.NotNull(det);
        Assert.Equal("ja", det.Iso);
        Assert.True(det.Confidence >= 0.90, $"Expected >=0.90 for Japanese '{japanese}', got {det}");
    }

    [Theory]
    [InlineData("error", 5, " ")]
    [InlineData("error", 20, " ")]
    [InlineData("test", 5, " ")]
    [InlineData("test", 20, " ")]
    [InlineData("ping", 5, " ")]
    [InlineData("ping", 20, " ")]
    [InlineData("data", 20, " ")]
    [InlineData("null", 100, "\n")]
    [InlineData("true", 5, " ")]
    [InlineData("ok", 1000, "\n")]
    public void LocalLanguageDetectorDoesNotAmplifyRepeatedAmbiguousTokens(string token, int count, string separator)
    {
        var text = string.Join(separator, Enumerable.Repeat(token, count));
        var det = LocalLanguageDetector.Detect(text);
        Assert.True(det is null or { Confidence: < 0.75 }, $"Expected null or <0.75 for '{token}' x{count}, got {det}");
    }

    [Fact]
    public void LocalLanguageDetectorKeepsCleanProseConfidentWhenCommonWordsRepeatAroundProperNouns()
    {
        // Deduplicating repeated word costs must not starve listedWords/wordCount and trigger isUnknown.
        const string text =
            "We use Kubernetes, we use PostgreSQL, we use Prometheus, we use Grafana, " +
            "we use Redis, we use Kafka, we use RabbitMQ, we use Elasticsearch, we use ClickHouse, and we use Terraform.";
        var det = LocalLanguageDetector.Detect(text);
        Assert.NotNull(det);
        Assert.Equal("en", det.Iso);
        Assert.True(det.Confidence >= 0.80, $"Expected confident en, got {det}");
    }

    [Fact]
    public void SameLanguageFamilyCanonicalizesLegacyIsoCodesAndProtectsPreflight()
    {
        Assert.True(Languages.SameLanguageFamily("tl", "fil"));
        Assert.True(Languages.SameLanguageFamily("fil", "tl"));
        Assert.True(Languages.SameLanguageFamily("fil", "tl-PH"));
        Assert.True(Languages.SameLanguageFamily("ro", "mo"));
        Assert.True(Languages.SameLanguageFamily("tg", "fa_tj"));
        Assert.True(Languages.SameLanguageFamily("ak", "tw"));
        Assert.True(Languages.SameLanguageFamily("bh", "bho"));
        Assert.True(Languages.SameLanguageFamily("ns", "nso"));
        Assert.True(Languages.SameLanguageFamily("sx", "st"));
        Assert.True(Languages.SameLanguageFamily("en_au", "en_gb"));
        Assert.True(Languages.SameLanguageFamily("zh_hk", "zh_tw"));
        Assert.True(Languages.SameLanguageFamily("pt_ao", "pt_pt"));
        Assert.True(Languages.SameLanguageFamily("no", "nb"));
        Assert.True(Languages.SameLanguageFamily("no", "nn"));
        Assert.True(Languages.SameLanguageFamily("nb", "nn"));
        Assert.True(Languages.SameLanguageFamily("nn", "nb"));
        Assert.True(Languages.SameLanguageFamily("nb-NO", "no"));
        Assert.True(Languages.SameLanguageFamily("nn-NO", "no"));
        Assert.Equal("no", Languages.BaseIso("nb"));
        Assert.Equal("no", Languages.BaseIso("nn"));
        Assert.Equal("no", Languages.BaseIso("nb-NO"));
        Assert.Equal("no", Languages.BaseIso("nn-NO"));
        Assert.False(Languages.SameLanguageFamily("nn", "da"));
        Assert.False(Languages.SameLanguageFamily("en_au", "en_us"));
        Assert.False(Languages.SameLanguageFamily("en-US", "en-GB"));
        Assert.False(Languages.SameLanguageFamily("zh_hk", "zh_cn"));
        Assert.False(Languages.SameLanguageFamily("pt_ao", "pt_br"));
        Assert.False(Languages.SameLanguageFamily("zh_cn", "zh_tw"));
        Assert.False(Languages.SameLanguageFamily("en_us", "en_gb"));
        Assert.False(Languages.SameLanguageFamily("fa", "fa_tj"));

        var settings = new AppSettings { TargetLang = "fil" };
        var own = LanguageCatalog.OwnLanguages(settings, null);
        const string sample = "Maganda ang panahon ngayon";

        var withoutOwn = TranslationRouteResolver.ResolvePreflight(
            settings, sample, "auto", "fil", isQuickTranslate: false, allowRouteRule: false, ownLanguages: null);
        var withOwn = TranslationRouteResolver.ResolvePreflight(
            settings, sample, "auto", "fil", isQuickTranslate: false, allowRouteRule: false, ownLanguages: own);

        Assert.Equal(withoutOwn.LocalDetectedIso, withOwn.LocalDetectedIso);
        Assert.Null(withOwn.SameLanguageIso);
    }

    [Fact]
    public void LocalLanguageDetectorFoldsTurkishCapitalDottedI()
    {
        var det = LocalLanguageDetector.Detect("İstiyorum");
        Assert.NotNull(det);
        Assert.Equal("tr", det.Iso);
        Assert.True(det.Confidence >= 0.80, $"got {det}");

        var nfd = LocalLanguageDetector.Detect("I\u0307stiyorum");
        Assert.Equal(det, nfd);

        var phrase = LocalLanguageDetector.Detect("İçin bir neden");
        Assert.NotNull(phrase);
        Assert.Equal("tr", phrase.Iso);

        var nfdPhrase = LocalLanguageDetector.Detect("I\u0307çin bir neden");
        Assert.Equal(phrase, nfdPhrase);

        var greeting = LocalLanguageDetector.Detect("İyi günler");
        var lowerGreeting = LocalLanguageDetector.Detect("iyi günler");
        Assert.Equal(lowerGreeting, greeting);
    }

    [Fact]
    public void LocalLanguageDetectorPreflightDoesNotBlockMixedLanguageInputsAsSameLanguage()
    {
        var settings = new AppSettings();
        foreach (var (to, input) in new[]
        {
            ("ru", "The deployment to production failed with a timeout exception on the database migration step. Надо откатить релиз и проверить конфиг."),
            ("ru", "public int Compute(int x) {\n    // Проверяем переполнение перед умножением\n    return checked(x * 2);\n}"),
            ("ja", "Use あ for testing"),
            ("ja", "The build failed on CI because the timeout was exceeded. テストが失敗しましたので確認してください。"),
            ("es", "The build succeeded and all tests passed today. La compilación fue exitosa y todas las pruebas pasaron hoy."),
        })
        {
            var pf = TranslationRouteResolver.ResolvePreflight(
                settings, input, "auto", to, isQuickTranslate: false, allowRouteRule: false,
                ownLanguages: new HashSet<string> { to });
            Assert.Null(pf.SameLanguageIso);
        }
    }

    [Fact]
    public void LocalLanguageDetectorInvariantsHoldAcrossSeededInputs()
    {
        string[] samples =
        [
            "Please check the server logs before deploying.",
            "Пожалуйста, проверьте логи сервера перед запуском.",
            "Bitte prüfen Sie die Serverprotokolle vor dem Start.",
            "Veuillez vérifier les journaux du serveur avant le déploiement.",
            "Hoy hace buen tiempo en el parque.",
            "لطفاً قبل از انتشار، گزارش‌های سرور را بررسی کنید.",
            "今日は公園の天気がとてもいいですね。",
            "오늘 공원 날씨가 정말 좋네요.",
            "今天的天气非常好，我们一起去公园散步吧。",
        ];

        var rng = new Random(20261231);
        var own = new HashSet<string> { "en", "ru", "de", "fr", "es" };
        for (var seed = 0; seed < 300; seed++)
        {
            var i1 = rng.Next(samples.Length);
            var i2 = (i1 + 1 + rng.Next(samples.Length - 1)) % samples.Length;
            var sep = (seed & 1) == 0 ? " " : "\n";
            var mixed = samples[i1] + sep + samples[i2];

            var det1 = LocalLanguageDetector.Detect(mixed, own);
            var det2 = LocalLanguageDetector.Detect(mixed, own);
            var detBase = LocalLanguageDetector.Detect(mixed, null);

            Assert.Equal(det1, det2);
            Assert.Equal(detBase?.Iso, det1?.Iso);
            Assert.True(detBase is null or { Confidence: < 0.80 }, $"Seed {seed} confident FP: {detBase} on {mixed}");
        }

        // SameLanguageFamily symmetry across known + legacy codes
        string[] codes = ["en", "en_us", "en_gb", "en_au", "en_ca", "zh", "zh_cn", "zh_tw", "zh_hk", "zh_hans", "zh_hant", "sr", "sr_latn", "sr_cyrl", "fr", "fr_ca", "fr_fr", "no", "nb", "nn", "tl", "fil", "ro", "mo", "tg", "fa_tj", "fa"];
        foreach (var a in codes)
        {
            foreach (var b in codes)
                Assert.Equal(Languages.SameLanguageFamily(a, b), Languages.SameLanguageFamily(b, a));
        }
    }

    [Fact]
    public void LocalLanguageDetectorHandlesSurrogatesAndMalformedUtf16WithoutThrowing()
    {
        // Valid UTF-16 surrogate pair straddling the 200-char PieceChars slice boundary
        var latinSurrogateBoundary = "e\u0301" + new string('a', 197) + "\uD83D\uDE00hello";
        var arabicSurrogateBoundary = "مَ" + new string('ا', 197) + "\uD83D\uDE00ب";
        var arabicHamzaBoundary = "ا\u0654" + new string('ا', 197) + "\uD83D\uDE00ب";

        _ = LocalLanguageDetector.Detect(latinSurrogateBoundary);
        _ = LocalLanguageDetector.Detect(arabicSurrogateBoundary);
        _ = LocalLanguageDetector.Detect(arabicHamzaBoundary);

        // Backing off before a surrogate pair at index 199 must preserve FormC normalization (matching NFC)
        var nfdPrefix = "Teşekkürler-görüşürüz-çok-güzel".Normalize(System.Text.NormalizationForm.FormD);
        var nfcPrefix = "Teşekkürler-görüşürüz-çok-güzel".Normalize(System.Text.NormalizationForm.FormC);
        var nfdWithBoundaryEmoji = nfdPrefix + new string('-', 199 - nfdPrefix.Length) + "\uD83D\uDE00x";
        var nfcWithBoundaryEmoji = nfcPrefix + new string('-', 199 - nfcPrefix.Length) + "\uD83D\uDE00x";
        var detNfdBoundary = LocalLanguageDetector.Detect(nfdWithBoundaryEmoji);
        var detNfcBoundary = LocalLanguageDetector.Detect(nfcWithBoundaryEmoji);
        Assert.Equal("tr", detNfdBoundary?.Iso);
        Assert.Equal(detNfcBoundary, detNfdBoundary);

        // Malformed unpaired surrogates and U+FFFE noncharacter from clipboard combined with combining marks
        _ = LocalLanguageDetector.Detect("Hello e\u0301\uD800 world");
        _ = LocalLanguageDetector.Detect("Hello e\u0301\uDC00 world");
        _ = LocalLanguageDetector.Detect("Hello e\u0301\uFFFE world");
        var frMalformed = LocalLanguageDetector.Detect("Bonjour e\u0301\uD800 comment allez-vous aujourd'hui ? Merci beaucoup.");
        Assert.Equal("fr", frMalformed?.Iso);
        var frNonChar = LocalLanguageDetector.Detect("Bonjour e\u0301\uFFFE comment allez-vous aujourd'hui ? Merci beaucoup.");
        Assert.Equal("fr", frNonChar?.Iso);

        // Composable NFD Arabic hamza still matches NFC
        const string arWithHamza = "أهلاً وسهلاً بكم، كيف حالكم اليوم؟ شكراً جزيلاً على المساعدة.";
        Assert.Equal(
            LocalLanguageDetector.Detect(arWithHamza.Normalize(System.Text.NormalizationForm.FormC)),
            LocalLanguageDetector.Detect(arWithHamza.Normalize(System.Text.NormalizationForm.FormD)));
    }

    [Fact]
    public void LocalLanguageDetectorDecouplesPieceScoringFromWholeTextDeduplicationAndResistsHashThrashing()
    {
        // Monolingual multi-sentence prose repeating function words must not get downgraded by KeepGaps
        const string deTech =
            "Der neue Server für das System läuft seit heute stabil. " +
            "Der Service für das System mit dem neuen Timeout und dem Fix für das Release ist da.";
        var deTechDet = LocalLanguageDetector.Detect(deTech);
        Assert.NotNull(deTechDet);
        Assert.Equal("de", deTechDet.Iso);
        Assert.True(deTechDet.Confidence >= 0.80, $"Expected confident de, got {deTechDet}");

        const string deLoan =
            "Ich habe in der Stadt mit dem Freund einen schönen Nachmittag verbracht. " +
            "In der Stadt mit dem Freund sahen wir heute: Restaurant, Hotel, Garage, Bureau, Service.";
        var deLoanDet = LocalLanguageDetector.Detect(deLoan);
        Assert.NotNull(deLoanDet);
        Assert.Equal("de", deLoanDet.Iso);
        Assert.True(deLoanDet.Confidence >= 0.80, $"Expected confident de, got {deLoanDet}");

        // Mixed text where a repeated foreign phrase stands on its own sentence must defer
        const string repeatedForeign =
            "We need to check the status of the deployment pipeline and verify that all tests passed, por favor gracias amigo. Por favor, gracias amigo!";
        var mixedDet = LocalLanguageDetector.Detect(repeatedForeign);
        Assert.True(mixedDet is null or { Confidence: < 0.75 }, $"Expected deferral for repeated foreign sentence, got {mixedDet}");

        // Direct-mapped 2-token hash collisions mod 512 must not evict each other and amplify confidence
        foreach (var pair in new[] { "false bmp", "test grpc", "data read", "fatal fixed" })
        {
            var repeatedSpace = string.Join(" ", Enumerable.Repeat(pair, 10));
            var detSpace = LocalLanguageDetector.Detect(repeatedSpace);
            Assert.True(detSpace is null or { Confidence: < 0.75 }, $"2-token collision amplified (space) for '{pair}': {detSpace}");

            var repeatedLines = string.Join("\n", Enumerable.Repeat(pair, 10));
            var detLines = LocalLanguageDetector.Detect(repeatedLines);
            Assert.True(detLines is null or { Confidence: < 0.75 }, $"2-token collision amplified (lines) for '{pair}': {detLines}");
        }
    }

    [Fact]
    public void LocalLanguageDetectorHandlesLatinRunsIgnoredSeparatorsShortJaAndHangulNfd()
    {
        // Ignored tokens (paths, URLs) and HTML tags must flush Latin runs so isolated tech terms stay confident
        foreach (var ru in new[]
        {
            "Я настроил docker /etc/docker/daemon/config.json nginx для этого сервиса.",
            "Я настроил docker https://example.com/docs/setup nginx для этого сервиса.",
            "Я настроил docker <br> nginx для этого сервиса.",
            "Проверил API и SDK в VS Code на Windows 11 через PowerShell",
        })
        {
            var det = LocalLanguageDetector.Detect(ru);
            Assert.NotNull(det);
            Assert.Equal("ru", det.Iso);
            Assert.True(det.Confidence >= 0.80, $"Expected confident ru, got {det} for: {ru}");
        }

        // Sentence-initial Title-Case, German nouns, and ALL-CAPS prose runs in mixed text must defer
        foreach (var mixed in new[]
        {
            "Please check logs. Пожалуйста, проверьте логи сервера сегодня.",
            "Check the logs. Проверьте пожалуйста логи сервера прямо сейчас.",
            "Don't do this. Не делай так пожалуйста, это очень важно.",
            "Bitte prüfen Sie die Datei. Пожалуйста, проверьте файл.",
            "FATAL ERROR: DATABASE CONNECTION TIMED OUT. Пожалуйста, проверьте настройки сервера и логи.",
            "WARNING: CONNECTION TIMED OUT on db. Пожалуйста, проверьте настройки сервера и логи.",
            "FATAL ERROR: DATABASE CONNECTION TIMED OUT in prod. Пожалуйста, проверьте настройки сервера и логи сегодня.",
            "FATAL ERROR: CONNECTION TIMED OUT (retry). Пожалуйста, проверьте настройки сервера и логи сегодня.",
            "Open あ File",
            "Type あ or い",
            "Hello World! こんにちは！",
            "Hello World! Привет мир!",
            "Open 한글 File",
        })
        {
            var det = LocalLanguageDetector.Detect(mixed);
            Assert.True(det is null or { Confidence: < 0.75 }, $"Expected deferral (<0.75), got {det} for: {mixed}");
        }

        // Short-ja exemption must not fire on non-Latin scripts like Greek or Thai
        foreach (var (nonLatinMix, expectedMajorityIso) in new[] { ("αβγあ", "el"), ("กขคあ", "th") })
        {
            var det = LocalLanguageDetector.Detect(nonLatinMix);
            Assert.Equal(expectedMajorityIso, det?.Iso);
            Assert.True(det is { Confidence: < 0.75 }, $"Expected deferral on {nonLatinMix}: {det}");
        }

        // Hangul NFD must not inflate syllable count
        var nfcRun = LocalLanguageDetector.Detect("Run 한 test".Normalize(System.Text.NormalizationForm.FormC));
        var nfdRun = LocalLanguageDetector.Detect("Run 한 test".Normalize(System.Text.NormalizationForm.FormD));
        Assert.Equal(nfcRun, nfdRun);
        Assert.True(nfdRun is null or { Confidence: < 0.75 }, $"Hangul NFD inflated confidence: {nfdRun}");

        var koNfd = LocalLanguageDetector.Detect("안녕하세요, 오늘 기분이 어때요?".Normalize(System.Text.NormalizationForm.FormD));
        Assert.Equal("ko", koNfd?.Iso);
        Assert.Equal(1.0, koNfd?.Confidence);

        // Guardrail: tech names in Japanese stay confident
        var jaGitHub = LocalLanguageDetector.Detect("GitHubのUI");
        Assert.Equal("ja", jaGitHub?.Iso);
        Assert.Equal(1.0, jaGitHub?.Confidence);
    }

    [Fact]
    public void LocalLanguageDetectorHandlesEndsSentenceTerminatorsAndMidpointSplits()
    {
        foreach (var mixed in new[]
        {
            // Urdu full stop '۔' (U+06D4)
            "یہ بہت اچھا کام ہے اور آج موسم بہت خوبصورت ہے۔ امروز هوا در پارک خیلی خوب است و همه چیز عالی کار می‌کند.",
            // Ellipsis '…' (U+2026)
            "The deployment to production succeeded and all tests passed… La compilación fue exitosa y todas las pruebas pasaron hoy.",
            // German closing quotes '“' (U+201C) and '‘' (U+2018)
            "Er sagte: „Bitte prüfen Sie die Einstellungen vor dem Neustart.“ Also check the timeout configuration on the server.",
            "Er sagte: ‚Bitte prüfen Sie die Einstellungen vor dem Neustart.‘ Also check the timeout configuration on the server.",
            // Early sentence break must not disable midpoint splitting on a subsequent long unpunctuated sentence
            "Hi everyone, quick note. The build succeeded and all tests passed today on the main branch la compilación fue exitosa y todas las pruebas pasaron hoy",
            "Hi! The deployment to production succeeded and all automated integration tests passed today la compilación fue exitosa",
            // Long ignored HTML prefix must not disable midpoint splitting on unpunctuated prose (pieceCount == 1 and pieceCount >= 2)
            "<a href=\"https://example.com/english/documentation/reference/getting-started/configuration-guide/very-long-url-segment-12345678\"></a> The deployment to production succeeded and all automated integration tests passed today la compilación fue exitosa",
            $"<a href=\"https://example.com/english/docs/{new string('a', 300)}\"></a> The deployment to production succeeded and all automated integration tests passed today la compilación fue exitosa",
            // Trailing long HTML tag / URL must not push midpoint past the unpunctuated prose
            "The deployment to production succeeded and all automated integration tests passed today la compilación fue exitosa <a href=\"https://example.com/english/documentation/reference/getting-started/configuration-guide/very-long-url-segment-1234567890-abcdef\"></a>",
            "The deployment to production succeeded and all automated integration tests passed today la compilación fue exitosa https://example.com/english/documentation/reference/getting-started/configuration-guide/very-long-url-segment-1234567890-abcdef",
            "Пожалуйста проверьте логи сервера перед запуском сегодня дуже дякую за допомогу сьогодні гарна погода у місті <a href=\"https://example.com/english/documentation/reference/getting-started/configuration-guide/very-long-url-segment-1234567890-abcdef\"></a>",
            // Mixed unpunctuated sentence followed by another sentence (both < 400 and >= 400 total length)
            "Hi everyone, quick note. The build succeeded and all tests passed today on the main branch la compilación fue exitosa y todas las pruebas pasaron hoy. Please let me know if you have any questions about the deployment schedule or if you need access to the staging environment tomorrow.",
            "The build succeeded and all tests passed today on the main branch la compilación fue exitosa y todas las pruebas pasaron hoy. Please let me know if you have any questions about the deployment schedule or if you need access to the staging environment tomorrow morning before we start the release process on production servers.",
        })
        {
            var det = LocalLanguageDetector.Detect(mixed);
            Assert.True(det is null or { Confidence: < 0.75 }, $"Expected deferral (<0.75), got {det} for: {mixed}");
        }
    }

    [Fact]
    public void LanguagesSameLanguageFamilyBaseIsoAndExpectedScriptEdgeCases()
    {
        // Distinct variant-to-variant pairs must return false
        Assert.False(Languages.SameLanguageFamily("sr_latn", "sr_cyrl"));
        Assert.False(Languages.SameLanguageFamily("zh_hans", "zh_hant"));
        Assert.False(Languages.SameLanguageFamily("zh_cn", "zh_hant"));
        Assert.False(Languages.SameLanguageFamily("zh_tw", "zh_hans"));
        Assert.False(Languages.SameLanguageFamily("fr_ca", "fr_fr"));
        Assert.False(Languages.SameLanguageFamily("en_us", "en_ca"));

        // Legacy replacements still return true
        Assert.True(Languages.SameLanguageFamily("tl", "fil"));
        Assert.True(Languages.SameLanguageFamily("ro", "mo"));
        Assert.True(Languages.SameLanguageFamily("tg", "fa_tj"));
        Assert.True(Languages.SameLanguageFamily("en_au", "en_gb"));
        Assert.True(Languages.SameLanguageFamily("fil-PH", "tl"));
        Assert.True(Languages.SameLanguageFamily("nn", "nn-NO"));
        Assert.True(Languages.SameLanguageFamily("nn-NO", "nn"));

        // BaseIso canonicalization
        Assert.Equal("tg", Languages.BaseIso("fa_tj"));
        Assert.Equal("tg", Languages.BaseIso("fa-TJ"));
        Assert.Equal("tl", Languages.BaseIso("fil-PH"));
        Assert.Equal("ro", Languages.BaseIso("mo-MD"));
        Assert.Equal("no", Languages.BaseIso("nb-NO"));
        Assert.Equal("no", Languages.BaseIso("nn-NO"));

        // ExpectedScriptFor normalizes hyphens and canonicalizes legacy codes
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Салом, чӣ хел шумо?", "fa_tj"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("سلام، حال شما چطور است؟", "fa_tj"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Bună ziua, ce mai faci?", "mo"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Привет, как дела?", "mo"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("今天天气非常好", "zh-CN"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Hello world today", "zh-CN"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("こんにちは、元気ですか？", "zh-CN"));
        // Explicit script suffixes still work (including 3-part BCP-47 tags)
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("سلامت داتڠ ك همڤيرن", "ms-Arab"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Hello world today", "sr-Cyrl"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Здраво, како си данас?", "sr-Latn"));
        Assert.True(LocalLanguageDetector.IsScriptIncompatible("Здраво, како си данас?", "sr-Latn-RS"));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible("Zdravo, kako si danas?", "sr-Latn-RS"));
    }

    [Fact]
    public void LocalLanguageDetectorHandlesHtmlAndMarkdownLinkEdgeCases()
    {
        // HTML comment skipped
        var htmlComment = LocalLanguageDetector.Detect(
            "<!-- Please check the English documentation and configuration guide before deploying --> Hallo Welt, wie geht es dir heute?");
        Assert.Equal("de", htmlComment?.Iso);
        Assert.True(htmlComment!.Confidence >= 0.80, $"got {htmlComment}");

        // HTML tag longer than 512 chars skipped (up to 2048)
        var longAttr = new string('x', 650);
        var longHtml = LocalLanguageDetector.Detect(
            $"<a data-payload=\"{longAttr}\" href=\"https://example.com/english/documentation/reference/guide\">Hallo Welt, wie geht es dir heute?</a>");
        Assert.Equal("de", longHtml?.Iso);
        Assert.True(longHtml!.Confidence >= 0.80, $"got {longHtml}");

        // Unquoted attribute value with URL query characters
        var unquotedUrl = LocalLanguageDetector.Detect(
            "<a href=https://example.com/english/guide?a=1&b=2&tag=c+d%20e#top>Hallo</a>");
        Assert.True(unquotedUrl is null or { Iso: "de" }, $"Unquoted URL leaked English: {unquotedUrl}");

        var unquotedUrlFull = LocalLanguageDetector.Detect(
            "<a href=https://example.com/english/guide?a=1&b=2>Hallo Welt, wie geht es dir heute?</a>");
        Assert.Equal("de", unquotedUrlFull?.Iso);
        Assert.True(unquotedUrlFull!.Confidence >= 0.80, $"got {unquotedUrlFull}");

        // Multi-word prose in angle brackets must NOT be swallowed as HTML tags
        Assert.Equal("fr", LocalLanguageDetector.Detect("<Bonjour le monde>")?.Iso);
        Assert.Equal("fr", LocalLanguageDetector.Detect("<Merci beaucoup>")?.Iso);
        Assert.Equal("de", LocalLanguageDetector.Detect("<danke Sehr>")?.Iso);
        Assert.Equal("de", LocalLanguageDetector.Detect("<Guten Morgen mein Freund>")?.Iso);
        Assert.Equal("en", LocalLanguageDetector.Detect("<Click here to continue>")?.Iso);
        // Valid HTML tag with 1 lowercase ASCII boolean attribute is still skipped
        var htmlBoolAttr = LocalLanguageDetector.Detect("<input disabled> Hallo Welt, wie geht es dir heute?");
        Assert.Equal("de", htmlBoolAttr?.Iso);
        Assert.True(htmlBoolAttr!.Confidence >= 0.80, $"got {htmlBoolAttr}");

        // Tight math prose containing '=' must NOT be swallowed as an HTML tag
        var mathEqDe = LocalLanguageDetector.Detect("a<b und x=1 dann bitte lesen Sie das Handbuch c>d");
        Assert.NotNull(mathEqDe);
        Assert.Equal("de", mathEqDe.Iso);
        Assert.True(mathEqDe.Confidence >= 0.80, $"Math prose with '=' was swallowed as HTML: {mathEqDe}");

        var mathEqDeComma = LocalLanguageDetector.Detect("Wenn a<b und x=1 ist, dann c>d, bitte lesen Sie das Handbuch.");
        Assert.NotNull(mathEqDeComma);
        Assert.Equal("de", mathEqDeComma.Iso);
        Assert.True(mathEqDeComma.Confidence >= 0.80, $"got {mathEqDeComma}");

        // CommonMark angle-bracketed URLs (with and without optional surrounding whitespace inside parentheses)
        var mdAngle = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](<https://example.com/english/getting-started/configuration-guide (v2)>) vor dem Start.");
        Assert.Equal("de", mdAngle?.Iso);
        Assert.True(mdAngle!.Confidence >= 0.80, $"got {mdAngle}");

        foreach (var mdOuterSpaces in new[]
        {
            "Siehe [Handbuch]( </english-getting-started-configuration-reference-guide.html> ).",
            "Siehe [Handbuch]( /english-getting-started-configuration-reference-guide.html ).",
            "Siehe [Handbuch]( english-getting-started-configuration-reference-guide.html ).",
        })
        {
            var det = LocalLanguageDetector.Detect(mdOuterSpaces);
            Assert.True(det is null or { Iso: "de" }, $"Outer-spaced Markdown URL leaked English: {det} for {mdOuterSpaces}");
        }

        // Optional Markdown titles after whitespace for relative and anchor links
        var mdRelTitle = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](/english-getting-started-configuration-guide \"Handbuch\") vor dem Start.");
        Assert.Equal("de", mdRelTitle?.Iso);
        Assert.True(mdRelTitle!.Confidence >= 0.80, $"got {mdRelTitle}");

        var mdAnchorTitle = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](#english-getting-started-configuration-guide \"Handbuch\").");
        Assert.True(mdAnchorTitle is null or { Iso: "de" }, $"Anchor title leaked English: {mdAnchorTitle}");

        // Bare relative link targets with '/' or web/doc extensions
        var mdBareHtml = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](english-getting-started-configuration-reference-guide.html).");
        Assert.True(mdBareHtml is null or { Iso: "de" }, $"Bare .html link leaked English: {mdBareHtml}");

        var mdBarePath = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](docs/a/b/c.md) vor dem Start.");
        Assert.Equal("de", mdBarePath?.Iso);
        Assert.True(mdBarePath!.Confidence >= 0.80, $"got {mdBarePath}");

        var mdBarePdf = LocalLanguageDetector.Detect(
            "Bitte lesen Sie das [Handbuch](english-getting-started-configuration-reference-guide.pdf) vor dem Start.");
        Assert.Equal("de", mdBarePdf?.Iso);
        Assert.True(mdBarePdf!.Confidence >= 0.80, $"got {mdBarePdf}");

        var mdBarePhp = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](english-getting-started-configuration-reference-guide.php?lang=en).");
        Assert.True(mdBarePhp is null or { Iso: "de" }, $"Bare .php link leaked English: {mdBarePhp}");

        var mdBareHtm = LocalLanguageDetector.Detect(
            "Siehe [Handbuch](english-getting-started-configuration-reference-guide.htm#intro).");
        Assert.True(mdBareHtm is null or { Iso: "de" }, $"Bare .htm link leaked English: {mdBareHtm}");

        // Long Markdown URL (> 512 chars) skipped
        var longMdUrl = "https://example.com/english/docs/" + new string('a', 600);
        var mdLong = LocalLanguageDetector.Detect(
            $"Bitte lesen Sie das [Handbuch]({longMdUrl}) vor dem Start.");
        Assert.Equal("de", mdLong?.Iso);
        Assert.True(mdLong!.Confidence >= 0.80, $"got {mdLong}");
    }

    [Fact]
    public void LocalLanguageDetectorSkipsHtmlAndJsxTagsCombiningValueAndBooleanAttributes()
    {
        var settings = new AppSettings();
        foreach (var (text, expectedIso) in new[]
        {
            ("詳細<a href=\"/english-documentation-reference-getting-started-guide\" download>こちら</a>", "ja"),
            ("詳細<a href=/english-documentation-reference-getting-started-guide download>こちら</a>", "ja"),
            ("詳細<input disabled>こちら", "ja"),
            ("詳細<a download>こちら</a>", "ja"),
            ("詳細<video controls>こちら</video>", "ja"),
            ("Hallo<a href=\"/english-documentation-reference-getting-started-guide\" download>Welt</a>", "de"),
            ("Hallo<a href=/english-documentation-reference-getting-started-guide title=\"English guide\" download>Welt</a>", "de"),
            ("<a href=/english-documentation-reference-getting-started-guide title=\"English guide\" download>Hallo Welt</a>", "de"),
            ("<input type=\"text\" readOnly placeholder=\"Please enter your full English configuration name here\">Hallo Welt", "de"),
            ("<input type=\"text\" readOnly placeholder=\"Please enter your full English configuration name here\" />Hallo Welt", "de"),
            ("Hallo<input type=\"text\" readOnly placeholder=\"Please enter your full English configuration name here\">Welt", "de"),
            ("<input type='text' readOnly placeholder='Please enter your full English configuration name here'>Hallo Welt", "de"),
            ("<MyModal isOpen title=\"Please read the full English documentation configuration guide\">Hallo Welt</MyModal>", "de"),
            ("<input type=\"text\" required readonly disabled placeholder=\"Please enter your full English configuration name here\">Hallo Welt", "de"),
            ("<video controls autoplay muted loop src=\"/english-getting-started-configuration-guide.mp4\">Hallo Welt</video>", "de"),
        })
        {
            var det = LocalLanguageDetector.Detect(text);
            Assert.NotNull(det);
            Assert.Equal(expectedIso, det.Iso);
            if (expectedIso == "ja")
                Assert.Equal(1.0, det.Confidence);

            var pf = TranslationRouteResolver.ResolvePreflight(
                settings, text, "auto", "en", isQuickTranslate: false, allowRouteRule: false);
            Assert.Null(pf.SameLanguageIso);
        }

        // Math prose with quoted or unquoted '=' must still be rejected as an HTML tag
        foreach (var math in new[]
        {
            "a<b und x=\"1\" dann bitte lesen Sie das Handbuch c>d",
            "a<b und x=1 dann bitte lesen Sie das Handbuch c>d",
        })
        {
            var det = LocalLanguageDetector.Detect(math);
            Assert.NotNull(det);
            Assert.Equal("de", det.Iso);
            Assert.True(det.Confidence >= 0.80, $"Math prose was swallowed as HTML: {det} for {math}");
        }

        // Even 2 lowercase words after unquoted '=' in tight ASCII math must not be swallowed
        Assert.Equal("de", LocalLanguageDetector.Detect("a<b x=1 vielen dank >d")?.Iso);
    }

    [Fact]
    public void LocalLanguageDetectorPreservesLatinRunsAcrossInlineHtmlAndMarkdownLinks()
    {
        var settings = new AppSettings();
        foreach (var (text, targetIso) in new[]
        {
            ("Пожалуйста, проверьте логи сервера перед запуском. Please <b>check</b> the <b>logs</b> now.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. Please <a href=\"/logs\">check</a> the <a href=\"/config\">config</a> now.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. [Please](/a) [check](/b) [the](/c) [server](/d) [logs](/e).", "ru"),
            ("Деплой. Пожалуйста, проверьте логи сервера перед запуском. Please <EM>check</EM> <span>the</span> <strong>logs</strong> <i>and</i> <code>config</code> <u>now</u>.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. Please <s>old</s> <mark>check</mark> <small>the</small> <sub>sub</sub> <sup>sup</sup> logs now.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. Please <a href=\"/logs\"><b>check</b></a> the logs now.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. Please <b>check</b><br>the <b>logs</b> now.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. [Please](/a)<b>check</b> <i>the</i> [server](/d)<b>logs</b>.", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. [Please](/a), [check](/b), [the](/c), [server](/d), [logs](/e).", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. [Please](/a)[check](/b)[the](/c)[server](/d)[logs](/e).", "ru"),
            ("Пожалуйста, проверьте логи сервера перед запуском. [Please](https://example.com/a) [check](https://example.com/b \"b\") [the](/c) [logs](/d).", "ru"),
            ("デプロイ前にサーバーのログと設定ファイルを必ず確認してください。Please <b>check</b> the <b>logs</b> now.", "ja"),
            ("デプロイ前にサーバーのログと設定ファイルを必ず確認してください。[Please](/a) [check](/b) [the](/c) [server](/d) [logs](/e).", "ja"),
        })
        {
            var det = LocalLanguageDetector.Detect(text);
            Assert.True(det is null or { Confidence: < 0.75 }, $"Expected deferral (<0.75), got {det} for: {text}");

            var pf = TranslationRouteResolver.ResolvePreflight(
                settings, text, "auto", targetIso, isQuickTranslate: false, allowRouteRule: false);
            Assert.Null(pf.SameLanguageIso);
        }

        // Newlines, HTML comments, block/break HTML tags, and ignored tokens must still flush Latin runs
        foreach (var ru in new[]
        {
            "Я настроил docker <br> nginx для этого сервиса.",
            "Я настроил docker <hr> nginx для этого сервиса.",
            "Я настроил docker <p>nginx</p> для этого сервиса.",
            "Я настроил docker <div>nginx</div> для этого сервиса.",
            "Я настроил docker <li>nginx</li> для этого сервиса.",
            "Я настроил docker <tr><td>nginx</td></tr> для этого сервиса.",
            "Я настроил docker <th>nginx</th> для этого сервиса.",
            "Я настроил docker <h1>nginx</h1> для этого сервиса.",
            "Я настроил docker <pre>nginx</pre> для этого сервиса.",
            "Я настроил docker <blockquote>nginx</blockquote> для этого сервиса.",
            "Я настроил docker <section>nginx</section> для этого сервиса.",
            "Я настроил docker <article>nginx</article> для этого сервиса.",
            "Я настроил docker <header>nginx</header> для этого сервиса.",
            "Я настроил docker <footer>nginx</footer> для этого сервиса.",
            "Я настроил docker <!-- separator --> nginx для этого сервиса.",
            "Я настроил <b>docker</b><br><b>nginx</b> для этого сервиса.",
            "Я настроил <span>docker</span> <!-- comment --> <span>nginx</span> для этого сервиса.",
            "Я настроил [docker](/a) <br> [nginx](/b) для этого сервиса.",
            "Я настроил [docker](/a)<!-- comment -->[nginx](/b) для этого сервиса.",
            "Я настроил docker <b></b><br> nginx для этого сервиса.",
            "Я настроил docker <span>/etc/docker/daemon/config.json</span> nginx для этого сервиса.",
            "Я настроил docker\nnginx для этого сервиса.",
            "Я настроил docker\r\nnginx для этого сервиса.",
            "Я настроил docker /etc/docker/daemon/config.json nginx для этого сервиса.",
        })
        {
            var det = LocalLanguageDetector.Detect(ru);
            Assert.NotNull(det);
            Assert.Equal("ru", det.Iso);
            Assert.True(det.Confidence >= 0.80, $"Expected confident ru (>=0.80), got {det} for: {ru}");
        }
    }

    [Fact]
    public void LocalLanguageDetectorDefersPureKanjiKyujitaiHeadings()
    {
        foreach (var heading in new[]
        {
            "渡邊商事株式会社事業計画発表資料",
            "齊藤製作所品質管理基準改定通知書",
            "國學院大學文学部公開講座開催案内",
            "廣瀬電気株式会社事業計画報告資料",
            "萬代橋改修工事完了記念式典開催案内",
            "十二个月計画報告確認画面表示設定",
        })
        {
            var det = LocalLanguageDetector.Detect(heading);
            Assert.True(det is null or { Confidence: < 0.75 }, $"Expected deferral (<0.75) for Japanese heading '{heading}', got {det}");
        }
    }

    [Fact]
    public void LocalLanguageDetectorNeverThrowsAndPreservesInvariantsAcrossTenThousandSeeds()
    {
        string[] fragments =
        [
            "Hello ", "world. ", "Bonjour ", "le monde! ", "Hallo ", "Welt… ", "Привет ", "мир. ",
            "مرحبا ", "مَرْحَبًا ", "ا\u0654 ", "یہ ہے۔ ", "こんにちは ", "한글 ", "\u1112\u1161\u11AB ",
            "e\u0301", "\uD83D\uDE00", "\uD800", "\uDC00", "\uFFFE", "\u200B", "\r\n", "\n",
            "<a href=https://example.com/en?a=1&b=2>", "</a>", "<!-- en comment -->", "<br>",
            "<a href=\"/en/guide\" download>", "<input type=\"text\" readOnly>", "<b>", "</b>", "<div>", "</div>",
            "[link](https://example.com/en/guide \"t\")", "[doc](a/b/c.md)", "[p](<https://x.io/a (1)>)", "[x](/a)",
            "C:\\Users\\a\\b.txt ", "/etc/docker/daemon.json ", "„Zitat.“ ", "FATAL ERROR ",
        ];

        var rng = new Random(20261231);
        var sb = new System.Text.StringBuilder(256);
        for (var seed = 0; seed < 10_000; seed++)
        {
            sb.Clear();
            var count = 1 + rng.Next(10);
            for (var k = 0; k < count; k++)
                sb.Append(fragments[rng.Next(fragments.Length)]);
            if ((seed & 63) == 0)
            {
                // Exercise PieceChars (200) surrogate boundary
                sb.Append("e\u0301");
                sb.Append('a', 196 + (seed & 3));
                sb.Append("\uD83D\uDE00x");
            }

            var input = sb.ToString();
            var det1 = LocalLanguageDetector.Detect(input);
            var det2 = LocalLanguageDetector.Detect(input);
            Assert.Equal(det1, det2);
            if (det1 is not null)
            {
                Assert.False(string.IsNullOrEmpty(det1.Iso));
                Assert.InRange(det1.Confidence, 0.0, 1.0);
            }
        }
    }
}
