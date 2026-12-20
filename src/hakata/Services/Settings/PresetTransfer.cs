using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// Serializes and parses <see cref="TranslationPreset"/> collections for JSON import/export.
/// </summary>
internal static class PresetTransfer
{
    internal const int MaxImportEntries = 500;
    internal const long MaxImportBytes = 2L * 1024 * 1024;
    const int MaxIdLength = 128;
    const int MaxNameLength = 128;
    const int MaxContextLength = 1000;

    /// <summary>Serializes presets using the application's standard JSON options.</summary>
    internal static string Serialize(IEnumerable<TranslationPreset> items) =>
        JsonSerializer.Serialize(items, AppJson.Options);

    /// <summary>
    /// Stream-parses presets from a top-level JSON array, skipping invalid, nameless, duplicate-id,
    /// or duplicate-name entries, bounding field lengths, and stopping once <paramref name="maxEntries"/>
    /// or the scanned-element cap is reached.
    /// </summary>
    internal static List<TranslationPreset> ParseNewEntries(
        string json,
        IEnumerable<TranslationPreset> existing,
        int maxEntries = MaxImportEntries)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        json = json.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxImportBytes)
            return [];

        var existingIds = existing
            .Where(p => !string.IsNullOrEmpty(p.Id))
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);
        var existingNames = existing
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<TranslationPreset>();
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

                var entry = JsonSerializer.Deserialize<TranslationPreset>(ref reader, AppJson.Options);
                if (entry is null) continue;
                // a nameless entry cannot be shown in the picker and Normalize drops it on the next load, so it is not merged at all
                if (string.IsNullOrWhiteSpace(entry.Name)) continue;

                entry.Name = Truncate(entry.Name.Trim(), MaxNameLength);
                entry.Context = Truncate(entry.Context, MaxContextLength);
                var id = Truncate(entry.Id?.Trim(), MaxIdLength);
                if (id.Length > 0 && existingIds.Contains(id)) continue;
                if (!existingNames.Add(entry.Name)) continue;
                if (id.Length == 0) id = Guid.NewGuid().ToString("n");
                entry.Id = id;
                existingIds.Add(id);
                result.Add(entry);
            }
        }
        catch (JsonException)
        {
            return []; // garbage in, nothing merged
        }

        return result;
    }

    static string Truncate(string? value, int maxLen) => TextRules.SafePrefix(value, maxLen);
}
