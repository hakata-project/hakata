using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// Serializes and parses <see cref="GlossaryEntry"/> collections for JSON import/export.
/// </summary>
internal static class GlossaryTransfer
{
    internal const int MaxImportEntries = 5000;
    internal const long MaxImportBytes = 2L * 1024 * 1024;
    const int MaxFieldLength = 512;
    const int MaxLangLength = 32;
    const int MaxIdLength = 128;

    /// <summary>Serializes glossary entries using the application's standard JSON options.</summary>
    internal static string Serialize(IEnumerable<GlossaryEntry> items) =>
        JsonSerializer.Serialize(items, AppJson.Options);

    /// <summary>
    /// Stream-parses glossary rules from a top-level JSON array, validating fields, normalizing
    /// language codes and rule kinds, bounding field lengths, and stopping once
    /// <paramref name="maxEntries"/> or the scanned-element cap is reached.
    /// </summary>
    internal static List<GlossaryEntry> ParseNewEntries(
        string json,
        IEnumerable<GlossaryEntry> existing,
        int maxEntries = MaxImportEntries)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        json = json.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxImportBytes)
            return [];

        var existingIds = existing
            .Where(g => !string.IsNullOrEmpty(g.Id))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<GlossaryEntry>();
        var maxScanned = Math.Max(maxEntries * 4L, maxEntries + 1000L);
        long scanned = 0;

        try
        {
            var utf8 = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 16 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return [];

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray) break;
                if (++scanned > maxScanned || result.Count >= maxEntries) break;

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                var entry = JsonSerializer.Deserialize<GlossaryEntry>(ref reader, AppJson.Options);
                if (entry is null || string.IsNullOrWhiteSpace(entry.Source)) continue;
                if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
                if (entry.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(entry.Target)) continue;

                var id = Truncate(entry.Id?.Trim(), MaxIdLength);
                if (id.Length > 0 && existingIds.Contains(id)) continue;
                if (id.Length == 0) id = Guid.NewGuid().ToString("n");

                entry.Id = id;
                existingIds.Add(id);
                entry.Source = Truncate(entry.Source.Trim(), MaxFieldLength);
                entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate
                    ? ""
                    : Truncate(entry.Target.Trim(), MaxFieldLength);
                entry.From = Truncate(NormalizeLang(entry.From), MaxLangLength);
                entry.To = Truncate(NormalizeLang(entry.To), MaxLangLength);
                result.Add(entry);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return result;
    }

    static string Truncate(string? value, int maxLen) => TextRules.SafePrefix(value, maxLen);

    static string NormalizeLang(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is null or "*" || string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase)
            ? ""
            : Languages.CanonicalIso(trimmed) ?? trimmed;
    }
}
