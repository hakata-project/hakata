using System;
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
}
