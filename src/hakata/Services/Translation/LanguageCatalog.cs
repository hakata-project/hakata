using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Language list ordering and the text → ISO resolution behind the language boxes.</summary>
public static class LanguageCatalog
{
    /// <summary>All languages, favorites first, then most used in history, optionally preceded by "Detect Language".</summary>
    public static List<LangItem> Build(IEnumerable<HistoryEntry> history, bool includeAuto) =>
        Build(history, includeAuto, favorites: null);

    /// <summary>All languages, favorites (in pinned order) first, then most used in history, optionally preceded by "Detect Language".</summary>
    public static List<LangItem> Build(IEnumerable<HistoryEntry> history, bool includeAuto, IEnumerable<string>? favorites)
    {
        var favRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (favorites is not null)
        {
            foreach (var iso in favorites)
            {
                if (Languages.CanonicalIso(iso) is { } canonical && !favRank.ContainsKey(canonical))
                    favRank[canonical] = favRank.Count;
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in history)
        {
            if (!string.IsNullOrWhiteSpace(e.To))
            {
                var toKey = Languages.CanonicalIso(e.To) ?? e.To.Trim();
                counts[toKey] = counts.GetValueOrDefault(toKey) + 1;
            }
            if (!string.IsNullOrWhiteSpace(e.From) &&
                !string.Equals(e.From.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                var fromKey = Languages.CanonicalIso(e.From) ?? e.From.Trim();
                counts[fromKey] = counts.GetValueOrDefault(fromKey) + 1;
            }
        }

        var list = new List<LangItem>(Languages.All.Length + (includeAuto ? 1 : 0));
        if (includeAuto)
            list.Add(new LangItem("auto", "Detect Language", "Language_Detect"));
        var items = new (LangItem Item, int FavRank, int Count)[Languages.All.Length];
        for (var i = 0; i < Languages.All.Length; i++)
        {
            var (iso, name) = Languages.All[i];
            var rank = favRank.TryGetValue(iso, out var r) ? r : int.MaxValue;
            items[i] = (new LangItem(iso, name, IsFavorite: rank != int.MaxValue), rank, counts.GetValueOrDefault(iso));
        }
        Array.Sort(items, static (a, b) =>
        {
            var favCmp = a.FavRank.CompareTo(b.FavRank);
            if (favCmp != 0) return favCmp;
            var cmp = b.Count.CompareTo(a.Count);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Item.Name, b.Item.Name);
        });
        foreach (var (item, _, _) in items) list.Add(item);
        return list;
    }

    /// <summary>
    /// The languages the user works with, as <see cref="LocalLanguageDetector"/> names them: favorites, the languages of
    /// the settings, and those that history has for two different texts, so that one wrong detection does not feed itself.
    /// </summary>
    public static HashSet<string> OwnLanguages(AppSettings settings, IEnumerable<HistoryEntry>? history)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        foreach (var iso in settings.FavoriteLanguages ?? [])
            Add(own, DetectorCode(iso));
        Add(own, DetectorCode(settings.TargetLang));
        Add(own, DetectorCode(settings.QuickTranslateTargetLang));
        Add(own, DetectorCode(settings.SourceLang));

        var firstSources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in history ?? [])
        {
            Count(DetectorCode(entry.From), entry.Source);
            Count(DetectorCode(entry.To), entry.Source);
        }
        return own;

        void Count(string? iso, string source)
        {
            if (iso is not null && !firstSources.TryAdd(iso, source) && firstSources[iso] != source)
                Add(own, iso);
        }

        // "zh_cn" is detected as "zh", "fil" as "tl"
        static string? DetectorCode(string? iso) => Languages.CanonicalIso(iso) switch
        {
            null => null,
            "fil" => "tl",
            var canonical => Languages.BaseIso(canonical),
        };

        static void Add(HashSet<string> own, string? iso)
        {
            if (iso is null) return;
            own.Add(iso);
            // Latin Serbian and Bosnian are detected as "hr"
            if (iso is "sr" or "bs") own.Add("hr");
        }
    }

    /// <summary>Selected item, else a name or ISO match on the typed text, else the fallback.</summary>
    public static string Resolve(IReadOnlyList<LangItem> items, string? text, LangItem? selected, string fallback)
    {
        if (selected is not null) return selected.Iso;
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return fallback;
        return Find(items, trimmed)?.Iso ?? fallback;
    }

    /// <summary>The item whose name or ISO equals the typed text, or null when the text is not a language.</summary>
    public static LangItem? Find(IReadOnlyList<LangItem> items, string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return null;
        for (var i = 0; i < items.Count; i++)
        {
            var l = items[i];
            if (string.Equals(l.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Iso, trimmed, StringComparison.OrdinalIgnoreCase))
                return l;
        }
        return null;
    }
}
