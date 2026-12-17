using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Hakata.Controls;

namespace Hakata.Views.Settings;

/// <summary>
/// A searchable setting entry discovered from a <see cref="SettingsWindow"/> tab.
/// </summary>
public sealed class SettingsSearchEntry
{
    public required int TabIndex { get; init; }
    public required NavTabItem Tab { get; init; }
    public required string TabLabel { get; init; }
    public string? Section { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public string? HelpExplanation { get; init; }
    public required Control Target { get; init; }
    public required int Order { get; init; }

    /// <summary>Compact breadcrumb shown under the match title in the rail.</summary>
    public string ContextLine =>
        string.IsNullOrWhiteSpace(Section) || string.Equals(Section, Title, StringComparison.OrdinalIgnoreCase)
            ? TabLabel
            : $"{TabLabel} · {Section}";
}

/// <summary>
/// Indexes <see cref="SettingsPageHeader"/>, <see cref="SettingsSection"/>, <see cref="SettingsRow"/>,
/// and <see cref="TierRoutingRow"/> controls across all tabs of a <see cref="TabControl"/> for rail search.
/// </summary>
public static class SettingsSearchIndex
{
    /// <summary>Builds a flat, ordered index of all searchable settings across <paramref name="tabs"/>.</summary>
    public static List<SettingsSearchEntry> Build(TabControl tabs)
    {
        var entries = new List<SettingsSearchEntry>();
        var order = 0;

        for (var tabIndex = 0; tabIndex < tabs.ItemCount; tabIndex++)
        {
            if (tabs.Items[tabIndex] is not NavTabItem tab) continue;
            var tabLabel = tab.Label ?? $"Tab {tabIndex + 1}";
            if (tab.Content is not ILogical root) continue;

            Walk(root, tabIndex, tab, tabLabel, currentSection: null, entries, ref order);
        }

        return entries;
    }

    /// <summary>Returns matching visible entries ordered by relevance, then tab and page order.</summary>
    public static List<SettingsSearchEntry> Search(IReadOnlyList<SettingsSearchEntry> entries, string? query)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q)) return [];

        var scored = new List<(int Score, SettingsSearchEntry Entry)>();
        foreach (var entry in entries)
        {
            if (!entry.Tab.IsVisible) continue;

            var score = ScoreEntry(entry, q);
            if (score >= 0) scored.Add((score, entry));
        }

        scored.Sort(static (a, b) =>
        {
            var cmp = a.Score.CompareTo(b.Score);
            if (cmp != 0) return cmp;
            cmp = a.Entry.TabIndex.CompareTo(b.Entry.TabIndex);
            return cmp != 0 ? cmp : a.Entry.Order.CompareTo(b.Entry.Order);
        });

        var results = new List<SettingsSearchEntry>(scored.Count);
        foreach (var (_, entry) in scored)
            results.Add(entry);
        return results;
    }

    static int ScoreEntry(SettingsSearchEntry entry, string query)
    {
        if (entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (FuzzyMatch.Matches(query, entry.Title)) return 1;

        if (Contains(entry.Section, query) ||
            Contains(entry.Description, query) ||
            Contains(entry.HelpExplanation, query) ||
            entry.TabLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 2;

        var combined = $"{entry.TabLabel} {entry.Section} {entry.Title} {entry.Description}";
        return FuzzyMatch.Matches(query, combined) ? 3 : -1;
    }

    static bool Contains(string? text, string query) =>
        !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);

    static bool Walk(
        ILogical node,
        int tabIndex,
        NavTabItem tab,
        string tabLabel,
        string? currentSection,
        List<SettingsSearchEntry> entries,
        ref int order)
    {
        switch (node)
        {
            case SettingsPageHeader header:
                entries.Add(new SettingsSearchEntry
                {
                    TabIndex = tabIndex,
                    Tab = tab,
                    TabLabel = tabLabel,
                    Title = header.Title is { Length: > 0 } t ? t : tabLabel,
                    Description = header.Subtitle,
                    HelpExplanation = header.HelpExplanation,
                    Target = header,
                    Order = order++,
                });
                return false;

            case SettingsRow row:
                entries.Add(new SettingsSearchEntry
                {
                    TabIndex = tabIndex,
                    Tab = tab,
                    TabLabel = tabLabel,
                    Section = currentSection,
                    Title = row.Title ?? "",
                    Description = row.Description,
                    HelpExplanation = row.HelpExplanation,
                    Target = row,
                    Order = order++,
                });
                return true;

            case TierRoutingRow tier:
                entries.Add(new SettingsSearchEntry
                {
                    TabIndex = tabIndex,
                    Tab = tab,
                    TabLabel = tabLabel,
                    Section = currentSection,
                    Title = string.IsNullOrWhiteSpace(tier.Title) ? "Tier" : $"{tier.Title} tier",
                    Description = tier.Subtitle,
                    Target = tier,
                    Order = order++,
                });
                return true;

            case SettingsSection section:
                var sectionHeader = section.Header;
                var hasRows = false;
                foreach (var child in section.GetLogicalChildren())
                    hasRows |= Walk(child, tabIndex, tab, tabLabel, sectionHeader ?? currentSection, entries, ref order);

                // Dynamic/list sections (e.g. Glossary, Presets) have no SettingsRow children: index the section itself.
                if (!hasRows && !string.IsNullOrWhiteSpace(sectionHeader))
                {
                    entries.Add(new SettingsSearchEntry
                    {
                        TabIndex = tabIndex,
                        Tab = tab,
                        TabLabel = tabLabel,
                        Section = tabLabel,
                        Title = sectionHeader,
                        Description = section.Description,
                        Target = section,
                        Order = order++,
                    });
                }
                return hasRows;

            default:
                var anyRow = false;
                foreach (var child in node.GetLogicalChildren())
                    anyRow |= Walk(child, tabIndex, tab, tabLabel, currentSection, entries, ref order);
                return anyRow;
        }
    }
}
