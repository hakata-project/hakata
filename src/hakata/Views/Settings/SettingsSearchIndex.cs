using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Hakata.Controls;
using Hakata.Infrastructure;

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
        string.IsNullOrWhiteSpace(Section) ||
        string.Equals(Section, TabLabel, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Section, Title, StringComparison.OrdinalIgnoreCase)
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
            var tabLabel = tab.Label ?? Loc.T("Settings_Search_TabFallback", tabIndex + 1);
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
            if (!IsSearchTargetAvailable(entry.Target, entry.Tab.Content as Control)) continue;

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

    static bool IsSearchTargetAvailable(Control target, Control? tabRoot)
    {
        if (!target.IsVisible) return false;
        for (Control? cur = target.Parent as Control; cur is not null && !ReferenceEquals(cur, tabRoot); cur = cur.Parent as Control)
        {
            if (!cur.IsVisible && !CanExpandByDisclosure(cur))
                return false;
        }
        return true;
    }

    static bool CanExpandByDisclosure(Control hiddenControl)
    {
        if (hiddenControl.Parent is not Panel parentPanel) return false;
        foreach (var sibling in parentPanel.Children)
        {
            if (ReferenceEquals(sibling, hiddenControl)) continue;
            if (sibling is DisclosureToggle) return true;
            foreach (var descendant in sibling.GetLogicalDescendants())
            {
                if (descendant is DisclosureToggle) return true;
            }
        }
        return false;
    }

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
                foreach (var child in row.GetLogicalChildren())
                    Walk(child, tabIndex, tab, tabLabel, currentSection, entries, ref order);
                return true;

            case TierRoutingRow tier:
                entries.Add(new SettingsSearchEntry
                {
                    TabIndex = tabIndex,
                    Tab = tab,
                    TabLabel = tabLabel,
                    Section = currentSection,
                    Title = string.IsNullOrWhiteSpace(tier.Title)
                        ? Loc.T("Settings_Search_TierFallback")
                        : Loc.T("Settings_Search_TierFormat", tier.Title),
                    Description = tier.Subtitle,
                    Target = tier,
                    Order = order++,
                });
                return true;

            case SettingsSection section:
                // ProfilesPage binds Header dynamically to SelectedHeader; never cache a profile name in search breadcrumbs.
                var sectionHeader = section.Name == "ProfileInspectorSection"
                    ? Loc.T("Settings_Search_ManageProfiles")
                    : section.Header;
                var nextSection = sectionHeader ?? currentSection;
                var hasRows = false;
                if (section.HeaderAction is ILogical headerAction)
                    hasRows |= Walk(headerAction, tabIndex, tab, tabLabel, nextSection, entries, ref order);
                foreach (var child in section.GetLogicalChildren())
                    hasRows |= Walk(child, tabIndex, tab, tabLabel, nextSection, entries, ref order);

                // Dynamic/list sections (e.g. Glossary, Presets) have no SettingsRow children: index the section itself.
                if (!hasRows && !string.IsNullOrWhiteSpace(sectionHeader))
                {
                    entries.Add(new SettingsSearchEntry
                    {
                        TabIndex = tabIndex,
                        Tab = tab,
                        TabLabel = tabLabel,
                        Section = null,
                        Title = sectionHeader,
                        Description = section.Description,
                        Target = section,
                        Order = order++,
                    });
                }
                return hasRows;

            default:
                var nextDefaultSection = node is Control named && named.Name == "ProfileInspectorSection"
                    ? Loc.T("Settings_Search_ManageProfiles")
                    : currentSection;
                var anyRow = node is Control ctrl && TryAddControlEntries(ctrl, tabIndex, tab, tabLabel, nextDefaultSection, entries, ref order);
                foreach (var child in node.GetLogicalChildren())
                    anyRow |= Walk(child, tabIndex, tab, tabLabel, nextDefaultSection, entries, ref order);
                return anyRow;
        }
    }

    static bool TryAddControlEntries(
        Control control,
        int tabIndex,
        NavTabItem tab,
        string tabLabel,
        string? currentSection,
        List<SettingsSearchEntry> entries,
        ref int order)
    {
        switch (control.Name)
        {
            case "ProviderList":
                AddEntry(entries, tabIndex, tab, tabLabel, null,
                    Loc.T("Settings_Search_ProviderName_Title"),
                    Loc.T("Settings_Search_ProviderName_Desc"), null, control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, null,
                    Loc.T("Settings_Search_BaseUrl_Title"),
                    Loc.T("Settings_Search_BaseUrl_Desc"), null, control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, null,
                    Loc.T("Settings_Search_ApiKey_Title"),
                    Loc.T("Settings_Search_ApiKey_Desc"), null, control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, null,
                    Loc.T("Settings_Search_DefaultModel_Title"),
                    Loc.T("Settings_Search_DefaultModel_Desc"), null, control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, null,
                    Loc.T("Settings_Search_AdditionalModels_Title"),
                    Loc.T("Settings_Search_AdditionalModels_Desc"), null, control, ref order);
                return true;

            case "CustomHeadersPanel":
                AddEntry(entries, tabIndex, tab, tabLabel,
                    Loc.T("Settings_Providers_NetworkAdvanced_Title"),
                    Loc.T("Settings_Search_CustomHeaders_Title"),
                    Loc.T("Settings_Search_CustomHeaders_Desc"), null, control, ref order);
                return true;

            case "OpenFolderButton":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_OpenProfileFolder_Title"),
                    Loc.T("Settings_Search_OpenProfileFolder_Desc"), null, control, ref order);
                return true;

            case "CreateProfilePanel":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_NewProfile_Title"),
                    Loc.T("Settings_Search_NewProfile_Desc"), null, control, ref order);
                return true;

            case "RenameProfilePanel":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_RenameProfile_Title"),
                    Loc.T("Settings_Search_RenameProfile_Desc"), null, control, ref order);
                return true;

            case "SwitchProfileButton":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_SwitchProfile_Title"),
                    Loc.T("Settings_Search_SwitchProfile_Desc"), null, control, ref order);
                return true;

            case "FocusProfileButton":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_FocusProfile_Title"),
                    Loc.T("Settings_Search_FocusProfile_Desc"), null, control, ref order);
                return true;

            case "ProfileActionsPanel":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_NewWindow_Title"),
                    Loc.T("Settings_Search_NewWindow_Desc"), null, control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_SetDefault_Title"),
                    Loc.T("Settings_Search_SetDefault_Desc"),
                    Loc.T("Settings_Search_SetDefault_Help"), control, ref order);
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_CloneProfile_Title"),
                    Loc.T("Settings_Search_CloneProfile_Desc"), null, control, ref order);
                return true;

            case "DeleteProfileButton":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_DeleteProfile_Title"),
                    Loc.T("Settings_Search_DeleteProfile_Desc"), null, control, ref order);
                return true;

            case "ResetProfileButton":
                AddEntry(entries, tabIndex, tab, tabLabel, currentSection,
                    Loc.T("Settings_Search_ResetProfile_Title"),
                    Loc.T("Settings_Search_ResetProfile_Desc"),
                    Loc.T("Settings_Search_ResetProfile_Help"), control, ref order);
                return true;

            default:
                return false;
        }
    }

    static void AddEntry(
        List<SettingsSearchEntry> entries,
        int tabIndex,
        NavTabItem tab,
        string tabLabel,
        string? section,
        string title,
        string? description,
        string? helpExplanation,
        Control target,
        ref int order)
    {
        entries.Add(new SettingsSearchEntry
        {
            TabIndex = tabIndex,
            Tab = tab,
            TabLabel = tabLabel,
            Section = section,
            Title = title,
            Description = description,
            HelpExplanation = helpExplanation,
            Target = target,
            Order = order++,
        });
    }
}
