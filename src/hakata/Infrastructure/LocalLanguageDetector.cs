using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Hakata.Models;

namespace Hakata.Infrastructure;

public sealed record LanguageDetectionResult(string Iso, double Confidence);

/// <summary>
/// Zero-token statistical + Unicode-script language detector.
/// Combines Unicode script routing, language-exclusive character/diacritic signals,
/// IDF-weighted stopword matching, and IDF-weighted padded character n-gram profiles.
/// </summary>
public static class LocalLanguageDetector
{
    enum ScriptFamily
    {
        Other,
        Latin,
        Cyrillic,
        Arabic,
        Greek,
        Hebrew,
        Thai,
        Hangul,
        Kana,
        Han,
        Georgian,
        Armenian,
        Devanagari,
        Bengali,
        Tamil,
        Telugu,
        Kannada,
        Malayalam,
        Gujarati,
        Gurmukhi,
        Oriya,
        Burmese,
        Khmer,
        Lao,
        Sinhala,
        Ethiopic,
    }

    const int ScriptCount = (int)ScriptFamily.Ethiopic + 1;
    const int MaxScanLetters = 8192;
    const int MaxScoreLetters = 4096;
    const int StackWordBufLen = 128;
    const int CharFastTableSize = 0x0700;

    static readonly string?[] UniqueScriptIsoByFamily = CreateUniqueScriptIsos();

    static string?[] CreateUniqueScriptIsos()
    {
        var map = new string?[ScriptCount];
        map[(int)ScriptFamily.Greek] = "el";
        map[(int)ScriptFamily.Hebrew] = "he";
        map[(int)ScriptFamily.Thai] = "th";
        map[(int)ScriptFamily.Georgian] = "ka";
        map[(int)ScriptFamily.Armenian] = "hy";
        map[(int)ScriptFamily.Devanagari] = "hi";
        map[(int)ScriptFamily.Bengali] = "bn";
        map[(int)ScriptFamily.Tamil] = "ta";
        map[(int)ScriptFamily.Telugu] = "te";
        map[(int)ScriptFamily.Kannada] = "kn";
        map[(int)ScriptFamily.Malayalam] = "ml";
        map[(int)ScriptFamily.Gujarati] = "gu";
        map[(int)ScriptFamily.Gurmukhi] = "pa";
        map[(int)ScriptFamily.Oriya] = "or";
        map[(int)ScriptFamily.Burmese] = "my";
        map[(int)ScriptFamily.Khmer] = "km";
        map[(int)ScriptFamily.Lao] = "lo";
        map[(int)ScriptFamily.Sinhala] = "si";
        map[(int)ScriptFamily.Ethiopic] = "am";
        return map;
    }

    static readonly FrozenDictionary<string, ScriptFamily> IsoToScript = BuildIsoToScript();
    static readonly FrozenDictionary<string, ScriptFamily>.AlternateLookup<ReadOnlySpan<char>> IsoToScriptLookup =
        IsoToScript.GetAlternateLookup<ReadOnlySpan<char>>();

    static FrozenDictionary<string, ScriptFamily> BuildIsoToScript()
    {
        var map = new Dictionary<string, ScriptFamily>(StringComparer.OrdinalIgnoreCase);

        static void AddGroup(Dictionary<string, ScriptFamily> dict, ScriptFamily script, params ReadOnlySpan<string> isos)
        {
            foreach (var iso in isos) dict[iso] = script;
        }

        AddGroup(map, ScriptFamily.Latin,
            "en", "es", "fr", "de", "it", "pt", "nl", "pl", "cs", "sk", "sl", "hr",
            "ro", "hu", "fi", "sv", "da", "no", "nb", "nn", "is", "et", "lv", "lt",
            "tr", "az", "id", "ms", "vi", "tl", "sw", "af", "ca", "gl", "eu", "ga",
            "cy", "mt", "sq", "bs", "la", "eo", "fil", "ceb", "haw", "ht", "jv",
            "mg", "mi", "sm", "sn", "so", "su", "xh", "yo", "zu");

        AddGroup(map, ScriptFamily.Cyrillic,
            "ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "tg", "mn", "uz",
            "ab", "av", "ba", "bua", "ce", "cu", "cv", "os", "sah", "tt", "tyv");

        AddGroup(map, ScriptFamily.Arabic,
            "ar", "fa", "ur", "ps", "sd", "ug", "ckb", "ku", "bal", "dv");

        AddGroup(map, ScriptFamily.Devanagari,
            "hi", "mr", "ne", "sa", "bho", "bh", "mai", "doi", "kok", "ava");

        map["ja"] = ScriptFamily.Kana;
        map["ko"] = ScriptFamily.Hangul;
        map["zh"] = ScriptFamily.Han;
        map["yue"] = ScriptFamily.Han;
        map["el"] = ScriptFamily.Greek;
        map["he"] = ScriptFamily.Hebrew;
        map["yi"] = ScriptFamily.Hebrew;
        map["th"] = ScriptFamily.Thai;
        map["lo"] = ScriptFamily.Lao;
        map["bn"] = ScriptFamily.Bengali;
        map["as"] = ScriptFamily.Bengali;
        map["pa"] = ScriptFamily.Gurmukhi;
        map["gu"] = ScriptFamily.Gujarati;
        map["or"] = ScriptFamily.Oriya;
        map["ta"] = ScriptFamily.Tamil;
        map["te"] = ScriptFamily.Telugu;
        map["kn"] = ScriptFamily.Kannada;
        map["ml"] = ScriptFamily.Malayalam;
        map["si"] = ScriptFamily.Sinhala;
        map["my"] = ScriptFamily.Burmese;
        map["km"] = ScriptFamily.Khmer;
        map["am"] = ScriptFamily.Ethiopic;
        map["ti"] = ScriptFamily.Ethiopic;
        map["ka"] = ScriptFamily.Georgian;
        map["hy"] = ScriptFamily.Armenian;

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    sealed record LanguageProfile(
        string Iso,
        ScriptFamily Script,
        string[] Stopwords,
        string[] Ngrams,
        string UniqueChars = "",
        string PreferredChars = "",
        bool UsesDiacritics = true);

    readonly record struct WeightedHit(uint LangMask, double Weight);
    readonly record struct CharSignalMask(uint UniqueMask, uint PreferredMask);

    /// <summary>
    /// Deferred scoring tables: only initialized when statistical scoring is needed
    /// (auto-detection or script-mismatch fallback), avoiding static heap retention on
    /// startup or when explicit source languages match their expected script.
    /// </summary>
    static class Tables
    {
        public static readonly LanguageProfile[] Profiles =
        [
        // ---- Latin script ------------------------------------------------
        new("en", ScriptFamily.Latin,
            Stopwords:
            [
                "the", "and", "that", "have", "for", "not", "with", "you", "this", "but",
                "his", "from", "they", "say", "her", "she", "will", "one", "all", "would",
                "there", "their", "what", "out", "about", "who", "get", "which", "when", "make",
                "can", "like", "just", "know", "take", "into", "your", "good", "some", "could",
                "them", "see", "other", "than", "then", "now", "look", "only", "come", "its",
                "over", "think", "also", "back", "after", "use", "two", "how", "our", "work",
                "first", "well", "way", "even", "new", "want", "because", "any", "these", "give",
                "most", "are", "was", "were", "been", "being", "has", "had", "does", "did",
                "hello", "thanks", "thank", "please", "sorry", "yes", "where", "why", "here",
                "don't", "didn't", "doesn't", "can't", "won't", "it's", "i'm", "you're", "we're", "they're",
            ],
            Ngrams:
            [
                "_th", "the", "he_", "ing", "ng_", "nd_", "and", "_an", "ion", "tio",
                "ati", "ent", "for", "tha", "hat", "her", "ere", "ter", "res", "ith",
                "you", "ou_", "_yo", "whi", "hic", "ich", "ave", "hav", "wit", "igh",
                "ght", "oug", "ould", "uld", "wh_", "_wh", "n't", "'s_", "_it", "are",
                "re_", "is_", "_is", "_to", "to_", "_of", "of_", "_in", "in_", "ed_",
            ],
            UsesDiacritics: false),

        new("vi", ScriptFamily.Latin,
            Stopwords:
            [
                "của", "và", "là", "có", "trong", "cho", "không", "được", "này", "với",
                "một", "các", "những", "người", "tôi", "bạn", "chúng", "anh", "em", "họ",
                "khi", "đã", "sẽ", "đang", "rất", "nhiều", "cũng", "như", "vì", "nhưng",
                "nếu", "thì", "mà", "ở", "từ", "đến", "về", "xin", "chào", "cảm",
                "ơn", "vui", "lòng", "khỏe", "tốt", "hôm", "nay", "ngày", "mai", "gì",
            ],
            Ngrams:
            [
                "ng_", "_ng", "nh_", "như", "chà", "ào_", "cảm", "ảm_", "ơn_", "khôn",
                "hông", "ông", "đượ", "ược", "ười", "ườ", "chú", "úng", "nhữ", "ững", "này",
                "ày_", "với", "ới_", "tôi", "ôi_", "bạn", "ạn_", "xin", "in_", "rất",
            ],
            UniqueChars: "ơưđ",
            PreferredChars: "ăâêô"),

        new("de", ScriptFamily.Latin,
            Stopwords:
            [
                "der", "die", "das", "und", "in", "den", "von", "zu", "mit", "sich",
                "des", "auf", "für", "ist", "im", "dem", "nicht", "ein", "eine", "einer",
                "einen", "einem", "als", "auch", "es", "an", "werden", "aus", "er", "hat",
                "dass", "sie", "nach", "wird", "bei", "um", "am", "sind", "noch", "wie",
                "über", "so", "zum", "zur", "war", "haben", "nur", "oder", "aber", "vor",
                "durch", "man", "mehr", "wir", "ihr", "ich", "du", "wenn", "doch", "schon",
                "kann", "sehr", "hier", "alle", "dann", "weil", "unter", "jetzt", "heute", "morgen",
                "hallo", "danke", "bitte", "guten", "tag", "geht", "dir", "mir", "uns", "euch",
            ],
            Ngrams:
            [
                "_de", "der", "er_", "die", "ie_", "_di", "das", "und", "nd_", "ein",
                "ine", "ich", "ch_", "sch", "cht", "ung", "ng_", "gen", "en_", "ber",
                "ver", "mit", "it_", "ist", "st_", "auf", "für", "nich", "icht", "sic", "che",
                "hen", "ten", "ren", "den", "ge_", "_ge", "_be", "_ve", "ehr", "ehr_",
                "wie", "wir", "sind", "hab", "ben", "war", "aus", "zei", "eit", "keit",
            ],
            UniqueChars: "ß",
            PreferredChars: "äöü"),

        new("fr", ScriptFamily.Latin,
            Stopwords:
            [
                "le", "la", "les", "de", "des", "du", "un", "une", "et", "est",
                "en", "que", "qui", "dans", "pour", "pas", "sur", "ce", "cette", "ces",
                "il", "elle", "ils", "elles", "nous", "vous", "je", "tu", "on", "ne",
                "se", "au", "aux", "avec", "par", "plus", "mais", "ou", "où", "si",
                "son", "sa", "ses", "mon", "ma", "mes", "ton", "ta", "tes", "leur",
                "leurs", "tout", "tous", "toute", "bien", "très", "être", "avoir", "faire", "fait",
                "sont", "suis", "avez", "avons", "ont", "était", "aussi", "comme", "donc", "quand",
                "bonjour", "merci", "salut", "oui", "non", "comment", "allez", "aujourd'hui", "c'est", "qu'il",
                "j'ai", "n'est", "l'homme", "d'un", "d'une",
            ],
            Ngrams:
            [
                "_le", "le_", "les", "es_", "_de", "de_", "des", "_la", "la_", "ent",
                "nt_", "ion", "on_", "que", "ue_", "_qu", "est", "st_", "_es", "pour",
                "our", "ave", "vec", "dan", "ans", "ns_", "eau", "aux", "eux", "oir",
                "ire", "re_", "ais", "ait", "it_", "ion_", "ment", "eme", "tion", "ous",
                "ou_", "oui", "bon", "jour", "erc", "rci", "c'e", "j'a", "n'e", "qu'",
            ],
            PreferredChars: "àâçéèêëîïôùûüœæ"),

        new("es", ScriptFamily.Latin,
            Stopwords:
            [
                "el", "la", "los", "las", "de", "del", "un", "una", "unos", "unas",
                "y", "o", "en", "que", "es", "por", "para", "con", "sin", "sobre",
                "no", "sí", "se", "su", "sus", "mi", "mis", "tu", "tus", "lo",
                "le", "les", "me", "te", "nos", "como", "más", "pero", "si", "ya",
                "cuando", "donde", "quien", "este", "esta", "estos", "estas", "ese", "esa", "muy",
                "todo", "todos", "toda", "todas", "son", "soy", "está", "están", "estoy", "hay",
                "hacer", "puede", "puedo", "tengo", "tiene", "tienen", "hola", "gracias", "buenos", "buenas",
                "días", "dias", "noches", "tardes", "amigo", "qué", "cómo", "estás", "estas",
            ],
            Ngrams:
            [
                "_el", "el_", "_la", "la_", "las", "los", "os_", "as_", "_de", "de_",
                "del", "que", "ue_", "_qu", "es_", "est", "sta", "ion", "ión", "ado",
                "do_", "ido", "por", "or_", "par", "ara", "ra_", "con", "on_", "ent",
                "nte", "te_", "ien", "ene", "cia", "ia_", "dad", "ad_", "aci", "cio",
                "muy", "hoy", "hol", "ola", "gra", "rac", "ias", "bue", "uen", "nos",
            ],
            UniqueChars: "ñ¿¡",
            PreferredChars: "áéíóúü"),

        new("pt", ScriptFamily.Latin,
            Stopwords:
            [
                "o", "a", "os", "as", "de", "do", "da", "dos", "das", "um",
                "uma", "e", "em", "no", "na", "nos", "nas", "que", "é", "por",
                "para", "com", "sem", "não", "nao", "sim", "se", "seu", "sua", "seus",
                "suas", "meu", "minha", "como", "mais", "mas", "ou", "já", "ja", "muito",
                "muita", "muitos", "tudo", "todos", "todas", "este", "esta", "isso", "isto", "esse",
                "essa", "está", "estão", "estou", "são", "sao", "foi", "ser", "ter", "tem",
                "tenho", "fazer", "pode", "posso", "olá", "ola", "obrigado", "obrigada", "bom", "dia",
                "boa", "tarde", "noite", "você", "voce", "vocês", "eles", "elas", "nós", "aqui",
            ],
            Ngrams:
            [
                "_de", "de_", "_do", "do_", "_da", "da_", "_os", "os_", "_as", "as_",
                "que", "ue_", "ão_", "ões", "ção", "açã", "com", "om_", "par", "ara",
                "ent", "nte", "est", "stá", "não", "muit", "uit", "ito", "to_", "obr",
                "bri", "rig", "gad", "ado", "ida", "inh", "nha", "lho", "em_", "_em",
                "por", "or_", "um_", "uma", "ma_", "ais", "is_", "voc", "ocê", "você",
            ],
            UniqueChars: "ãõ",
            PreferredChars: "áàâçéêíóôú"),

        new("it", ScriptFamily.Latin,
            Stopwords:
            [
                "il", "lo", "la", "i", "gli", "le", "un", "uno", "una", "di",
                "del", "della", "dei", "degli", "delle", "a", "al", "alla", "da", "dal",
                "dalla", "in", "nel", "nella", "con", "su", "sul", "sulla", "per", "tra",
                "fra", "e", "ed", "o", "che", "chi", "cui", "non", "si", "è",
                "sono", "siamo", "siete", "ha", "ho", "hai", "hanno", "come", "dove", "quando",
                "perché", "perche", "più", "piu", "molto", "tutto", "tutti", "tutte", "questo", "questa",
                "quello", "quella", "anche", "ma", "se", "io", "tu", "lui", "lei", "noi",
                "voi", "loro", "ciao", "grazie", "prego", "buongiorno", "buonasera", "oggi", "domani", "stai",
            ],
            Ngrams:
            [
                "_il", "il_", "_la", "la_", "_di", "di_", "che", "he_", "_ch", "gli",
                "li_", "per", "er_", "con", "on_", "non", "_no", "son", "ono", "no_",
                "del", "ell", "lla", "lla_", "zio", "ion", "one", "ne_", "tto", "to_",
                "ato", "ito", "uto", "sta", "ai_", "cia", "iao", "gra", "raz", "zie",
                "buo", "ong", "gio", "orn", "rno", "ogg", "ggi", "tut", "utt", "tti",
            ],
            PreferredChars: "àèéìòóù"),

        new("nl", ScriptFamily.Latin,
            Stopwords:
            [
                "de", "het", "een", "van", "en", "in", "is", "dat", "op", "te",
                "zijn", "voor", "met", "die", "niet", "aan", "er", "maar", "om", "ook",
                "als", "bij", "uit", "naar", "dan", "nog", "wel", "al", "zo", "ik",
                "je", "jij", "hij", "zij", "ze", "wij", "we", "jullie", "u", "mijn",
                "zijn", "haar", "ons", "onze", "dit", "deze", "wat", "wie", "waar", "wanneer",
                "waarom", "hoe", "heeft", "heb", "hebben", "kan", "kunnen", "wordt", "worden", "was",
                "waren", "geen", "veel", "goed", "hallo", "dank", "bedankt", "alsjeblieft", "gaat", "jou",
            ],
            Ngrams:
            [
                "_de", "de_", "het", "et_", "_he", "een", "en_", "van", "an_", "_va",
                "ver", "aar", "aa_", "ij_", "ijn", "lijk", "ijk", "jk_", "sch", "cht",
                "aan", "oor", "oor_", "met", "et_", "nie", "iet", "dat", "at_", "die",
                "ie_", "oog", "ee_", "oo_", "uu_", "hoe", "gaa", "aat", "ben", "heb",
                "bed", "dan", "ank", "nkt", "als", "jij", "wij", "jou", "ouw", "ge_",
            ],
            UsesDiacritics: false),

        new("pl", ScriptFamily.Latin,
            Stopwords:
            [
                "w", "i", "z", "na", "do", "nie", "się", "sie", "to", "że",
                "ze", "jest", "jak", "o", "co", "za", "od", "po", "dla", "ale",
                "czy", "już", "juz", "tylko", "może", "moze", "bardzo", "tak", "ten", "ta",
                "te", "tego", "tej", "tym", "ja", "ty", "on", "ona", "my", "wy",
                "oni", "one", "mam", "masz", "ma", "mamy", "jestem", "jesteś", "są", "być",
                "byl", "był", "była", "cześć", "czesc", "dziękuję", "dziekuje", "proszę", "prosze", "dobry",
                "dzień", "dzien", "dzisiaj", "jutro", "kiedy", "gdzie", "dlaczego", "wszystko", "przez", "przy",
            ],
            Ngrams:
            [
                "nie", "ie_", "_ni", "się", "sie", "prz", "rze", "sze", "cze", "szcz",
                "rz_", "ść_", "ści", "owy", "ego", "emu", "ymi", "ach", "ch_", "ów_",
                "jest", "est", "jak", "bard", "ard", "dzo", "dzi", "zię", "iek", "ęku",
                "pro", "ros", "szę", "dob", "bry", "tyl", "ylk", "lko", "któr", "tór",
                "wsz", "ysz", "yst", "tko", "dla", "ale", "czy", "już", "moż", "prze",
            ],
            UniqueChars: "łąęśźż",
            PreferredChars: "ćńó"),

        new("cs", ScriptFamily.Latin,
            Stopwords:
            [
                "a", "v", "se", "na", "je", "to", "že", "ze", "s", "z",
                "do", "o", "k", "u", "i", "ale", "jak", "co", "pro", "za",
                "od", "po", "ne", "není", "neni", "jsou", "jsem", "jsi", "jsme", "jste",
                "byl", "byla", "bylo", "být", "byt", "má", "mám", "máš", "máme", "mají",
                "ten", "ta", "tenhle", "tento", "tato", "toto", "když", "kdyz", "kde", "kdo",
                "proč", "proc", "velmi", "moc", "dobře", "dobre", "ahoj", "děkuji", "dekuji", "prosím",
                "prosim", "dobrý", "dobry", "den", "ano", "nebo", "už", "uz", "tady", "všechno",
            ],
            Ngrams:
            [
                "pro", "př", "ře", "ně", "tě", "dě", "vě", "mě", "jse", "sem",
                "jso", "sou", "kdy", "dyž", "eho", "ému", "ých", "ými", "ová", "ání",
                "ení", "ost", "sti", "řeb", "děk", "ěk", "kuj", "uji", "aho", "hoj",
                "dob", "brý", "pros", "sím", "nen", "ení", "tř", "čes", "ské", "ský",
                "vše", "echn", "chno", "už_", "tak", "ale", "jak", "kde", "kdo", "proč",
            ],
            UniqueChars: "řěů",
            PreferredChars: "áčďéíňóšťúýž"),

        new("sk", ScriptFamily.Latin,
            Stopwords:
            [
                "a", "v", "sa", "na", "je", "to", "že", "s", "z", "do",
                "o", "k", "u", "i", "ale", "ako", "čo", "co", "pre", "za",
                "od", "po", "nie", "sú", "su", "som", "si", "sme", "ste",
                "bol", "bola", "bolo", "byť", "byt", "má", "mám", "máš", "máme", "majú",
                "ten", "tá", "tento", "táto", "toto", "keď", "ked", "kde", "kto", "prečo",
                "preco", "veľmi", "velmi", "dobre", "ahoj", "ďakujem", "dakujem", "prosím", "prosim", "dobrý",
                "dobry", "deň", "den", "áno", "ano", "alebo", "už", "uz", "tu", "všetko",
            ],
            Ngrams:
            [
                "pre", "sa_", "_sa", "ako", "ko_", "som", "om_", "sme", "bol", "ola",
                "olo", "eho", "ému", "ých", "ými", "ová", "anie", "enie", "osť", "sti",
                "ďak", "aku", "kuj", "ujem", "veľ", "eľm", "ľmi", "keď", "preč", "dob",
                "brý", "deň", "áno", "ale", "lebo", "vše", "šet", "etk", "tko", "môž",
            ],
            UniqueChars: "ľĺŕ",
            PreferredChars: "ôáäčďéíňóšúýž"),

        new("tr", ScriptFamily.Latin,
            Stopwords:
            [
                "ve", "bir", "bu", "da", "de", "için", "icin", "ile", "ne", "var",
                "yok", "ben", "sen", "o", "biz", "siz", "onlar", "ama", "fakat", "ancak",
                "gibi", "kadar", "daha", "en", "çok", "cok", "az", "her", "hiç", "hic",
                "olan", "olarak", "oldu", "olur", "değil", "degil", "mi", "mı", "mu", "mü",
                "nasıl", "nasil", "neden", "nerede", "kim", "evet", "hayır", "hayir", "merhaba", "teşekkür",
                "tesekkur", "teşekkürler", "lütfen", "lutfen", "iyi", "günler", "gunler", "tamam", "şimdi", "sonra",
            ],
            Ngrams:
            [
                "bir", "ir_", "_bi", "lar", "ler", "ar_", "er_", "yor", "iyor", "uyor",
                "miş", "muş", "mak", "mek", "ak_", "ek_", "lık", "lik", "luk", "lük",
                "dan", "den", "tan", "ten", "ini", "ını", "unu", "ünü", "nda", "nde",
                "mer", "erh", "rha", "hab", "aba", "teş", "eşe", "şek", "ekk", "kür",
                "lüt", "ütf", "tfe", "fen", "çok", "değ", "eği", "ğil", "nası", "asıl",
            ],
            UniqueChars: "ğışİ",
            PreferredChars: "şçöü"),

        new("ro", ScriptFamily.Latin,
            Stopwords:
            [
                "și", "si", "în", "in", "de", "la", "cu", "pe", "o", "un",
                "una", "nu", "este", "e", "sunt", "a", "al", "ale", "ai", "sau",
                "dar", "că", "ca", "care", "ce", "cum", "când", "cand", "unde", "cine",
                "pentru", "din", "fără", "fara", "mai", "mult", "foarte", "bine", "bună", "buna",
                "ziua", "salut", "mulțumesc", "multumesc", "rog", "da", "eu", "tu", "el", "ea",
                "noi", "voi", "ei", "ele", "am", "ai", "are", "avem", "aveți", "au",
                "acest", "aceasta", "aici", "acum", "tot", "toate", "doar", "dacă", "daca", "despre",
            ],
            Ngrams:
            [
                "pent", "tru", "entr", "ntru", "est", "ste", "te_", "sun", "unt", "care", "are_",
                "mul", "ulț", "țum", "ume", "esc", "sc_", "bun", "ună", "ziu", "iua",
                "foa", "oar", "art", "rte", "din", "in_", "în_", "și_", "că_",
                "ție", "rea", "lor", "or_", "lui", "ui_", "ele", "le_", "ace", "ces",
            ],
            UniqueChars: "ăășțţ",
            PreferredChars: "âîş"),

        new("hu", ScriptFamily.Latin,
            Stopwords:
            [
                "a", "az", "és", "es", "egy", "hogy", "nem", "is", "van", "vagy",
                "volt", "lesz", "meg", "már", "mar", "még", "meg", "mint", "de", "ha",
                "mert", "ez", "azt", "ezt", "itt", "ott", "én", "en", "te", "ő",
                "mi", "ti", "ők", "ki", "mi", "mikor", "hol", "miért", "hogyan", "nagyon",
                "jó", "jo", "köszönöm", "koszonom", "kérem", "kerem", "szia", "helló", "igen", "nincs",
                "kell", "lehet", "tudom", "szeretnék", "minden", "mindig", "csak", "pedig", "vagyok", "vagyunk",
            ],
            Ngrams:
            [
                "hog", "ogy", "gy_", "egy", "gy_", "nem", "em_", "van", "an_", "vol",
                "olt", "lt_", "kö", "ösz", "szö", "zön", "önö", "nöm", "szia", "nagy",
                "agy", "gyo", "yon", "on_", "ság", "ség", "ban", "ben", "nak", "nek",
                "val", "vel", "ból", "ből", "hoz", "hez", "höz", "ott", "ett", "ött",
                "már", "még", "min", "int", "csak", "sak", "ak_", "kell", "ell", "ehe",
            ],
            UniqueChars: "őű",
            PreferredChars: "áéíóöúü"),

        new("fi", ScriptFamily.Latin,
            Stopwords:
            [
                "ja", "on", "ei", "ole", "että", "etta", "se", "oli", "mutta", "kun",
                "niin", "jos", "kuin", "tämä", "tama", "tuo", "hän", "han", "he", "me",
                "te", "minä", "mina", "sinä", "sina", "ovat", "olen", "olet", "olemme", "olette",
                "mitä", "mita", "mikä", "mika", "kuka", "missä", "missa", "milloin", "miksi", "kuinka",
                "hyvä", "hyva", "hyvää", "kiitos", "moi", "hei", "terve", "kyllä", "kylla",
                "paljon", "todella", "hyvin", "nyt", "tänään", "tanaan", "huomenna", "kaikki", "vain", "myös",
            ],
            Ngrams:
            [
                "ttä", "tta", "on_", "_on", "ei_", "_ei", "ole", "le_", "mut", "utt",
                "tta_", "niin", "iin", "iin_", "hän", "min", "inä", "sin", "hyv", "yvä",
                "kii", "iit", "ito", "tos", "os_", "lloi", "loin", "oin", "ssä", "ssa", "sta",
                "stä", "lla", "llä", "lle", "ksi", "si_", "nen", "en_", "iset", "set",
                "aa_", "ee_", "ii_", "uu_", "ää_", "öö_", "kk", "pp", "tt", "mm",
            ],
            PreferredChars: "äö"),

        new("sv", ScriptFamily.Latin,
            Stopwords:
            [
                "och", "att", "det", "är", "ar", "som", "en", "ett", "på", "pa",
                "för", "for", "med", "av", "inte", "har", "jag", "du", "han", "hon",
                "vi", "ni", "de", "dem", "till", "om", "men", "så", "sa", "var",
                "kan", "ska", "vill", "här", "har", "där", "dar", "vad", "vem", "när",
                "varför", "hur", "mycket", "bra", "god", "hej", "tack", "snälla", "ja", "nej",
                "idag", "imorgon", "alla", "allt", "bara", "också", "ocksa", "från", "fran", "efter",
            ],
            Ngrams:
            [
                "och", "ch_", "_oc", "att", "tt_", "_at", "det", "et_", "_de", "som",
                "om_", "_so", "ett", "för", "ör_", "med", "ed_", "int", "nte", "har",
                "ar_", "jag", "ag_", "till", "ill", "ll_", "men", "var", "kan", "ska",
                "här", "där", "vad", "myck", "yck", "cke", "ket", "hej", "tac", "ack",
                "ck_", "snä", "näl", "lla", "bra", "ocks", "cks", "kså", "frå", "rån",
            ],
            PreferredChars: "åäö"),

        new("da", ScriptFamily.Latin,
            Stopwords:
            [
                "og", "i", "jeg", "det", "at", "en", "et", "den", "til", "er",
                "som", "på", "pa", "de", "med", "han", "af", "for", "ikke", "der",
                "var", "mig", "sig", "men", "har", "om", "vi", "min", "havde", "ham",
                "hun", "nu", "over", "da", "fra", "du", "ud", "sin", "dem", "os",
                "hvad", "hvor", "hvornår", "hvorfor", "hvordan", "tak", "hej", "ja", "nej", "god",
                "meget", "godt", "dag", "kan", "vil", "skal", "dig", "jer", "jeres", "vores",
            ],
            Ngrams:
            [
                "og_", "_og", "det", "et_", "jeg", "eg_", "til", "il_", "er_", "_er",
                "som", "om_", "med", "ed_", "ikk", "kke", "ke_", "der", "var", "mig",
                "ig_", "dig", "har", "hvad", "hvo", "vor", "tak", "ak_", "hej", "ej_",
                "meg", "ege", "get", "god", "odt", "dt_", "hed", "ede", "nde", "ene",
                "isk", "ske", "lig", "igt", "fra", "ra_", "ud_", "af_", "skal", "vil",
            ],
            PreferredChars: "æøå"),

        new("no", ScriptFamily.Latin,
            Stopwords:
            [
                "og", "i", "jeg", "det", "at", "å", "en", "et", "ei", "den",
                "til", "er", "som", "på", "pa", "de", "med", "han", "hun", "av",
                "for", "ikke", "der", "var", "meg", "deg", "seg", "men", "har", "om",
                "vi", "dere", "min", "mitt", "mine", "ham", "henne", "nå", "na", "over",
                "fra", "du", "ut", "dem", "oss", "hva", "hvor", "når", "hvorfor", "hvordan",
                "takk", "hei", "ja", "nei", "god", "mye", "veldig", "dag", "kan", "vil",
                "skal", "vår", "vårt", "våre", "både", "også", "alle", "alt", "bare", "her",
            ],
            Ngrams:
            [
                "og_", "_og", "det", "et_", "jeg", "eg_", "til", "il_", "er_", "_er",
                "som", "om_", "med", "ed_", "ikk", "kke", "ke_", "meg", "deg", "seg",
                "har", "hva", "va_", "hvo", "vor", "tak", "akk", "kk_", "hei", "ei_",
                "mye", "vel", "eld", "ldi", "dig", "av_", "_av", "ut_", "_å_", "ogs",
                "gså", "skal", "kal", "kan", "vil", "fra", "oss", "der", "ere", "re_",
            ],
            PreferredChars: "æøå"),

        new("id", ScriptFamily.Latin,
            Stopwords:
            [
                "yang", "dan", "di", "ini", "itu", "untuk", "tidak", "dengan", "dari", "adalah",
                "pada", "ke", "saya", "aku", "kamu", "anda", "kita", "kami", "mereka", "dia",
                "bisa", "dapat", "ada", "atau", "akan", "juga", "dalam", "sudah", "belum", "lagi",
                "karena", "jika", "kalau", "seperti", "oleh", "tetapi", "tapi", "apa", "siapa", "kapan",
                "dimana", "mengapa", "bagaimana", "halo", "terima", "kasih", "tolong", "maaf", "ya", "baik",
                "sangat", "semua", "hari", "selamat", "pagi", "siang", "malam", "mau", "harus", "tahu",
            ],
            Ngrams:
            [
                "ang", "ng_", "yan", "dan", "an_", "_da", "ini", "itu", "unt", "ntu",
                "tuk", "tid", "ida", "dak", "ak_", "den", "eng", "nga", "gan", "dar",
                "ari", "ada", "dal", "ala", "lah", "ah_", "say", "aya", "ya_", "kam",
                "amu", "kit", "ita", "kan", "nya", "ya_", "ber", "per", "ter", "men",
                "mem", "pen", "pem", "kar", "are", "ren", "ena", "ter", "eri", "rim",
            ],
            UsesDiacritics: false),

        // ---- Cyrillic script ---------------------------------------------
        new("ru", ScriptFamily.Cyrillic,
            Stopwords:
            [
                "и", "в", "во", "не", "что", "он", "на", "я", "с", "со",
                "как", "а", "то", "все", "она", "так", "его", "но", "да", "ты",
                "к", "у", "же", "вы", "за", "бы", "по", "только", "ее", "её",
                "мне", "было", "вот", "от", "меня", "еще", "ещё", "нет", "о", "из",
                "ему", "теперь", "когда", "даже", "ну", "вдруг", "ли", "если", "уже", "или",
                "ни", "быть", "был", "него", "до", "вас", "нибудь", "опять", "уж", "вам",
                "ведь", "там", "потом", "себя", "ничего", "ей", "может", "они", "тут", "где",
                "есть", "надо", "ней", "для", "мы", "тебя", "их", "чем", "была", "сам",
                "это", "привет", "спасибо", "пожалуйста", "хорошо", "очень", "дела", "сегодня", "завтра", "можно",
                "про", "при", "через", "под", "над", "ещё", "тоже", "также", "после", "перед",
            ],
            Ngrams:
            [
                "что", "то_", "_чт", "это", "эт", "_эт", "при", "вет", "ет_", "как",
                "ак_", "спа", "пас", "сиб", "ибо", "ого", "го_", "его", "ому", "му_",
                "тся", "ться", "ся_", "ть_", "ил_", "ал_", "ий_", "ой_", "ова", "ват",
                "ать", "ени", "ние", "ие_", "ия_", "сть", "ост", "пож", "ожа", "жал",
                "алу", "луй", "уйс", "йст", "хоро", "оро", "рош", "ошо", "оче", "чен",
            ],
            UniqueChars: "ёыэ",
            PreferredChars: "ъ"),

        new("uk", ScriptFamily.Cyrillic,
            Stopwords:
            [
                "і", "в", "у", "не", "на", "що", "як", "це", "до", "та",
                "з", "із", "за", "від", "для", "але", "він", "вона", "вони", "ми",
                "ви", "ти", "я", "його", "її", "їх", "мене", "тебе", "нас", "вас",
                "було", "була", "були", "буде", "бути", "є", "немає", "так", "ні", "чи",
                "або", "якщо", "коли", "де", "чому", "хто", "дуже", "добре", "погано", "можна",
                "треба", "привіт", "дякую", "будь", "ласка", "добрий", "день", "справи", "сьогодні", "завтра",
                "ще", "вже", "теж", "також", "про", "при", "між", "під", "над", "через",
            ],
            Ngrams:
            [
                "_що", "що_", "_це", "це_", "ння", "ня_", "ість", "сть", "ськ", "ого",
                "го_", "від", "ід_", "для", "ля_", "але", "ле_", "як_", "_як", "при",
                "віт", "дяк", "яку", "кую", "ую_", "дуж", "уже", "же_", "доб", "обр",
                "бре", "спра", "пра", "рав", "ави", "ви_", "мож", "ожн", "жна", "тре",
                "реб", "еба", "сьо", "ого", "дні", "зав", "втр", "буд", "уде", "ути",
            ],
            UniqueChars: "їєґ",
            PreferredChars: "і"),

        new("be", ScriptFamily.Cyrillic,
            Stopwords:
            [
                "і", "у", "ў", "не", "на", "што", "як", "гэта", "да", "з",
                "за", "ад", "для", "але", "ён", "яна", "яны", "мы", "вы", "ты",
                "я", "яго", "яе", "іх", "мяне", "цябе", "нас", "вас", "было", "была",
                "былі", "будзе", "быць", "ёсць", "няма", "так", "не", "ці", "або", "калі",
                "дзе", "чаму", "хто", "вельмі", "добра", "можна", "трэба", "прывітанне", "дзякуй", "ласка",
                "добры", "дзень", "справы", "сёння", "заўтра", "яшчэ", "ужо", "таксама", "пра", "пры",
            ],
            Ngrams:
            [
                "што", "то_", "гэт", "эта", "та_", "дзя", "зяк", "яку", "куй", "уй_",
                "вел", "ель", "льмі", "мі_", "калі", "алі", "лі_", "доб", "обр", "бра",
                "ра_", "пры", "рыві", "віта", "тан", "нне", "не_", "спра", "пра", "авы",
                "трэ", "рэб", "эба", "сё", "ённ", "ння", "заў", "аўт", "ўтр", "ёсц",
            ],
            UniqueChars: "ў",
            PreferredChars: "і"),

        new("bg", ScriptFamily.Cyrillic,
            Stopwords:
            [
                "и", "в", "на", "да", "се", "не", "за", "от", "с", "че",
                "като", "това", "е", "са", "ще", "как", "ако", "но", "при", "по",
                "защото", "той", "тя", "то", "те", "аз", "ти", "ние", "вие", "съм",
                "си", "сме", "сте", "беше", "бъде", "има", "няма", "много", "добре", "благодаря",
                "моля", "здравей", "здравейте", "добър", "ден", "утро", "вечер", "днес", "утре", "сега",
                "кой", "какво", "къде", "кога", "защо", "може", "трябва", "един", "една", "които",
            ],
            Ngrams:
            [
                "_да", "да_", "_се", "се_", "ще_", "_ще", "тов", "ова", "ва_", "кат",
                "ато", "то_", "съм", "ъм_", "благ", "лаго", "год", "дар", "аря", "здра",
                "рав", "аве", "вей", "доб", "объ", "бър", "бре", "мно", "ног", "ого",
                "няма", "яма", "има", "тря", "ряб", "ябв", "бва", "ва_", "ът_", "ите",
                "ата", "ото", "ете", "кои", "оит", "ито", "защ", "ащо", "ото", "къд",
            ],
            PreferredChars: "ъ"),

        new("sr", ScriptFamily.Cyrillic,
            Stopwords:
            [
                "и", "у", "да", "је", "се", "не", "на", "за", "од", "са",
                "су", "као", "што", "али", "ово", "то", "он", "она", "они", "ја",
                "ти", "ми", "ви", "сам", "си", "смо", "сте", "био", "била", "било",
                "бити", "има", "нема", "хвала", "молим", "здраво", "добро", "много", "веома", "како",
                "где", "када", "зашто", "ко", "шта", "који", "која", "које", "данас", "сутра",
            ],
            Ngrams:
            [
                "_је", "је_", "_су", "су_", "сам", "ам_", "хвал", "вала", "ала_", "моли",
                "оли", "лим", "здра", "рав", "аво", "вео", "еом", "ома", "ово", "во_",
                "као", "ао_", "што", "то_", "кој", "оји", "оја", "оје", "дан", "ана",
                "нас", "сут", "утра", "био", "ио_", "била", "има", "нема", "заш", "ашт",
            ],
            UniqueChars: "ћђ"),

        // ---- Arabic script -----------------------------------------------
        new("ar", ScriptFamily.Arabic,
            Stopwords:
            [
                "في", "من", "على", "إلى", "الى", "أن", "ان", "هذا", "هذه", "التي",
                "الذي", "مع", "عن", "كان", "لا", "ما", "هو", "هي", "هم", "نحن",
                "أنت", "انت", "أنا", "انا", "كل", "بين", "بعد", "قبل", "عند", "أو",
                "او", "ثم", "لكن", "كيف", "متى", "أين", "لماذا", "نعم", "شكرا", "مرحبا",
            ],
            Ngrams:
            [
                "_ال", "ال", "ين_", "ون_", "ات_", "ية_", "في_", "من_", "على", "إلى",
                "هذا", "كان", "ليس", "شكرا", "مرحب",
            ]),

        new("fa", ScriptFamily.Arabic,
            Stopwords:
            [
                "در", "به", "از", "که", "این", "آن", "را", "با", "برای", "است",
                "هست", "بود", "شد", "می", "من", "تو", "او", "ما", "شما", "آنها",
                "ولی", "اما", "یا", "اگر", "چرا", "چطور", "کجا", "کی", "بله", "نه",
                "سلام", "ممنون", "متشکرم", "لطفا", "خوب", "خیلی", "همه", "یک", "دو", "چند",
            ],
            Ngrams:
            [
                "است", "ست_", "می", "های", "ای_", "ان_", "برای", "رای", "این", "ین_",
                "سلام", "ممن", "خوب", "خیلی", "چند",
            ],
            UniqueChars: "پچژگ"),

        new("ur", ScriptFamily.Arabic,
            Stopwords:
            [
                "میں", "کے", "کی", "کا", "کو", "سے", "ہے", "ہیں", "تھا", "تھی",
                "اور", "یہ", "وہ", "اس", "پر", "نے", "کہ", "بھی", "نہیں", "ہاں",
                "جی", "آپ", "تم", "ہم", "کیا", "کیوں", "کب", "کہاں", "کیسے", "شکریہ",
                "سلام", "بہت", "اچھا", "ٹھیک", "سب", "ایک", "دو", "کرنا", "ہونا", "رہا",
            ],
            Ngrams:
            [
                "ہیں", "یں_", "میں", "کے_", "کی_", "کا_", "کو_", "سے_", "ہے_", "نہی",
                "ہاں", "شکر", "بہت", "اچھ", "ٹھی",
            ],
            UniqueChars: "ٹڈڑںےھہ"),
        ];

        public static readonly uint[] ScriptCandidateMasks = new uint[ScriptCount];
        public static readonly uint DiacriticFreeLatinMask;
        public static readonly string[] ProfileIsos = new string[Profiles.Length];
        public static readonly FrozenDictionary<string, WeightedHit> StopwordIndex;
        public static readonly FrozenDictionary<string, WeightedHit>.AlternateLookup<ReadOnlySpan<char>> StopwordLookup;
        public static readonly FrozenDictionary<string, WeightedHit> NgramIndex;
        public static readonly FrozenDictionary<string, WeightedHit>.AlternateLookup<ReadOnlySpan<char>> NgramLookup;
        public static readonly CharSignalMask[] CharFastTable = new CharSignalMask[CharFastTableSize];
        public static readonly FrozenDictionary<char, CharSignalMask> CharFallbackIndex;

        static Tables()
    {
        if (Profiles.Length > 32)
            throw new InvalidOperationException("Profiles count exceeds 32-bit candidate mask capacity.");

        var tempStopwords = new Dictionary<string, uint>(StringComparer.Ordinal);
        var tempNgrams = new Dictionary<string, uint>(StringComparer.Ordinal);
        var tempUniqueChars = new Dictionary<char, uint>();
        var tempPreferredChars = new Dictionary<char, uint>();
        uint diacriticFreeLatin = 0;

        for (var i = 0; i < Profiles.Length; i++)
        {
            var p = Profiles[i];
            var bit = 1u << i;
            ProfileIsos[i] = p.Iso;
            ScriptCandidateMasks[(int)p.Script] |= bit;
            if (p.Script == ScriptFamily.Latin && !p.UsesDiacritics)
                diacriticFreeLatin |= bit;

            foreach (var ch in p.UniqueChars)
                tempUniqueChars[ch] = tempUniqueChars.GetValueOrDefault(ch) | bit;

            foreach (var ch in p.PreferredChars)
                tempPreferredChars[ch] = tempPreferredChars.GetValueOrDefault(ch) | bit;

            foreach (var sw in p.Stopwords)
                tempStopwords[sw] = tempStopwords.GetValueOrDefault(sw) | bit;

            foreach (var ng in p.Ngrams)
                tempNgrams[ng] = tempNgrams.GetValueOrDefault(ng) | bit;
        }

        DiacriticFreeLatinMask = diacriticFreeLatin;

        var swDict = new Dictionary<string, WeightedHit>(tempStopwords.Count, StringComparer.Ordinal);
        foreach (var (word, mask) in tempStopwords)
            swDict[word] = new WeightedHit(mask, 6.0 / BitOperations.PopCount(mask));
        StopwordIndex = swDict.ToFrozenDictionary(StringComparer.Ordinal);
        StopwordLookup = StopwordIndex.GetAlternateLookup<ReadOnlySpan<char>>();

        var ngDict = new Dictionary<string, WeightedHit>(tempNgrams.Count, StringComparer.Ordinal);
        foreach (var (ng, mask) in tempNgrams)
        {
            var baseWeight = ng.Length switch { 2 => 1.2, 3 => 2.2, _ => 2.8 };
            ngDict[ng] = new WeightedHit(mask, baseWeight / BitOperations.PopCount(mask));
        }
        NgramIndex = ngDict.ToFrozenDictionary(StringComparer.Ordinal);
        NgramLookup = NgramIndex.GetAlternateLookup<ReadOnlySpan<char>>();

        var fallbackChars = new Dictionary<char, CharSignalMask>();
        var allChars = new HashSet<char>(tempUniqueChars.Keys);
        allChars.UnionWith(tempPreferredChars.Keys);
        foreach (var ch in allChars)
        {
            var signal = new CharSignalMask(
                tempUniqueChars.GetValueOrDefault(ch),
                tempPreferredChars.GetValueOrDefault(ch));
            if (ch < CharFastTableSize)
                CharFastTable[ch] = signal;
            else
                fallbackChars[ch] = signal;
        }
        CharFallbackIndex = fallbackChars.ToFrozenDictionary();
        }
    }

    /// <summary>
    /// Detects the language ISO-639-1 code locally with zero API tokens.
    /// Returns null when the input is too ambiguous (e.g. a single shared word or unsupported script).
    /// </summary>
    public static string? DetectUnambiguous(string? text) =>
        TryDetectCore(text.AsSpan(), out var iso, out _) ? iso : null;

    /// <summary>
    /// Detects the language and returns a confidence score in [0, 1], or null when ambiguous.
    /// </summary>
    public static LanguageDetectionResult? Detect(string? text) =>
        TryDetectCore(text.AsSpan(), out var iso, out var confidence)
            ? new LanguageDetectionResult(iso, confidence)
            : null;

    /// <summary>
    /// Checks script compatibility with <paramref name="sourceIso"/> and, when incompatible,
    /// performs local language detection in the same pass without rescanning <paramref name="text"/>.
    /// </summary>
    public static bool CheckScriptAndDetect(string? text, string? sourceIso, out LanguageDetectionResult? detected)
    {
        detected = null;
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sourceIso) ||
            string.Equals(sourceIso, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = ExpectedScriptFor(sourceIso.AsSpan());
        if (expected is null) return false;

        var span = text.AsSpan();
        Span<int> scriptCounts = stackalloc int[ScriptCount];
        ScanScripts(span, scriptCounts, out var totalLetters, out var hasVietnameseChar, out var hasUrlOrEmail);
        if (totalLetters == 0) return false;

        if (!IsExpectedScriptMismatch(scriptCounts, totalLetters, expected.Value))
            return false;

        if (TryDetectFromScanned(span, scriptCounts, totalLetters, hasVietnameseChar, hasUrlOrEmail, out var iso, out var confidence))
            detected = new LanguageDetectionResult(iso, confidence);
        return true;
    }

    static bool TryDetectCore(ReadOnlySpan<char> text, out string iso, out double confidence)
    {
        iso = string.Empty;
        confidence = 0;
        if (text.IsWhiteSpace()) return false;

        Span<int> scriptCounts = stackalloc int[ScriptCount];
        ScanScripts(text, scriptCounts, out var totalLetters, out var hasVietnameseChar, out var hasUrlOrEmail);
        if (totalLetters == 0) return false;

        return TryDetectFromScanned(text, scriptCounts, totalLetters, hasVietnameseChar, hasUrlOrEmail, out iso, out confidence);
    }

    static bool TryDetectFromScanned(
        ReadOnlySpan<char> text,
        ReadOnlySpan<int> scriptCounts,
        int totalLetters,
        bool hasVietnameseChar,
        bool hasUrlOrEmail,
        out string iso,
        out double confidence)
    {
        // 1. Unique scripts (instant 100% identification, 0 tokens).
        // Even a single Kana or >=2 Hangul/Han characters mixed with English product names
        // (e.g. "TypeScriptのUIを改善してGitHubに公開したい") identifies the language.
        var kana = scriptCounts[(int)ScriptFamily.Kana];
        var han = scriptCounts[(int)ScriptFamily.Han];
        var hangul = scriptCounts[(int)ScriptFamily.Hangul];
        var cyrillic = scriptCounts[(int)ScriptFamily.Cyrillic];
        var arabic = scriptCounts[(int)ScriptFamily.Arabic];
        var latin = scriptCounts[(int)ScriptFamily.Latin];

        var jaCount = kana + han;
        if (kana >= 1 &&
            cyrillic * 2 <= jaCount &&
            arabic * 2 <= jaCount &&
            hangul * 2 <= jaCount &&
            (jaCount * 10 >= totalLetters * 3 || (totalLetters <= 16 && cyrillic == 0 && arabic == 0 && hangul == 0)))
        {
            iso = "ja";
            confidence = 1.0;
            return true;
        }

        if (hangul >= 2 &&
            cyrillic * 2 <= hangul &&
            arabic * 2 <= hangul &&
            jaCount * 2 <= hangul &&
            hangul * 10 >= totalLetters * 2)
        {
            iso = "ko";
            confidence = 1.0;
            return true;
        }

        if (han >= 2 &&
            kana == 0 &&
            cyrillic * 2 <= han &&
            arabic * 2 <= han &&
            hangul * 2 <= han &&
            han * 10 >= totalLetters * 3)
        {
            iso = "zh";
            confidence = 1.0;
            return true;
        }

        // A unique script can only reach >= 60% if none of the shared scripts exceed 40%.
        if (latin * 10 <= totalLetters * 4 &&
            cyrillic * 10 <= totalLetters * 4 &&
            arabic * 10 <= totalLetters * 4 &&
            TryUniqueScript(scriptCounts, totalLetters) is { } uniqueIso)
        {
            iso = uniqueIso;
            confidence = 1.0;
            return true;
        }

        // 2. Shared-script statistical + diacritic classification.
        // Prefer Cyrillic / Arabic over Latin when Latin is likely embedded tech terms/names (>=25% non-Latin).
        var cjk = jaCount + hangul;
        ScriptFamily dominantScript;
        if (cyrillic >= 3 && cyrillic * 10 >= totalLetters * 2.5 && cyrillic >= arabic && cyrillic > cjk)
            dominantScript = ScriptFamily.Cyrillic;
        else if (arabic >= 3 && arabic * 10 >= totalLetters * 2.5 && arabic > cjk)
            dominantScript = ScriptFamily.Arabic;
        else if (latin * 10 >= totalLetters * 5 && latin > cjk * 2)
            dominantScript = ScriptFamily.Latin;
        else
        {
            iso = string.Empty;
            confidence = 0;
            return false;
        }

        // Vietnamese tone-marked Latin letters are practically 100% unique.
        if (dominantScript == ScriptFamily.Latin && hasVietnameseChar)
        {
            iso = "vi";
            confidence = 0.99;
            return true;
        }

        return ScoreSharedScript(text, dominantScript, totalLetters, hasUrlOrEmail, out iso, out confidence);
    }

    static bool ScoreSharedScript(
        ReadOnlySpan<char> text,
        ScriptFamily script,
        int totalLetters,
        bool hasUrlOrEmail,
        out string iso,
        out double confidence)
    {
        iso = string.Empty;
        confidence = 0;

        var candidateMask = Tables.ScriptCandidateMasks[(int)script];
        if (candidateMask == 0) return false;

        Span<double> scores = stackalloc double[Tables.Profiles.Length];
        Span<int> hits = stackalloc int[Tables.Profiles.Length];
        Span<int> strongHits = stackalloc int[Tables.Profiles.Length];
        Span<int> uniqueCharHits = stackalloc int[Tables.Profiles.Length];

        var hasLatinDiacritics = false;
        var scoredLetters = 0;

        if (!hasUrlOrEmail)
        {
            ScoreSegment(text, candidateMask, scores, hits, strongHits, uniqueCharHits, ref hasLatinDiacritics, ref scoredLetters);
        }
        else
        {
            var pos = 0;
            while (TryNextToken(text, ref pos, out var token) && scoredLetters < MaxScoreLetters)
            {
                if (IsUrlOrEmail(token)) continue;
                ScoreSegment(token, candidateMask, scores, hits, strongHits, uniqueCharHits, ref hasLatinDiacritics, ref scoredLetters);
            }
        }

        // Mild penalty for diacritic-free languages (e.g. English/Dutch/Indonesian) when the text
        // contains Latin diacritics.
        if (script == ScriptFamily.Latin && hasLatinDiacritics)
        {
            var penMask = Tables.DiacriticFreeLatinMask & candidateMask;
            while (penMask != 0)
            {
                var idx = BitOperations.TrailingZeroCount(penMask);
                penMask &= penMask - 1;
                scores[idx] -= 2.2;
            }
        }

        // Find top two candidates.
        var bestIdx = -1;
        var bestScore = double.NegativeInfinity;
        var secondScore = double.NegativeInfinity;
        var cand = candidateMask;
        while (cand != 0)
        {
            var idx = BitOperations.TrailingZeroCount(cand);
            cand &= cand - 1;
            var s = scores[idx];
            if (s > bestScore)
            {
                secondScore = bestScore;
                bestScore = s;
                bestIdx = idx;
            }
            else if (s > secondScore)
            {
                secondScore = s;
            }
        }

        if (bestIdx < 0 || bestScore <= 0) return false;

        // Require clear margin over the runner-up and a minimum evidence threshold.
        var clampedSecond = Math.Max(0.0, secondScore);
        var margin = bestScore - clampedSecond;
        var relativeMargin = margin / Math.Max(bestScore, 1.0);
        var bestHits = hits[bestIdx];

        // Short single words or proper nouns with no stopwords/diacritics and low n-gram evidence stay ambiguous.
        if (bestScore < 3.2 && bestHits < 2)
            return false;

        if (strongHits[bestIdx] == 0 && (bestScore < 8.0 || bestHits < 5))
            return false;

        // If exclusive character(s) match cleanly and no other candidate shares them, accept even short text.
        var hasStrongMargin = margin >= 2.2 || relativeMargin >= 0.22;
        if (!hasStrongMargin)
            return false;

        // Normalize confidence into (0.5, 0.99].
        confidence = Math.Clamp(0.55 + relativeMargin * 0.44, 0.55, 0.99);
        if (totalLetters < 5 && uniqueCharHits[bestIdx] == 0 && bestScore < 6.0)
            return false;

        iso = Tables.ProfileIsos[bestIdx];
        return true;
    }

    static void ScoreSegment(
        ReadOnlySpan<char> segment,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits,
        Span<int> uniqueCharHits,
        ref bool hasLatinDiacritics,
        ref int scoredLetters)
    {
        Span<char> stackBuf = stackalloc char[StackWordBufLen];
        char[]? rentedBuf = null;
        var wordBuf = stackBuf;
        var wordLen = 0;

        try
        {
            for (var i = 0; i < segment.Length && scoredLetters < MaxScoreLetters;)
            {
                var c = segment[i];
                if (c <= 127)
                {
                    if ((uint)(c - 'a') <= ('z' - 'a'))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = c;
                        scoredLetters++;
                        i++;
                        continue;
                    }
                    if ((uint)(c - 'A') <= ('Z' - 'A'))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = (char)(c | 0x20);
                        scoredLetters++;
                        i++;
                        continue;
                    }
                    if (c == '\'' && wordLen > 0 && IsNextRuneLetter(segment[(i + 1)..]))
                    {
                        EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                        wordBuf[1 + wordLen++] = '\'';
                        i++;
                        continue;
                    }
                    if (wordLen > 0)
                    {
                        ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
                        wordLen = 0;
                    }
                    i++;
                    continue;
                }

                Rune.DecodeFromUtf16(segment[i..], out var rune, out var consumed);
                i += consumed;

                if (Rune.IsLetter(rune))
                {
                    if (Classify(rune) == ScriptFamily.Latin)
                        hasLatinDiacritics = true;
                    scoredLetters++;
                    var lower = Rune.ToLowerInvariant(rune);

                    if (lower.IsBmp && lower.Value > 127)
                    {
                        if (TryGetCharSignal((char)lower.Value, out var sig))
                            ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: true);
                    }
                    else if (rune.IsBmp && rune.Value > 127 && TryGetCharSignal((char)rune.Value, out var sig))
                    {
                        ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: true);
                    }

                    EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 4);
                    wordLen += lower.EncodeToUtf16(wordBuf[(1 + wordLen)..]);
                }
                else if (rune.Value == '\u2019' && wordLen > 0 && IsNextRuneLetter(segment[i..]))
                {
                    EnsureWordCapacity(ref wordBuf, ref rentedBuf, wordLen + 3);
                    wordBuf[1 + wordLen++] = '\'';
                }
                else
                {
                    if (wordLen > 0)
                    {
                        ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
                        wordLen = 0;
                    }

                    if (rune.IsBmp)
                    {
                        var ch = (char)rune.Value;
                        if (ch > 127 && TryGetCharSignal(ch, out var sig) && sig.UniqueMask != 0)
                            ApplyCharSignal(sig, candidateMask, scores, hits, strongHits, uniqueCharHits, includePreferred: false);
                    }
                }
            }

            if (wordLen > 0)
                ScoreWord(wordBuf, wordLen, candidateMask, scores, hits, strongHits);
        }
        finally
        {
            if (rentedBuf is not null)
                ArrayPool<char>.Shared.Return(rentedBuf);
        }
    }

    static void EnsureWordCapacity(ref Span<char> wordBuf, ref char[]? rentedBuf, int required)
    {
        if (required <= wordBuf.Length) return;
        var nextSize = Math.Max(required, wordBuf.Length * 2);
        var next = ArrayPool<char>.Shared.Rent(nextSize);
        wordBuf.CopyTo(next);
        if (rentedBuf is not null)
            ArrayPool<char>.Shared.Return(rentedBuf);
        rentedBuf = next;
        wordBuf = next;
    }

    static bool IsNextRuneLetter(ReadOnlySpan<char> rest)
    {
        if (rest.IsEmpty) return false;
        var c = rest[0];
        if (c <= 127)
            return (uint)((c | 0x20) - 'a') <= ('z' - 'a');
        Rune.DecodeFromUtf16(rest, out var nextRune, out _);
        return Rune.IsLetter(nextRune);
    }

    static bool TryGetCharSignal(char ch, out CharSignalMask signal)
    {
        if (ch < CharFastTableSize)
        {
            signal = Tables.CharFastTable[ch];
            return (signal.UniqueMask | signal.PreferredMask) != 0;
        }
        return Tables.CharFallbackIndex.TryGetValue(ch, out signal);
    }

    static void ApplyCharSignal(
        CharSignalMask signal,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits,
        Span<int> uniqueCharHits,
        bool includePreferred)
    {
        var uMask = signal.UniqueMask & candidateMask;
        while (uMask != 0)
        {
            var idx = BitOperations.TrailingZeroCount(uMask);
            uMask &= uMask - 1;
            var seen = ++uniqueCharHits[idx];
            // Strong reward for exclusive letters, diminishing after first few to resist loanwords.
            scores[idx] += seen <= 2 ? 7.0 : 2.0;
            hits[idx]++;
            strongHits[idx]++;
        }

        if (!includePreferred) return;

        var pMask = signal.PreferredMask & candidateMask;
        while (pMask != 0)
        {
            var idx = BitOperations.TrailingZeroCount(pMask);
            pMask &= pMask - 1;
            scores[idx] += 2.8;
            hits[idx]++;
            strongHits[idx]++;
        }
    }

    static void ScoreWord(
        Span<char> wordBuf,
        int wordLen,
        uint candidateMask,
        Span<double> scores,
        Span<int> hits,
        Span<int> strongHits)
    {
        wordBuf[0] = '_';
        wordBuf[wordLen + 1] = '_';

        if (Tables.StopwordLookup.TryGetValue(wordBuf.Slice(1, wordLen), out var swHit))
        {
            var mask = swHit.LangMask & candidateMask;
            while (mask != 0)
            {
                var idx = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                scores[idx] += swHit.Weight;
                hits[idx]++;
                strongHits[idx]++;
            }
        }

        var padded = wordBuf.Slice(0, wordLen + 2);
        var paddedLen = padded.Length;
        for (var i = 0; i <= paddedLen - 2; i++)
        {
            for (var n = 2; n <= 4 && i + n <= paddedLen; n++)
            {
                if (!Tables.NgramLookup.TryGetValue(padded.Slice(i, n), out var ngHit)) continue;
                var mask = ngHit.LangMask & candidateMask;
                while (mask != 0)
                {
                    var idx = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    scores[idx] += ngHit.Weight;
                    hits[idx]++;
                }
            }
        }
    }

    /// <summary>
    /// True when <paramref name="text"/> is predominantly written in a Unicode script that cannot
    /// represent <paramref name="sourceIso"/> (e.g. Russian Cyrillic text when Japanese or English is selected).
    /// </summary>
    public static bool IsScriptIncompatible(string? text, string? sourceIso)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(sourceIso) ||
            string.Equals(sourceIso, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = ExpectedScriptFor(sourceIso.AsSpan());
        if (expected is null) return false;

        Span<int> scriptCounts = stackalloc int[ScriptCount];
        ScanScripts(text.AsSpan(), scriptCounts, out var totalLetters, out _, out _);
        if (totalLetters == 0) return false;

        return IsExpectedScriptMismatch(scriptCounts, totalLetters, expected.Value);
    }

    static bool IsExpectedScriptMismatch(ReadOnlySpan<int> scriptCounts, int totalLetters, ScriptFamily expected)
    {
        if (expected == ScriptFamily.Han)
        {
            var kana = scriptCounts[(int)ScriptFamily.Kana];
            if (kana >= 2 && kana * 10 >= totalLetters)
                return true;
        }
        var matching = expected == ScriptFamily.Kana
            ? scriptCounts[(int)ScriptFamily.Kana] + scriptCounts[(int)ScriptFamily.Han]
            : scriptCounts[(int)expected];
        return matching * 10 < totalLetters * 2;
    }

    static ScriptFamily? ExpectedScriptFor(ReadOnlySpan<char> iso)
    {
        var sep = iso.IndexOf('_');
        if (sep >= 0) iso = iso[..sep];
        return IsoToScriptLookup.TryGetValue(iso, out var script) ? script : null;
    }

    /// <summary>
    /// Picks a target language when the detected source language matches the current target,
    /// using the opposite language from settings or recent history. Returns null if no alternative
    /// paired language is known and detected is already English.
    /// </summary>
    public static string? ResolveSmartTarget(
        string detectedIso,
        string currentTargetIso,
        AppSettings settings,
        IReadOnlyList<HistoryEntry>? history)
    {
        if (!string.Equals(detectedIso, currentTargetIso, StringComparison.OrdinalIgnoreCase))
            return currentTargetIso;

        if (!string.IsNullOrWhiteSpace(settings.SourceLang) &&
            !string.Equals(settings.SourceLang, "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.SourceLang, detectedIso, StringComparison.OrdinalIgnoreCase))
            return settings.SourceLang;

        if (history is not null)
        {
            foreach (var entry in history)
            {
                if (!string.IsNullOrWhiteSpace(entry.To) &&
                    !string.Equals(entry.To, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(entry.To, detectedIso, StringComparison.OrdinalIgnoreCase))
                    return entry.To;
                if (!string.IsNullOrWhiteSpace(entry.From) &&
                    !string.Equals(entry.From, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(entry.From, detectedIso, StringComparison.OrdinalIgnoreCase))
                    return entry.From;
            }
        }

        if (settings.FavoriteLanguages is { Count: > 0 } favorites)
        {
            foreach (var fav in favorites)
            {
                if (Languages.CanonicalIso(fav) is { } canonical &&
                    !string.Equals(canonical, detectedIso, StringComparison.OrdinalIgnoreCase))
                    return canonical;
            }
        }

        return string.Equals(detectedIso, "en", StringComparison.OrdinalIgnoreCase) ? null : "en";
    }

    static string? TryUniqueScript(ReadOnlySpan<int> counts, int total)
    {
        var threshold = total * 0.6;
        for (var i = 0; i < UniqueScriptIsoByFamily.Length; i++)
        {
            var iso = UniqueScriptIsoByFamily[i];
            if (iso is not null && counts[i] >= threshold)
                return iso;
        }
        return null;
    }

    static void ScanScripts(
        ReadOnlySpan<char> text,
        Span<int> scriptCounts,
        out int totalLetters,
        out bool hasVietnameseChar,
        out bool hasUrlOrEmail)
    {
        totalLetters = 0;
        hasVietnameseChar = false;
        hasUrlOrEmail = false;
        var pos = 0;
        while (TryNextToken(text, ref pos, out var token))
        {
            if (IsUrlOrEmail(token))
            {
                hasUrlOrEmail = true;
                continue;
            }

            for (var i = 0; i < token.Length;)
            {
                var c = token[i];
                if (c <= 127)
                {
                    i++;
                    if ((uint)((c | 0x20) - 'a') <= ('z' - 'a'))
                    {
                        scriptCounts[(int)ScriptFamily.Latin]++;
                        if (++totalLetters >= MaxScanLetters) return;
                    }
                    continue;
                }

                Rune.DecodeFromUtf16(token[i..], out var rune, out var consumed);
                i += consumed;
                if (!Rune.IsLetter(rune)) continue;

                var cp = rune.Value;
                if (cp is 0x01A0 or 0x01A1 or 0x01AF or 0x01B0 or (>= 0x1EA0 and <= 0x1EF9))
                    hasVietnameseChar = true;

                var script = Classify(rune);
                scriptCounts[(int)script]++;
                if (++totalLetters >= MaxScanLetters) return;
            }
        }
    }

    static bool TryNextToken(ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> token)
    {
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;
        if (pos >= text.Length)
        {
            token = default;
            return false;
        }

        var start = pos;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
            pos++;
        token = text[start..pos];
        return true;
    }

    static bool IsUrlOrEmail(ReadOnlySpan<char> token)
    {
        token = token.Trim("(<[\"'");
        if (token.Length >= 4)
        {
            var c0 = (char)(token[0] | 0x20);
            if (c0 == 'h')
            {
                if (token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    token.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (c0 == 'w' && token.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return token.Contains('@') && token.Contains('.');
    }

    static ScriptFamily Classify(Rune rune)
    {
        var cp = rune.Value;
        if (cp < 0x0700)
        {
            if (cp is (>= 0x0041 and <= 0x007A) or (>= 0x00C0 and <= 0x024F)) return ScriptFamily.Latin;
            if (cp is >= 0x0400 and <= 0x052F) return ScriptFamily.Cyrillic;
            if (cp is >= 0x0600 and <= 0x06FF) return ScriptFamily.Arabic;
            if (cp is >= 0x0370 and <= 0x03FF) return ScriptFamily.Greek;
            if (cp is >= 0x0590 and <= 0x05FF) return ScriptFamily.Hebrew;
            if (cp is >= 0x0530 and <= 0x058F) return ScriptFamily.Armenian;
            return ScriptFamily.Other;
        }

        if (cp is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF)) return ScriptFamily.Han;
        if (cp is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF)) return ScriptFamily.Kana;
        if (cp is (>= 0xAC00 and <= 0xD7AF) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F)) return ScriptFamily.Hangul;
        if (cp is >= 0x1E00 and <= 0x1EFF) return ScriptFamily.Latin;
        if (cp is >= 0x1F00 and <= 0x1FFF) return ScriptFamily.Greek;
        if (cp is (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)) return ScriptFamily.Arabic;
        if (cp is >= 0x0E00 and <= 0x0E7F) return ScriptFamily.Thai;
        if (cp is >= 0x0E80 and <= 0x0EFF) return ScriptFamily.Lao;
        if (cp is >= 0x0900 and <= 0x097F) return ScriptFamily.Devanagari;
        if (cp is >= 0x0980 and <= 0x09FF) return ScriptFamily.Bengali;
        if (cp is >= 0x0A00 and <= 0x0A7F) return ScriptFamily.Gurmukhi;
        if (cp is >= 0x0A80 and <= 0x0AFF) return ScriptFamily.Gujarati;
        if (cp is >= 0x0B00 and <= 0x0B7F) return ScriptFamily.Oriya;
        if (cp is >= 0x0B80 and <= 0x0BFF) return ScriptFamily.Tamil;
        if (cp is >= 0x0C00 and <= 0x0C7F) return ScriptFamily.Telugu;
        if (cp is >= 0x0C80 and <= 0x0CFF) return ScriptFamily.Kannada;
        if (cp is >= 0x0D00 and <= 0x0D7F) return ScriptFamily.Malayalam;
        if (cp is >= 0x0D80 and <= 0x0DFF) return ScriptFamily.Sinhala;
        if (cp is >= 0x1000 and <= 0x109F) return ScriptFamily.Burmese;
        if (cp is >= 0x1780 and <= 0x17FF) return ScriptFamily.Khmer;
        if (cp is >= 0x1200 and <= 0x137F) return ScriptFamily.Ethiopic;
        if (cp is (>= 0x10A0 and <= 0x10FF) or (>= 0x1C90 and <= 0x1CBF)) return ScriptFamily.Georgian;
        return ScriptFamily.Other;
    }
}
