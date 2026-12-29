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
        var map = new ScriptMapping?[ScriptCount];
        map[(int)ScriptFamily.Greek] = new("el", 1.0);
        map[(int)ScriptFamily.Hebrew] = new("he", UnsureConfidence);
        map[(int)ScriptFamily.Thai] = new("th", 1.0);
        map[(int)ScriptFamily.Georgian] = new("ka", 1.0);
        map[(int)ScriptFamily.Armenian] = new("hy", 1.0);
        map[(int)ScriptFamily.Devanagari] = new("hi", UnsureConfidence);
        map[(int)ScriptFamily.Bengali] = new("bn", UnsureConfidence);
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
        map[(int)ScriptFamily.Ethiopic] = new("am", UnsureConfidence);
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
            "mg", "mi", "sm", "sn", "so", "su", "xh", "yo", "zu", "kw", "ltg");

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
}
