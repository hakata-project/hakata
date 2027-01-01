using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Models
{
    public sealed record QuickPresetChoice(string Id, string Name, TranslationOptions Options);
}

namespace Hakata.Infrastructure
{

/// <summary>
/// Builds built-in and user-saved presets ("заготовки") and independent target/fallback
/// resolution for the Quick Translate popup so it stays decoupled from MainWindow state.
/// </summary>
public static class QuickTranslatePresets
{
    public const string NeutralId = "";
    public const string ConciseId = "builtin:concise";
    public const string FormalId = "builtin:formal";
    public const string CasualId = "builtin:casual";

    public static IReadOnlyList<QuickPresetChoice> BuildChoices(AppSettings settings)
    {
        var glossary = settings.Options?.Glossary ?? [];
        var conciseName = Loc.T("Quick_Preset_Concise");
        var formalName = Loc.T("Quick_Preset_Formal");
        var casualName = Loc.T("Quick_Preset_Casual");
        const string conciseContext = "Concise, direct phrasing without filler or wordiness, preserving full meaning.";
        var list = new List<QuickPresetChoice>
        {
            new(NeutralId, Loc.T("Quick_Preset_Default"), CloneWithGlossary(glossary)),
            new(ConciseId, conciseName, new TranslationOptions
            {
                Complexity = Complexity.Simple,
                Style = Style.Natural,
                Context = conciseContext,
                Preset = ConciseId,
                Presets = [new TranslationPreset { Id = ConciseId, Name = conciseName, Complexity = Complexity.Simple, Style = Style.Natural, Context = conciseContext }],
                Glossary = glossary,
            }),
            new(FormalId, formalName, new TranslationOptions
            {
                Formality = Formality.Formal,
                Style = Style.Natural,
                Preset = FormalId,
                Presets = [new TranslationPreset { Id = FormalId, Name = formalName, Formality = Formality.Formal, Style = Style.Natural }],
                Glossary = glossary,
            }),
            new(CasualId, casualName, new TranslationOptions
            {
                Formality = Formality.Informal,
                Style = Style.Natural,
                Preset = CasualId,
                Presets = [new TranslationPreset { Id = CasualId, Name = casualName, Formality = Formality.Informal, Style = Style.Natural }],
                Glossary = glossary,
            }),
        };

        foreach (var preset in settings.Options?.Presets ?? [])
        {
            if (string.IsNullOrWhiteSpace(preset.Name)) continue;
            list.Add(new QuickPresetChoice(preset.Id, preset.Name, new TranslationOptions
            {
                Formality = preset.Formality,
                Complexity = preset.Complexity,
                Style = preset.Style,
                SpeakerGender = preset.SpeakerGender,
                AddresseeGender = preset.AddresseeGender,
                Context = preset.Context,
                Preset = preset.Id,
                Presets = [preset.Copy()],
                Glossary = glossary,
            }));
        }

        return list;
    }

    public static QuickPresetChoice ResolveChoice(IReadOnlyList<QuickPresetChoice> choices, string? presetId) =>
        choices.FirstOrDefault(c => string.Equals(c.Id, presetId ?? "", StringComparison.Ordinal)) ?? choices[0];

    public static string ResolveDefaultTargetIso(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.QuickTranslateTargetLang)
            ? settings.QuickTranslateTargetLang
            : (string.IsNullOrWhiteSpace(settings.TargetLang) ? "en" : settings.TargetLang);

    public static string? ResolveFallbackTargetIso(
        string detectedIso,
        string currentTargetIso,
        AppSettings settings,
        IReadOnlyList<HistoryEntry>? history)
    {
        if (!Languages.SameLanguageFamily(detectedIso, currentTargetIso))
            return currentTargetIso;

        if (!string.IsNullOrWhiteSpace(settings.QuickTranslateFallbackLang) &&
            !Languages.SameLanguageFamily(settings.QuickTranslateFallbackLang, detectedIso))
            return settings.QuickTranslateFallbackLang;

        return LocalLanguageDetector.ResolveSmartTarget(detectedIso, currentTargetIso, settings, history);
    }

    static TranslationOptions CloneWithGlossary(List<GlossaryEntry> glossary) => new()
    {
        Glossary = glossary,
    };
}
}
