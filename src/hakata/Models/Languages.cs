using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    /// Codes of earlier versions that are not in the list and what replaces them. The other regional codes
    /// (es_ar, de_at) are replaced by their base language, see <see cref="CanonicalIso"/>.
    /// </summary>
    static readonly (string Old, string New)[] Replaced =
    [
        ("ak", "tw"),
        ("bh", "bho"),
        ("en_au", "en_gb"),
        ("en_ie", "en_gb"),
        ("en_in", "en_gb"),
        ("en_nz", "en_gb"),
        ("en_sg", "en_gb"),
        ("en_za", "en_gb"),
        ("fa_tj", "tg"),
        ("fil", "tl"),
        ("mo", "ro"),
        ("nb", "no"),
        ("ns", "nso"),
        ("pt_ao", "pt_pt"),
        ("pt_cv", "pt_pt"),
        ("pt_mz", "pt_pt"),
        ("sx", "st"),
        ("zh_hk", "zh_tw"),
        ("zh_mo", "zh_tw"),
        ("zh_sg", "zh_cn"),
    ];

    static readonly FrozenDictionary<string, string> ByIso =
        All.ToFrozenDictionary(l => l.Iso, l => l.Name, StringComparer.OrdinalIgnoreCase);

    static readonly FrozenDictionary<string, string> CanonicalByIso =
        ByIso.Keys.Select(iso => (Old: iso, New: iso)).Concat(Replaced)
            .ToFrozenDictionary(c => c.Old, c => c.New, StringComparer.OrdinalIgnoreCase);

    static readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> CanonicalByIsoLookup =
        CanonicalByIso.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsKnown(string? iso) => CanonicalIso(iso) is not null;

    internal static bool TryExactCanonicalIso(ReadOnlySpan<char> iso, [NotNullWhen(true)] out string? canonical) =>
        CanonicalByIsoLookup.TryGetValue(iso, out canonical);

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

    static string NormalizeCode(string? iso) =>
        string.IsNullOrWhiteSpace(iso) ? "" : iso.Trim().ToLowerInvariant().Replace('-', '_');

    static string BaseIsoNormalized(string normalized)
    {
        if (CanonicalByIso.TryGetValue(normalized, out var canonical))
            normalized = canonical;
        var sep = normalized.IndexOf('_');
        var baseCode = sep > 0 ? normalized[..sep] : normalized;
        if (CanonicalByIso.TryGetValue(baseCode, out var canonicalBase))
            baseCode = canonicalBase;
        return baseCode == "nn" ? "no" : baseCode;
    }

    /// <summary>Base language code for matching generic vs regional ISO codes (e.g. zh_cn -> zh, nb -> no, fa_tj -> tg).</summary>
    public static string BaseIso(string? iso)
    {
        var normalized = NormalizeCode(iso);
        return normalized.Length == 0 ? "" : BaseIsoNormalized(normalized);
    }

    /// <summary>True when two codes refer to the same language, or when one is a generic base code and the other is a
    /// regional/script variant of it (e.g. zh vs zh_cn, en vs en_us, no vs nb), while still allowing explicit
    /// variant-to-variant pairs such as zh_cn -> zh_tw, zh_hans -> zh_hant, or en_us -> en_gb.</summary>
    public static bool SameLanguageFamily(string? a, string? b)
    {
        var na = NormalizeCode(a);
        var nb = NormalizeCode(b);
        if (na.Length == 0 || nb.Length == 0) return false;
        na = CanonicalByIso.GetValueOrDefault(na, na);
        nb = CanonicalByIso.GetValueOrDefault(nb, nb);
        if (string.Equals(na, nb, StringComparison.Ordinal)) return true;
        var aIsBase = na.IndexOf('_') < 0;
        var bIsBase = nb.IndexOf('_') < 0;
        if (!aIsBase && !bIsBase) return false;
        return string.Equals(BaseIsoNormalized(na), BaseIsoNormalized(nb), StringComparison.Ordinal);
    }
}
