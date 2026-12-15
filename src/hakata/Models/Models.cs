using System;
using System.Text.Json;

namespace Hakata.Models;

public sealed record LangItem(string Iso, string Name, bool IsFavorite = false)
{
    public override string ToString() => Name;
}

public enum QualityTier { Basic, Standard, Best }

public enum ThemeMode { Light, Dark, System }

public enum Formality { Default, Formal, Informal }

public enum Complexity { Simple, Standard, Complex }

public enum Style { Natural, Literal, Creative }

public enum Gender { Unknown, Male, Female }

public enum GlossaryRuleKind { TranslateAs, DoNotTranslate }

/// <summary>Persisted spelling of an enum: the lowercase token settings.json carries.</summary>
public static class EnumToken
{
    public static string Token<T>(this T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}

public static class LanguageNames
{
    public static string Label(string iso) => iso == "auto" ? "Detect Language" : Languages.NameOf(iso);
}
