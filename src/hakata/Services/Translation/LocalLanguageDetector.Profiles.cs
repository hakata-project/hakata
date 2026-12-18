using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Hakata.Infrastructure;

public static partial class LocalLanguageDetector
{
    static ScriptMapping?[] CreateUniqueScriptIsos()
    {
        // Scripts shared by multiple languages (Devanagari: hi/mr/ne/sa, Hebrew: he/yi,
        // Bengali: bn/as, Ethiopic: am/ti) report moderate confidence (< 0.80) so preflight
        // auto-detection defers to the LLM instead of misclassifying minority languages as 1.0.
        const double SharedScriptConfidence = 0.65;
        var map = new ScriptMapping?[ScriptCount];
        map[(int)ScriptFamily.Greek] = new("el", 1.0);
        map[(int)ScriptFamily.Hebrew] = new("he", SharedScriptConfidence);
        map[(int)ScriptFamily.Thai] = new("th", 1.0);
        map[(int)ScriptFamily.Georgian] = new("ka", 1.0);
        map[(int)ScriptFamily.Armenian] = new("hy", 1.0);
        map[(int)ScriptFamily.Devanagari] = new("hi", SharedScriptConfidence);
        map[(int)ScriptFamily.Bengali] = new("bn", SharedScriptConfidence);
        map[(int)ScriptFamily.Tamil] = new("ta", 1.0);
        map[(int)ScriptFamily.Telugu] = new("te", 1.0);
        map[(int)ScriptFamily.Kannada] = new("kn", 1.0);
        map[(int)ScriptFamily.Malayalam] = new("ml", 1.0);
        map[(int)ScriptFamily.Gujarati] = new("gu", 1.0);
        map[(int)ScriptFamily.Gurmukhi] = new("pa", 1.0);
        map[(int)ScriptFamily.Oriya] = new("or", 1.0);
        map[(int)ScriptFamily.Burmese] = new("my", 1.0);
        map[(int)ScriptFamily.Khmer] = new("km", 1.0);
        map[(int)ScriptFamily.Lao] = new("lo", 1.0);
        map[(int)ScriptFamily.Sinhala] = new("si", 1.0);
        map[(int)ScriptFamily.Ethiopic] = new("am", SharedScriptConfidence);
        map[(int)ScriptFamily.Thaana] = new("dv", 1.0);
        return map;
    }

    static FrozenDictionary<string, ExpectedScripts> BuildIsoToScript()
    {
        var map = new Dictionary<string, ExpectedScripts>(StringComparer.OrdinalIgnoreCase);

        static void AddGroup(Dictionary<string, ExpectedScripts> dict, ScriptFamily script, params ReadOnlySpan<string> isos)
        {
            var entry = new ExpectedScripts(script);
            foreach (var iso in isos) dict[iso] = entry;
        }

        AddGroup(map, ScriptFamily.Latin,
            "en", "es", "fr", "de", "it", "pt", "nl", "pl", "cs", "sk", "sl", "hr",
            "ro", "hu", "fi", "sv", "da", "no", "nb", "nn", "is", "et", "lv", "lt",
            "tr", "az", "id", "ms", "vi", "tl", "sw", "af", "ca", "gl", "eu", "ga",
            "cy", "mt", "sq", "bs", "la", "eo", "fil", "ceb", "haw", "ht", "jv",
            "mg", "mi", "sm", "sn", "so", "su", "xh", "yo", "zu");

        AddGroup(map, ScriptFamily.Cyrillic,
            "ru", "uk", "be", "bg", "mk", "kk", "ky", "tg", "mn",
            "ab", "av", "ba", "bua", "ce", "cu", "cv", "os", "sah", "tt", "tyv");

        AddGroup(map, ScriptFamily.Arabic,
            "ar", "fa", "ur", "ps", "sd", "ug", "ckb", "bal");

        // Dual-script languages: Serbian & Uzbek use both Cyrillic and Latin; Kurdish (ku) uses Latin (Kurmanji) or Arabic.
        map["sr"] = new(ScriptFamily.Cyrillic, ScriptFamily.Latin);
        map["uz"] = new(ScriptFamily.Cyrillic, ScriptFamily.Latin);
        map["ku"] = new(ScriptFamily.Latin, ScriptFamily.Arabic);
        map["dv"] = new(ScriptFamily.Thaana);

        AddGroup(map, ScriptFamily.Devanagari,
            "hi", "mr", "ne", "sa", "bho", "bh", "mai", "doi", "kok", "ava");

        map["ja"] = new(ScriptFamily.Kana);
        map["ko"] = new(ScriptFamily.Hangul);
        map["zh"] = new(ScriptFamily.Han);
        map["yue"] = new(ScriptFamily.Han);
        map["el"] = new(ScriptFamily.Greek);
        map["he"] = new(ScriptFamily.Hebrew);
        map["yi"] = new(ScriptFamily.Hebrew);
        map["th"] = new(ScriptFamily.Thai);
        map["lo"] = new(ScriptFamily.Lao);
        map["bn"] = new(ScriptFamily.Bengali);
        map["as"] = new(ScriptFamily.Bengali);
        map["pa"] = new(ScriptFamily.Gurmukhi);
        map["gu"] = new(ScriptFamily.Gujarati);
        map["or"] = new(ScriptFamily.Oriya);
        map["ta"] = new(ScriptFamily.Tamil);
        map["te"] = new(ScriptFamily.Telugu);
        map["kn"] = new(ScriptFamily.Kannada);
        map["ml"] = new(ScriptFamily.Malayalam);
        map["si"] = new(ScriptFamily.Sinhala);
        map["my"] = new(ScriptFamily.Burmese);
        map["km"] = new(ScriptFamily.Khmer);
        map["am"] = new(ScriptFamily.Ethiopic);
        map["ti"] = new(ScriptFamily.Ethiopic);
        map["ka"] = new(ScriptFamily.Georgian);
        map["hy"] = new(ScriptFamily.Armenian);

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    static partial class Tables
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
    }
}
