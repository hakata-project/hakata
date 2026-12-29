using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Hakata.Models;

/// <summary>ISO-639 codes and display names of the languages.</summary>
public static class Languages
{
    /// <summary>
    /// What the language pickers offer: the languages of Google Translate before its expansion of 2024, those of the
    /// expansion that <see cref="Hakata.Infrastructure.LocalLanguageDetector"/> knows or that are widely written,
    /// Swiss German, and the variants that differ in writing.
    /// </summary>
    public static readonly (string Iso, string Name)[] All =
    [
        ("af", "Afrikaans"),
        ("sq", "Albanian"),
        ("am", "Amharic"),
        ("ar", "Arabic"),
        ("hy", "Armenian"),
        ("as", "Assamese"),
        ("ay", "Aymara"),
        ("az", "Azerbaijani"),
        ("bm", "Bambara"),
        ("ba", "Bashkir"),
        ("eu", "Basque"),
        ("be", "Belarusian"),
        ("bn", "Bengali"),
        ("bho", "Bhojpuri"),
        ("bs", "Bosnian"),
        ("br", "Breton"),
        ("bg", "Bulgarian"),
        ("my", "Burmese"),
        ("yue", "Cantonese"),
        ("ca", "Catalan"),
        ("ceb", "Cebuano"),
        ("ny", "Chichewa"),
        ("zh", "Chinese"),
        ("zh_cn", "Chinese (Simplified)"),
        ("zh_tw", "Chinese (Traditional)"),
        ("cv", "Chuvash"),
        ("co", "Corsican"),
        ("crh", "Crimean Tatar"),
        ("hr", "Croatian"),
        ("cs", "Czech"),
        ("da", "Danish"),
        ("fa_af", "Dari"),
        ("dv", "Divehi"),
        ("doi", "Dogri"),
        ("nl", "Dutch"),
        ("en", "English"),
        ("en_gb", "English (UK)"),
        ("en_us", "English (US)"),
        ("eo", "Esperanto"),
        ("et", "Estonian"),
        ("ee", "Ewe"),
        ("fo", "Faroese"),
        ("tl", "Filipino"),
        ("fi", "Finnish"),
        ("fr", "French"),
        ("fr_ca", "French (Canada)"),
        ("fy", "Frisian"),
        ("gl", "Galician"),
        ("lg", "Ganda"),
        ("ka", "Georgian"),
        ("de", "German"),
        ("el", "Greek"),
        ("gn", "Guarani"),
        ("gu", "Gujarati"),
        ("ht", "Haitian"),
        ("ha", "Hausa"),
        ("haw", "Hawaiian"),
        ("he", "Hebrew"),
        ("hi", "Hindi"),
        ("hmn", "Hmong"),
        ("hu", "Hungarian"),
        ("is", "Icelandic"),
        ("ig", "Igbo"),
        ("ilo", "Ilocano"),
        ("id", "Indonesian"),
        ("ga", "Irish Gaelic"),
        ("it", "Italian"),
        ("ja", "Japanese"),
        ("jv", "Javanese"),
        ("kn", "Kannada"),
        ("kk", "Kazakh"),
        ("km", "Khmer"),
        ("rw", "Kinyarwanda"),
        ("kok", "Konkani"),
        ("ko", "Korean"),
        ("kri", "Krio"),
        ("ku", "Kurdish (Kurmanji)"),
        ("ckb", "Kurdish (Sorani)"),
        ("ky", "Kyrgyz"),
        ("lo", "Lao"),
        ("la", "Latin"),
        ("lv", "Latvian"),
        ("ln", "Lingala"),
        ("lt", "Lithuanian"),
        ("lb", "Luxembourgish"),
        ("mk", "Macedonian"),
        ("mai", "Maithili"),
        ("mg", "Malagasy"),
        ("ms", "Malay"),
        ("ml", "Malayalam"),
        ("mt", "Maltese"),
        ("mi", "Maori"),
        ("mr", "Marathi"),
        ("mni", "Meiteilon (Manipuri)"),
        ("lus", "Mizo"),
        ("mn", "Mongolian"),
        ("ne", "Nepali"),
        ("nso", "Northern Sotho"),
        ("no", "Norwegian"),
        ("nn", "Norwegian (Nynorsk)"),
        ("oc", "Occitan"),
        ("or", "Odia"),
        ("om", "Oromo"),
        ("os", "Ossetian"),
        ("ps", "Pashto/Pushto"),
        ("fa", "Persian"),
        ("pl", "Polish"),
        ("pt", "Portuguese"),
        ("pt_br", "Portuguese (Brazil)"),
        ("pt_pt", "Portuguese (Portugal)"),
        ("pa", "Punjabi"),
        ("qu", "Quechua"),
        ("ro", "Romanian"),
        ("ru", "Russian"),
        ("sm", "Samoan"),
        ("sa", "Sanskrit"),
        ("gd", "Scottish Gaelic"),
        ("sr", "Serbian"),
        ("st", "Sesotho"),
        ("sn", "Shona"),
        ("sd", "Sindhi"),
        ("si", "Sinhala"),
        ("sk", "Slovak"),
        ("sl", "Slovenian"),
        ("so", "Somali"),
        ("es", "Spanish"),
        ("su", "Sundanese"),
        ("sw", "Swahili"),
        ("sv", "Swedish"),
        ("gsw", "Swiss German"),
        ("tg", "Tajik"),
        ("ta", "Tamil"),
        ("tt", "Tatar"),
        ("te", "Telugu"),
        ("th", "Thai"),
        ("bo", "Tibetan"),
        ("ti", "Tigrinya"),
        ("ts", "Tsonga"),
        ("tn", "Tswana"),
        ("tr", "Turkish"),
        ("tk", "Turkmen"),
        ("tw", "Twi"),
        ("uk", "Ukrainian"),
        ("ur", "Urdu"),
        ("ug", "Uyghur"),
        ("uz", "Uzbek"),
        ("vi", "Vietnamese"),
        ("war", "Waray"),
        ("cy", "Welsh"),
        ("wo", "Wolof"),
        ("xh", "Xhosa"),
        ("sah", "Yakut"),
        ("yi", "Yiddish"),
        ("yo", "Yoruba"),
        ("zu", "Zulu"),
    ];

    /// <summary>
    /// Languages with a name that the pickers do not offer, unless the user has chosen one before: earlier versions
    /// offered most of them, and the local detector can name the others.
    /// </summary>
    static readonly (string Iso, string Name)[] Unlisted =
    [
        ("ab", "Abkhazian"),
        ("ace", "Acehnese"),
        ("ach", "Acholi"),
        ("aa", "Afar"),
        ("alz", "Alur"),
        ("an", "Aragonese"),
        ("ast", "Asturian"),
        ("av", "Avaric"),
        ("ae", "Avestan"),
        ("awa", "Awadhi"),
        ("ban", "Balinese"),
        ("bal", "Balochi"),
        ("bci", "Baoulé"),
        ("btk", "Batak"),
        ("bar", "Bavarian"),
        ("bem", "Bemba"),
        ("bew", "Betawi"),
        ("bcl", "Bikol"),
        ("bi", "Bislama"),
        ("bua", "Buryat"),
        ("ch", "Chamorro"),
        ("ce", "Chechen"),
        ("chr", "Cherokee"),
        ("cu", "Church Slavonic"),
        ("chk", "Chuukese"),
        ("kw", "Cornish"),
        ("cr", "Cree"),
        ("din", "Dinka"),
        ("dov", "Dombe"),
        ("dyu", "Dyula"),
        ("dz", "Dzongkha"),
        ("fj", "Fijian"),
        ("fon", "Fon"),
        ("fur", "Friulian"),
        ("ff", "Fulah"),
        ("gaa", "Ga"),
        ("hac", "Gorani (Hawrami)"),
        ("kl", "Greenlandic"),
        ("hz", "Herero"),
        ("hil", "Hiligaynon"),
        ("ho", "Hiri Motu"),
        ("hrx", "Hunsrik"),
        ("iba", "Iban"),
        ("io", "Ido"),
        ("ia", "Interlingua"),
        ("ie", "Interlingue"),
        ("isv", "Interslavic"),
        ("iu", "Inuktitut"),
        ("ik", "Inupiaq"),
        ("jam", "Jamaican Patois"),
        ("kac", "Jingpo"),
        ("kab", "Kabyle"),
        ("kr", "Kanuri"),
        ("ks", "Kashmiri"),
        ("kha", "Khasi"),
        ("ki", "Kikuyu"),
        ("rn", "Kirundi"),
        ("ktu", "Kituba"),
        ("kv", "Komi"),
        ("kg", "Kongo"),
        ("kj", "Kuanyama"),
        ("sdh", "Kurdish (Xwarin)"),
        ("ltg", "Latgalian"),
        ("lij", "Ligurian"),
        ("li", "Limburgish"),
        ("lmo", "Lombard"),
        ("nds", "Low German"),
        ("lu", "Luba-Katanga"),
        ("luo", "Luo"),
        ("mad", "Madurese"),
        ("mak", "Makassar"),
        ("ms_arab", "Malay (Jawi)"),
        ("gv", "Manx Gaelic"),
        ("mh", "Marshallese"),
        ("mwr", "Marwari"),
        ("cnr", "Montenegrin"),
        ("nhe", "Nahuatl"),
        ("na", "Nauruan"),
        ("nv", "Navajo"),
        ("ndc", "Ndau"),
        ("ng", "Ndonga"),
        ("new", "Nepal Bhasa"),
        ("nqo", "NKo"),
        ("nd", "North Ndebele"),
        ("se", "Northern Sami"),
        ("nus", "Nuer"),
        ("oj", "Ojibwe"),
        ("pi", "Pali"),
        ("pag", "Pangasinan"),
        ("pap", "Papiamento"),
        ("kek", "Qʼeqchiʼ"),
        ("rom", "Romani"),
        ("rm", "Romansh"),
        ("sg", "Sango"),
        ("sat", "Santali"),
        ("sc", "Sardinian"),
        ("sco", "Scots"),
        ("sh", "Serbo-Croatian"),
        ("shn", "Shan"),
        ("ii", "Sichuan Yi"),
        ("scn", "Sicilian"),
        ("szl", "Silesian"),
        ("ss", "Siswati"),
        ("nr", "South Ndebele"),
        ("sma", "Southern Sami"),
        ("sus", "Susu"),
        ("syr", "Syriac"),
        ("ty", "Tahitian"),
        ("tet", "Tetum"),
        ("tiv", "Tiv"),
        ("tpi", "Tok Pisin"),
        ("to", "Tongan"),
        ("tum", "Tumbuka"),
        ("tyv", "Tuvan"),
        ("udm", "Udmurt"),
        ("hsb", "Upper Sorbian"),
        ("ve", "Venda"),
        ("vec", "Venetian"),
        ("vo", "Volapük"),
        ("vro", "Võro"),
        ("wa", "Walloon"),
        ("yua", "Yucatec Maya"),
        ("zap", "Zapotec"),
        ("diq", "Zazaki"),
        ("za", "Zhuang"),
    ];

    /// <summary>
    /// Codes of earlier versions that are not in the lists and what replaces them. The other regional codes
    /// (es_ar, de_at) are replaced by their base language, see <see cref="CanonicalIso"/>.
    /// </summary>
    static readonly (string Old, string New)[] Replaced =
    [
        ("ak", "tw"),
        ("ava", "awa"), // the code of Avaric
        ("bh", "bho"),
        ("cpe", "kac"), // the code of the English-based creoles
        ("en_au", "en_gb"),
        ("en_ie", "en_gb"),
        ("en_in", "en_gb"),
        ("en_nz", "en_gb"),
        ("en_sg", "en_gb"),
        ("en_za", "en_gb"),
        ("fa_tj", "tg"),
        ("fil", "tl"),
        ("lim", "li"),
        ("mo", "ro"),
        ("nb", "no"),
        ("ns", "nso"),
        ("pt_ao", "pt_pt"),
        ("pt_cv", "pt_pt"),
        ("pt_mz", "pt_pt"),
        ("sb", "hsb"),
        ("sx", "st"),
        ("zh_hk", "zh_tw"),
        ("zh_mo", "zh_tw"),
        ("zh_sg", "zh_cn"),
    ];

    static readonly FrozenDictionary<string, string> ByIso =
        All.Concat(Unlisted).ToFrozenDictionary(l => l.Iso, l => l.Name, StringComparer.OrdinalIgnoreCase);

    static readonly FrozenDictionary<string, string> CanonicalByIso =
        ByIso.Keys.Select(iso => (Old: iso, New: iso)).Concat(Replaced)
            .ToFrozenDictionary(c => c.Old, c => c.New, StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> UnlistedIsos =
        Unlisted.Select(l => l.Iso).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string? iso) => CanonicalIso(iso) is not null;

    /// <summary>True for a known language that is not in <see cref="All"/>.</summary>
    public static bool IsUnlisted(string iso) => UnlistedIsos.Contains(iso);

    /// <summary>The code in use today for a code of the settings, of history or of a model, or null for an unknown language.</summary>
    public static string? CanonicalIso(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        var trimmed = iso.Trim();
        if (CanonicalByIso.TryGetValue(trimmed, out var canonical)) return canonical;
        var sep = trimmed.IndexOf('_');
        return sep > 0 ? CanonicalByIso.GetValueOrDefault(trimmed[..sep]) : null;
    }

    public static string NameOf(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        return CanonicalIso(iso) is { } canonical ? ByIso[canonical] : iso.Trim();
    }

    /// <summary>Base language code for matching generic vs regional ISO codes (e.g. zh_cn -> zh, nb -> no).</summary>
    public static string BaseIso(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        var normalized = iso.Trim().ToLowerInvariant().Replace('-', '_');
        if (normalized is "nb" or "nn") return "no";
        var sep = normalized.IndexOf('_');
        return sep > 0 ? normalized[..sep] : normalized;
    }

    /// <summary>True when two codes refer to the same language, or when one is a generic base code and the other is a
    /// regional/script variant of it (e.g. zh vs zh_cn, en vs en_us, no vs nb), while still allowing explicit
    /// variant-to-variant pairs such as zh_cn -> zh_tw or en_us -> en_gb.</summary>
    public static bool SameLanguageFamily(string? a, string? b)
    {
        var na = a?.Trim().ToLowerInvariant().Replace('-', '_') ?? "";
        var nb = b?.Trim().ToLowerInvariant().Replace('-', '_') ?? "";
        if (na.Length == 0 || nb.Length == 0) return false;
        if (string.Equals(na, nb, StringComparison.Ordinal)) return true;
        var aIsBase = na.IndexOf('_') < 0 && na is not ("nb" or "nn");
        var bIsBase = nb.IndexOf('_') < 0 && nb is not ("nb" or "nn");
        if (!aIsBase && !bIsBase) return false;
        return string.Equals(BaseIso(na), BaseIso(nb), StringComparison.Ordinal);
    }
}
