using System;
using System.Collections.Frozen;
using System.Collections.Generic;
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

    static readonly HashSet<string> LatinLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "es", "fr", "de", "it", "pt", "nl", "pl", "cs", "sk", "sl", "hr",
        "ro", "hu", "fi", "sv", "da", "no", "nb", "nn", "is", "et", "lv", "lt",
        "tr", "az", "id", "ms", "vi", "tl", "sw", "af", "ca", "gl", "eu", "ga",
        "cy", "mt", "sq", "bs", "la", "eo", "fil", "ceb", "haw", "ht", "jv",
        "mg", "mi", "sm", "sn", "so", "su", "xh", "yo", "zu",
    };

    static readonly HashSet<string> CyrillicLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "tg", "mn", "uz",
        "ab", "av", "ba", "bua", "ce", "cu", "cv", "os", "sah", "tt", "tyv",
    };

    static readonly HashSet<string> ArabicLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "fa", "ur", "ps", "sd", "ug", "ckb", "ku", "bal", "dv",
    };

    static readonly HashSet<string> DevanagariLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "hi", "mr", "ne", "sa", "bho", "bh", "mai", "doi", "kok", "ava",
    };

    sealed record LanguageProfile(
        string Iso,
        ScriptFamily Script,
        string[] Stopwords,
        string[] Ngrams,
        string UniqueChars = "",
        string PreferredChars = "",
        bool UsesDiacritics = true);

    static readonly LanguageProfile[] Profiles =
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
                "ng_", "_ng", "nh_", "như", "chà", "ào_", "cảm", "ảm_", "ơn_", "không",
                "ông", "đượ", "ược", "ười", "ườ", "chú", "úng", "nhữ", "ững", "này",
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
                "ver", "mit", "it_", "ist", "st_", "auf", "für", "nicht", "sic", "che",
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
                "días", "dias", "noches", "tardes", "amigo", "por favor", "qué", "cómo", "estás", "estas",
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
                "ng_", "_ng", "nh_", "như", "chà", "ào_", "cảm", "ảm_", "ơn_", "không",
                "ông", "đượ", "ược", "ười", "ườ", "chú", "úng", "nhữ", "ững", "này",
                "ày_", "với", "ới_", "tôi", "ôi_", "bạn", "ạn_", "xin", "in_", "rất",
            ],
            UniqueChars: "ơưđ",
            PreferredChars: "ăâêô"),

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
                "od", "po", "nie", "nie je", "sú", "su", "som", "si", "sme", "ste",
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
                "pent", "tru", "entru", "est", "ste", "te_", "sun", "unt", "care", "are_",
                "mul", "ulț", "țum", "ume", "esc", "sc_", "bun", "ună", "ziu", "iua",
                "foa", "oar", "art", "rte", "din", "in_", "în_", "și_", "că_", "pentru",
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
                "hyvä", "hyva", "hyvää", "kiitos", "ole hyvä", "moi", "hei", "terve", "kyllä", "kylla",
                "paljon", "todella", "hyvin", "nyt", "tänään", "tanaan", "huomenna", "kaikki", "vain", "myös",
            ],
            Ngrams:
            [
                "ttä", "tta", "on_", "_on", "ei_", "_ei", "ole", "le_", "mut", "utt",
                "tta_", "niin", "iin", "iin_", "hän", "min", "inä", "sin", "hyv", "yvä",
                "kii", "iit", "ito", "tos", "os_", "lloin", "oin", "ssä", "ssa", "sta",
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
                "ng_", "_ng", "nh_", "như", "chà", "ào_", "cảm", "ảm_", "ơn_", "không",
                "ông", "đượ", "ược", "ười", "ườ", "chú", "úng", "nhữ", "ững", "này",
                "ày_", "với", "ới_", "tôi", "ôi_", "bạn", "ạn_", "xin", "in_", "rất",
            ],
            UniqueChars: "ơưđ",
            PreferredChars: "ăâêô"),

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
                "дзе", "чаму", "хто", "вельмі", "добра", "можна", "трэба", "прывітанне", "дзякуй", "калі ласка",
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

    static readonly Dictionary<ScriptFamily, List<int>> ProfilesByScript = [];
    static readonly Dictionary<string, List<(int LangIndex, int Sharing)>> StopwordIndex = new(StringComparer.Ordinal);
    static readonly Dictionary<string, List<(int LangIndex, int Sharing)>> NgramIndex = new(StringComparer.Ordinal);
    static readonly Dictionary<char, List<int>> UniqueCharIndex = [];
    static readonly Dictionary<char, List<int>> PreferredCharIndex = [];

    static LocalLanguageDetector()
    {
        var tempStopwords = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var tempNgrams = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < Profiles.Length; i++)
        {
            var p = Profiles[i];
            if (!ProfilesByScript.TryGetValue(p.Script, out var list))
                ProfilesByScript[p.Script] = list = [];
            list.Add(i);

            foreach (var ch in p.UniqueChars)
            {
                if (!UniqueCharIndex.TryGetValue(ch, out var uList))
                    UniqueCharIndex[ch] = uList = [];
                if (!uList.Contains(i)) uList.Add(i);
            }

            foreach (var ch in p.PreferredChars)
            {
                if (!PreferredCharIndex.TryGetValue(ch, out var prefList))
                    PreferredCharIndex[ch] = prefList = [];
                if (!prefList.Contains(i)) prefList.Add(i);
            }

            foreach (var sw in p.Stopwords)
            {
                if (!tempStopwords.TryGetValue(sw, out var swList))
                    tempStopwords[sw] = swList = [];
                if (!swList.Contains(i)) swList.Add(i);
            }

            foreach (var ng in p.Ngrams)
            {
                if (!tempNgrams.TryGetValue(ng, out var ngList))
                    tempNgrams[ng] = ngList = [];
                if (!ngList.Contains(i)) ngList.Add(i);
            }
        }

        foreach (var (word, langs) in tempStopwords)
            StopwordIndex[word] = langs.ConvertAll(idx => (idx, langs.Count));

        foreach (var (ng, langs) in tempNgrams)
            NgramIndex[ng] = langs.ConvertAll(idx => (idx, langs.Count));
    }

    /// <summary>
    /// Detects the language ISO-639-1 code locally with zero API tokens.
    /// Returns null when the input is too ambiguous (e.g. a single shared word or unsupported script).
    /// </summary>
    public static string? DetectUnambiguous(string? text) =>
        Detect(text)?.Iso;

    /// <summary>
    /// Detects the language and returns a confidence score in [0, 1], or null when ambiguous.
    /// </summary>
    public static LanguageDetectionResult? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var cleaned = StripUrlsAndEmails(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        var totalLetters = 0;
        var scriptCounts = new Dictionary<ScriptFamily, int>();
        var rawChars = new List<char>(cleaned.Length);

        foreach (var rune in cleaned.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                totalLetters++;
                var script = Classify(rune);
                scriptCounts[script] = scriptCounts.GetValueOrDefault(script) + 1;
            }
            if (rune.IsBmp)
                rawChars.Add(char.ToLowerInvariant((char)rune.Value));
        }

        if (totalLetters == 0) return null;

        // 1. Unique scripts (instant 100% identification, 0 tokens).
        // Even a single Kana or >=2 Hangul/Han characters mixed with English product names
        // (e.g. "TypeScriptのUIを改善してGitHubに公開したい") identifies the language.
        var kana = scriptCounts.GetValueOrDefault(ScriptFamily.Kana);
        var han = scriptCounts.GetValueOrDefault(ScriptFamily.Han);
        var hangul = scriptCounts.GetValueOrDefault(ScriptFamily.Hangul);
        if (kana >= 2 || (kana == 1 && (totalLetters <= 16 || (kana + han) * 10 >= totalLetters * 2)))
            return new("ja", 1.0);

        if (hangul >= 2 && hangul * 10 >= totalLetters * 2) return new("ko", 1.0);
        if (han >= 2 && han * 10 >= totalLetters * 3) return new("zh", 1.0);

        if (TryUniqueScript(scriptCounts, totalLetters) is { } uniqueIso)
            return new(uniqueIso, 1.0);

        // 2. Shared-script statistical + diacritic classification.
        // Prefer Cyrillic / Arabic over Latin when Latin is likely embedded tech terms/names (>=25% non-Latin).
        var cyrillic = scriptCounts.GetValueOrDefault(ScriptFamily.Cyrillic);
        var arabic = scriptCounts.GetValueOrDefault(ScriptFamily.Arabic);
        var latin = scriptCounts.GetValueOrDefault(ScriptFamily.Latin);

        ScriptFamily dominantScript;
        if (cyrillic >= 3 && cyrillic * 10 >= totalLetters * 2.5 && cyrillic >= arabic)
            dominantScript = ScriptFamily.Cyrillic;
        else if (arabic >= 3 && arabic * 10 >= totalLetters * 2.5)
            dominantScript = ScriptFamily.Arabic;
        else if (latin * 10 >= totalLetters * 5)
            dominantScript = ScriptFamily.Latin;
        else
            return null;

        // Vietnamese tone-marked Latin letters are practically 100% unique.
        if (dominantScript == ScriptFamily.Latin && HasVietnameseCharacters(cleaned))
            return new("vi", 0.99);

        return ScoreSharedScript(cleaned, dominantScript, totalLetters);
    }

    static LanguageDetectionResult? ScoreSharedScript(string text, ScriptFamily script, int totalLetters)
    {
        if (!ProfilesByScript.TryGetValue(script, out var candidates) || candidates.Count == 0)
            return null;

        var scores = new Dictionary<int, double>(candidates.Count);
        var hits = new Dictionary<int, int>(candidates.Count);
        var strongHits = new Dictionary<int, int>(candidates.Count);
        foreach (var idx in candidates)
        {
            scores[idx] = 0.0;
            hits[idx] = 0;
            strongHits[idx] = 0;
        }

        // Extract words and character signals.
        var words = ExtractWords(text);
        var hasNonAsciiLetters = false;
        var uniqueCharHits = new Dictionary<int, int>();

        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune) || !rune.IsBmp) continue;
            var ch = char.ToLowerInvariant((char)rune.Value);
            if (ch > 127) hasNonAsciiLetters = true;

            if (UniqueCharIndex.TryGetValue(ch, out var uLangs))
            {
                foreach (var idx in uLangs)
                {
                    if (!scores.ContainsKey(idx)) continue;
                    var seen = uniqueCharHits.GetValueOrDefault(idx) + 1;
                    uniqueCharHits[idx] = seen;
                    // Strong reward for exclusive letters, diminishing after first few to resist loanwords.
                    scores[idx] += seen <= 2 ? 7.0 : 2.0;
                    hits[idx]++;
                    strongHits[idx]++;
                }
            }

            if (PreferredCharIndex.TryGetValue(ch, out var pLangs))
            {
                foreach (var idx in pLangs)
                {
                    if (!scores.ContainsKey(idx)) continue;
                    scores[idx] += 2.8;
                    hits[idx]++;
                    strongHits[idx]++;
                }
            }
        }

        // Mild penalty for diacritic-free languages (e.g. English/Dutch/Indonesian) when the text
        // contains Latin diacritics.
        if (script == ScriptFamily.Latin && hasNonAsciiLetters)
        {
            foreach (var idx in candidates)
            {
                if (!Profiles[idx].UsesDiacritics)
                    scores[idx] -= 2.2;
            }
        }

        // Stopword scoring with automatic IDF weighting.
        foreach (var word in words)
        {
            if (!StopwordIndex.TryGetValue(word, out var matches)) continue;
            foreach (var (idx, sharing) in matches)
            {
                if (!scores.ContainsKey(idx)) continue;
                var weight = 6.0 / sharing;
                scores[idx] += weight;
                hits[idx]++;
                strongHits[idx]++;
            }
        }

        // Padded character n-gram scoring with automatic IDF weighting.
        var ngramCount = 0;
        foreach (var word in words)
        {
            var padded = $"_{word}_";
            for (var n = 2; n <= 4; n++)
            {
                if (padded.Length < n) continue;
                for (var i = 0; i <= padded.Length - n; i++)
                {
                    var ng = padded.Substring(i, n);
                    ngramCount++;
                    if (!NgramIndex.TryGetValue(ng, out var matches)) continue;
                    foreach (var (idx, sharing) in matches)
                    {
                        if (!scores.ContainsKey(idx)) continue;
                        var baseWeight = n switch { 2 => 1.2, 3 => 2.2, _ => 2.8 };
                        scores[idx] += baseWeight / sharing;
                        hits[idx]++;
                    }
                }
            }
        }

        // Find top two candidates.
        var bestIdx = -1;
        var bestScore = double.NegativeInfinity;
        var secondScore = double.NegativeInfinity;
        foreach (var idx in candidates)
        {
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

        if (bestIdx < 0 || bestScore <= 0) return null;

        // Require clear margin over the runner-up and a minimum evidence threshold.
        var clampedSecond = Math.Max(0.0, secondScore);
        var margin = bestScore - clampedSecond;
        var relativeMargin = margin / Math.Max(bestScore, 1.0);
        var bestHits = hits[bestIdx];

        // Short single words or proper nouns with no stopwords/diacritics and low n-gram evidence stay ambiguous.
        if (bestScore < 3.2 && bestHits < 2)
            return null;

        if (strongHits[bestIdx] == 0 && (bestScore < 8.0 || bestHits < 5))
            return null;

        // If exclusive character(s) match cleanly and no other candidate shares them, accept even short text.
        var hasStrongMargin = margin >= 2.2 || relativeMargin >= 0.22;
        if (!hasStrongMargin)
            return null;

        // Normalize confidence into (0.5, 0.99].
        var confidence = Math.Clamp(0.55 + relativeMargin * 0.44, 0.55, 0.99);
        if (totalLetters < 5 && uniqueCharHits.GetValueOrDefault(bestIdx) == 0 && bestScore < 6.0)
            return null;

        return new LanguageDetectionResult(Profiles[bestIdx].Iso, confidence);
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

        var expected = ExpectedScriptFor(sourceIso);
        if (expected is null) return false;

        var cleaned = StripUrlsAndEmails(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return false;

        var totalLetters = 0;
        var matching = 0;
        foreach (var rune in cleaned.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune)) continue;
            totalLetters++;
            var script = Classify(rune);
            var matches = expected.Value switch
            {
                ScriptFamily.Kana => script is ScriptFamily.Kana or ScriptFamily.Han,
                _ => script == expected.Value,
            };
            if (matches) matching++;
        }

        if (totalLetters == 0) return false;
        return matching * 10 < totalLetters * 2;
    }

    static ScriptFamily? ExpectedScriptFor(string iso)
    {
        var baseIso = iso.Split('_')[0];
        if (LatinLanguages.Contains(baseIso)) return ScriptFamily.Latin;
        if (CyrillicLanguages.Contains(baseIso)) return ScriptFamily.Cyrillic;
        if (ArabicLanguages.Contains(baseIso)) return ScriptFamily.Arabic;
        if (DevanagariLanguages.Contains(baseIso)) return ScriptFamily.Devanagari;
        return baseIso.ToLowerInvariant() switch
        {
            "ja" => ScriptFamily.Kana,
            "ko" => ScriptFamily.Hangul,
            "zh" or "yue" => ScriptFamily.Han,
            "el" => ScriptFamily.Greek,
            "he" or "yi" => ScriptFamily.Hebrew,
            "th" => ScriptFamily.Thai,
            "lo" => ScriptFamily.Lao,
            "bn" or "as" => ScriptFamily.Bengali,
            "pa" => ScriptFamily.Gurmukhi,
            "gu" => ScriptFamily.Gujarati,
            "or" => ScriptFamily.Oriya,
            "ta" => ScriptFamily.Tamil,
            "te" => ScriptFamily.Telugu,
            "kn" => ScriptFamily.Kannada,
            "ml" => ScriptFamily.Malayalam,
            "si" => ScriptFamily.Sinhala,
            "my" => ScriptFamily.Burmese,
            "km" => ScriptFamily.Khmer,
            "am" or "ti" => ScriptFamily.Ethiopic,
            "ka" => ScriptFamily.Georgian,
            "hy" => ScriptFamily.Armenian,
            _ => null,
        };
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

        return string.Equals(detectedIso, "en", StringComparison.OrdinalIgnoreCase) ? null : "en";
    }

    static string? TryUniqueScript(Dictionary<ScriptFamily, int> counts, int total)
    {
        if (HasShare(counts, ScriptFamily.Greek, total, 0.6)) return "el";
        if (HasShare(counts, ScriptFamily.Hebrew, total, 0.6)) return "he";
        if (HasShare(counts, ScriptFamily.Thai, total, 0.6)) return "th";
        if (HasShare(counts, ScriptFamily.Georgian, total, 0.6)) return "ka";
        if (HasShare(counts, ScriptFamily.Armenian, total, 0.6)) return "hy";
        if (HasShare(counts, ScriptFamily.Devanagari, total, 0.6)) return "hi";
        if (HasShare(counts, ScriptFamily.Bengali, total, 0.6)) return "bn";
        if (HasShare(counts, ScriptFamily.Tamil, total, 0.6)) return "ta";
        if (HasShare(counts, ScriptFamily.Telugu, total, 0.6)) return "te";
        if (HasShare(counts, ScriptFamily.Kannada, total, 0.6)) return "kn";
        if (HasShare(counts, ScriptFamily.Malayalam, total, 0.6)) return "ml";
        if (HasShare(counts, ScriptFamily.Gujarati, total, 0.6)) return "gu";
        if (HasShare(counts, ScriptFamily.Gurmukhi, total, 0.6)) return "pa";
        if (HasShare(counts, ScriptFamily.Oriya, total, 0.6)) return "or";
        if (HasShare(counts, ScriptFamily.Burmese, total, 0.6)) return "my";
        if (HasShare(counts, ScriptFamily.Khmer, total, 0.6)) return "km";
        if (HasShare(counts, ScriptFamily.Lao, total, 0.6)) return "lo";
        if (HasShare(counts, ScriptFamily.Sinhala, total, 0.6)) return "si";
        if (HasShare(counts, ScriptFamily.Ethiopic, total, 0.6)) return "am";
        return null;
    }

    static bool HasVietnameseCharacters(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!rune.IsBmp) continue;
            var cp = rune.Value;
            // Exclude ă (0102/0103, shared with Romanian) and đ (0110/0111, shared with Croatian/Serbian);
            // ơ/ư and precomposed Vietnamese tone+vowel code points (1EA0..1EF9) are uniquely Vietnamese.
            if (cp is 0x01A0 or 0x01A1 or 0x01AF or 0x01B0 or (>= 0x1EA0 and <= 0x1EF9))
                return true;
        }
        return false;
    }

    static List<string> ExtractWords(string text)
    {
        var words = new List<string>();
        var sb = new StringBuilder();
        var runes = text.EnumerateRunes();
        using var e = runes.GetEnumerator();
        var list = new List<Rune>();
        while (e.MoveNext()) list.Add(e.Current);

        for (var i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (Rune.IsLetter(r))
            {
                sb.Append(Rune.ToLowerInvariant(r).ToString());
            }
            else if (r.Value is '\'' or '\u2019' &&
                     sb.Length > 0 &&
                     i + 1 < list.Count &&
                     Rune.IsLetter(list[i + 1]))
            {
                sb.Append('\'');
            }
            else if (sb.Length > 0)
            {
                words.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        return words;
    }

    static string StripUrlsAndEmails(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                (part.Contains('@') && part.Contains('.')))
                continue;
            kept.Add(part);
        }
        return string.Join(' ', kept);
    }

    static bool HasShare(Dictionary<ScriptFamily, int> counts, ScriptFamily script, int total, double threshold) =>
        counts.GetValueOrDefault(script) >= total * threshold;

    static ScriptFamily Classify(Rune rune)
    {
        var cp = rune.Value;
        if (cp is (>= 0x0041 and <= 0x007A) or (>= 0x00C0 and <= 0x024F) or (>= 0x1E00 and <= 0x1EFF))
            return ScriptFamily.Latin;
        if (cp is >= 0x0400 and <= 0x052F) return ScriptFamily.Cyrillic;
        if (cp is (>= 0x0370 and <= 0x03FF) or (>= 0x1F00 and <= 0x1FFF)) return ScriptFamily.Greek;
        if (cp is >= 0x0590 and <= 0x05FF) return ScriptFamily.Hebrew;
        if (cp is (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)) return ScriptFamily.Arabic;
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
        if (cp is (>= 0xAC00 and <= 0xD7AF) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F)) return ScriptFamily.Hangul;
        if (cp is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF)) return ScriptFamily.Kana;
        if (cp is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF)) return ScriptFamily.Han;
        if (cp is (>= 0x10A0 and <= 0x10FF) or (>= 0x1C90 and <= 0x1CBF)) return ScriptFamily.Georgian;
        if (cp is >= 0x0530 and <= 0x058F) return ScriptFamily.Armenian;
        return ScriptFamily.Other;
    }
}
