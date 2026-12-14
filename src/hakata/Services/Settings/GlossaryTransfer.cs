using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// Serializes and parses <see cref="GlossaryEntry"/> collections for JSON import/export.
/// </summary>
internal static class GlossaryTransfer
{
    internal const int MaxImportEntries = 5000;

    /// <summary>Serializes glossary entries using the application's standard JSON options.</summary>
    internal static string Serialize(IEnumerable<GlossaryEntry> items) =>
        JsonSerializer.Serialize(items, AppJson.Options);

    /// <summary>
    /// Parses glossary rules from JSON, validating fields, normalizing language codes and rule kinds,
    /// skipping duplicate-id entries, assigning GUIDs where missing, and capping at <paramref name="maxEntries"/>.
    /// </summary>
    internal static List<GlossaryEntry> ParseNewEntries(
        string json,
        IEnumerable<GlossaryEntry> existing,
        int maxEntries = MaxImportEntries)
    {
        GlossaryEntry[] entries;
        try { entries = JsonSerializer.Deserialize<GlossaryEntry[]>(json, AppJson.Options) ?? []; }
        catch (JsonException) { return []; }

        var existingIds = existing
            .Where(g => !string.IsNullOrEmpty(g.Id))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<GlossaryEntry>();
        foreach (var entry in entries)
        {
            if (result.Count >= maxEntries) break;
            if (entry is null || string.IsNullOrWhiteSpace(entry.Source)) continue;
            if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
            if (entry.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(entry.Target)) continue;
            var id = entry.Id ?? "";
            if (id.Length > 0 && existingIds.Contains(id)) continue;
            if (id.Length == 0) id = Guid.NewGuid().ToString("n");
            entry.Id = id;
            existingIds.Add(id);
            entry.Source = entry.Source.Trim();
            entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate ? "" : entry.Target.Trim();
            entry.From = NormalizeLang(entry.From);
            entry.To = NormalizeLang(entry.To);
            result.Add(entry);
        }
        return result;
    }

    static string NormalizeLang(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is "auto" or "*" or null ? "" : trimmed;
    }
}
