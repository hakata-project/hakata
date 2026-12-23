using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Glossary rules made from the word card, the same in the main window and in Quick Translate.</summary>
internal static class InsightGlossary
{
    /// <summary>Adds or updates the rule, or removes it when this exact pair is already saved. Returns false when removed.</summary>
    internal static bool ToggleTranslateAs(List<GlossaryEntry> glossary, string source, string target, string rawFrom, string rawTo) =>
        Toggle(glossary, source, target, GlossaryRuleKind.TranslateAs, rawFrom, rawTo);

    /// <summary>Same as <see cref="ToggleTranslateAs"/> for a rule that keeps the word untranslated.</summary>
    internal static bool ToggleDoNotTranslate(List<GlossaryEntry> glossary, string source, string rawFrom, string rawTo) =>
        Toggle(glossary, source, target: "", GlossaryRuleKind.DoNotTranslate, rawFrom, rawTo);

    static bool Toggle(List<GlossaryEntry> glossary, string source, string target, GlossaryRuleKind kind, string rawFrom, string rawTo)
    {
        var from = NormalizeGlossaryScope(rawFrom);
        var to = NormalizeGlossaryScope(rawTo);
        // Untoggle whichever rule currently governs this word+variant (exact pair, wildcard, or source-scoped under "auto").
        var effective = FindEffectiveGlossaryEntry(glossary, source, rawFrom, rawTo);
        var isSameTarget = kind == GlossaryRuleKind.DoNotTranslate ||
            string.Equals(effective?.Target.Trim(), target, StringComparison.OrdinalIgnoreCase);
        if (effective is { Enabled: true } && effective.Kind == kind && isSameTarget)
        {
            glossary.Remove(effective);
            return false;
        }

        var rule = FindShadowingSourceScopedRule(effective, from, to) ?? FindMatchingGlossaryEntry(glossary, source, from, to);
        if (rule is null)
        {
            rule = new GlossaryEntry { Source = source, From = from, To = to };
            glossary.Add(rule);
        }
        rule.Kind = kind;
        rule.Target = target;
        rule.Enabled = true;
        return true;
    }

    static GlossaryEntry? FindEffectiveGlossaryEntry(List<GlossaryEntry> glossary, string source, string from, string to)
    {
        GlossaryEntry? matched = null;
        var bestSpecificity = -1;
        foreach (var entry in glossary)
        {
            if (entry is null || !entry.Matches(from, to)) continue;
            var cmp = entry.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!string.Equals(entry.Source.Trim(), source, cmp)) continue;
            var specificity = (string.IsNullOrEmpty(NormalizeGlossaryScope(entry.From)) ? 0 : 1) +
                              (string.IsNullOrEmpty(NormalizeGlossaryScope(entry.To)) ? 0 : 1);
            if (specificity >= bestSpecificity)
            {
                bestSpecificity = specificity;
                matched = entry;
            }
        }
        return matched;
    }

    static string NormalizeGlossaryScope(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        return string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) || trimmed == "*" ? "" : trimmed;
    }

    static GlossaryEntry? FindShadowingSourceScopedRule(GlossaryEntry? effective, string from, string to) =>
        from.Length == 0 &&
        effective is { Enabled: true } &&
        NormalizeGlossaryScope(effective.From).Length > 0 &&
        string.Equals(NormalizeGlossaryScope(effective.To), to, StringComparison.OrdinalIgnoreCase)
            ? effective
            : null;

    static GlossaryEntry? FindMatchingGlossaryEntry(List<GlossaryEntry> glossary, string source, string from, string to) =>
        glossary.FirstOrDefault(g =>
            g is not null &&
            string.Equals(g.Source.Trim(), source, g.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeGlossaryScope(g.From), from, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeGlossaryScope(g.To), to, StringComparison.OrdinalIgnoreCase));
}
