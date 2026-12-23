using System;
using System.Text.Json;
using Hakata.Infrastructure;

namespace Hakata.Models;

public sealed record LangItem(string Iso, string Name, bool IsFavorite = false)
{
    readonly string? nameKey;

    internal LangItem(string iso, string name, string nameKey, bool isFavorite = false)
        : this(iso, name, isFavorite)
    {
        this.nameKey = nameKey;
    }

    public string DisplayName => nameKey is not null ? Loc.T(nameKey) : Name;
    public override string ToString() => DisplayName;
}

public enum QualityTier { Basic, Standard, Best }

public enum ThemeMode { Light, Dark, System }

public enum Formality { Default, Formal, Informal }

public enum Complexity { Simple, Standard, Complex }

public enum Style { Natural, Literal, Creative }

public enum Gender { Unknown, Male, Female }

public enum GlossaryRuleKind { TranslateAs, DoNotTranslate }

/// <summary>What the log files record; every level includes the ones before it.</summary>
public enum LogLevel { None, Errors, Warnings, Normal, Max }

/// <summary>Persisted spelling of an enum: the lowercase token settings.json carries.</summary>
public static class EnumToken
{
    public static string Token<T>(this T value) where T : struct, Enum =>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}

public static class LanguageNames
{
    public static string Label(string iso) => iso == "auto" ? Loc.T("Language_Detect") : Languages.NameOf(iso);
}
