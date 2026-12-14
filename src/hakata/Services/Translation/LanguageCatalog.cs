using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Language list ordering and the text → ISO resolution behind the language boxes.</summary>
public static class LanguageCatalog
{
    /// <summary>All languages, most used in history first, optionally preceded by "Detect Language" and the source-only "Website URL" row.</summary>
    public static List<LangItem> Build(IEnumerable<HistoryEntry> history, bool includeAuto)
    {
        var counts = new Dictionary<string, int>();
        foreach (var e in history)
        {
            counts[e.To] = counts.GetValueOrDefault(e.To) + 1;
            if (e.From != "auto") counts[e.From] = counts.GetValueOrDefault(e.From) + 1;
        }

        var list = new List<LangItem>(Languages.All.Length + (includeAuto ? 2 : 0));
        if (includeAuto)
        {
            list.Add(new LangItem("auto", "Detect Language"));
            list.Add(new LangItem("url", "Website URL")); // source-only: never offered as a target
        }
        var items = new (LangItem Item, int Count)[Languages.All.Length];
        for (var i = 0; i < Languages.All.Length; i++)
        {
            var (iso, name) = Languages.All[i];
            items[i] = (new LangItem(iso, name), counts.GetValueOrDefault(iso));
        }
        Array.Sort(items, static (a, b) =>
        {
            var cmp = b.Count.CompareTo(a.Count);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Item.Name, b.Item.Name);
        });
        foreach (var (item, _) in items) list.Add(item);
        return list;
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
                string.Equals(l.Iso, trimmed, StringComparison.OrdinalIgnoreCase))
                return l;
        }
        return null;
    }
}
