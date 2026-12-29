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

        // Warm up static ctor and JIT.
        Assert.Equal("en", LocalLanguageDetector.DetectUnambiguous(enSample));
        Assert.Equal("ru", LocalLanguageDetector.DetectUnambiguous(urlSample));
        Assert.Equal("ja", LocalLanguageDetector.DetectUnambiguous(jaSample));
        Assert.False(LocalLanguageDetector.IsScriptIncompatible(enSample, "en"));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var r1 = LocalLanguageDetector.DetectUnambiguous(enSample);
        var r2 = LocalLanguageDetector.DetectUnambiguous(urlSample);
        var r3 = LocalLanguageDetector.DetectUnambiguous(jaSample);
        var incompatible = LocalLanguageDetector.IsScriptIncompatible(enSample, "en");
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal("en", r1);
        Assert.Equal("ru", r2);
        Assert.Equal("ja", r3);
        Assert.False(incompatible);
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
    // the official languages of Europe that the checks above leave out, and Cornish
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
    [InlineData("Yma an gewer pur deg hedhyw, ytho ni a wra kerdhes dhe'n treth.", "kw")]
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

    [Fact]
    public void LocalLanguageDetectorIsNotSureAboutLatgalian()
    {
        // it has a table of its own, but one from a few hundred sentences, and is close to Latvian
        var result = LocalLanguageDetector.Detect("Vacar vakarā mes ilgi staiguojom gar azaru i runuojom par dzeivi.");

        Assert.True(result is null or { Confidence: < 0.75 }, $"got {result?.Iso} {result?.Confidence}");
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
}
