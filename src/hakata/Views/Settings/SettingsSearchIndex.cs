using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>Returns matching entries on visible tabs ordered by relevance, then tab and page order.</summary>
    public static List<SettingsSearchEntry> Search(IReadOnlyList<SettingsSearchEntry> entries, string? query)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q)) return [];
        var foldedQuery = FuzzyMatch.FoldText(q);

        var scored = new List<(int Score, SettingsSearchEntry Entry)>();
        foreach (var entry in entries)
        {
            if (!IsEntryVisible(entry)) continue;

            var score = ScoreEntry(entry, q, foldedQuery);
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

    static bool IsVisibilityGated(Control control) =>
        control is SettingsRow or SettingsSection or TierRoutingRow
        && control.Name != "ProfileInspectorSection";

    static bool IsEntryVisible(SettingsSearchEntry entry)
    {
        if (!entry.Tab.IsVisible) return false;
        for (ILogical? node = entry.Target; node is not null && !ReferenceEquals(node, entry.Tab); node = node.LogicalParent)
        {
            if (node is Control { IsVisible: false } hidden &&
                IsVisibilityGated(hidden) &&
                !SiblingDisclosureToggles(hidden).Any())
                return false;
        }
        return true;
    }

    internal static IEnumerable<DisclosureToggle> SiblingDisclosureToggles(Control control)
    {
        if (control.Parent is not Panel parentPanel) yield break;
        foreach (var sibling in parentPanel.Children)
        {
            if (ReferenceEquals(sibling, control)) continue;
            if (sibling is DisclosureToggle directToggle)
                yield return directToggle;
            foreach (var descendant in sibling.GetLogicalDescendants())
                if (descendant is DisclosureToggle toggle)
                    yield return toggle;
        }
    }

    static int ScoreEntry(SettingsSearchEntry entry, string query, string foldedQuery)
    {
        if (ContainsFolded(entry.Title, foldedQuery)) return 0;
        if (FuzzyMatch.Matches(query, entry.Title)) return 1;

        if (ContainsFolded(entry.Section, foldedQuery) ||
            ContainsFolded(entry.Description, foldedQuery) ||
            ContainsFolded(entry.HelpExplanation, foldedQuery) ||
            ContainsFolded(entry.TabLabel, foldedQuery))
            return 2;

        var combined = $"{entry.TabLabel} {entry.Section} {entry.Title} {entry.Description}";
        return FuzzyMatch.Matches(query, combined) ? 3 : -1;
    }

    static bool ContainsFolded(string? text, string foldedQuery) =>
        !string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(foldedQuery) &&
        FuzzyMatch.FoldText(text).Contains(foldedQuery, StringComparison.Ordinal);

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
                if (!OperatingSystem.IsMacOS() && IsMacOsOnlyControl(row.Name))
                    return false;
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
                if (!OperatingSystem.IsMacOS() && IsMacOsOnlyControl(section.Name))
                    return false;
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

    static bool IsMacOsOnlyControl(string? name) => name is
        "MacOsPermissionsSection" or
        "MacOsMicrophoneSection" or
        "MacOsKeychainSection" or
        "MacOsAccessibilityRow" or
        "MacOsMicrophoneRow" or
        "MacOsKeychainRow";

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
