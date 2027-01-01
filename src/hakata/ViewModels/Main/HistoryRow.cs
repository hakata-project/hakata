using System;
using System.Collections.Generic;
using System.Globalization;
using Hakata.Infrastructure;
using Hakata.Models;
using Material.Icons;

namespace Hakata.ViewModels;

/// <summary>
/// View model for one visible row in the history sidebar accordion.
/// Keeps accordion presentation state (expansion, indentation, diff label, group cost) out of <see cref="HistoryEntry"/>.
/// </summary>
public sealed class HistoryRow : Observable
{
    DateTime lastEntryAt;
    string lastEntryOutput = "";
    int lastPromptTokens;
    int lastCompletionTokens;
    double lastEntryCost;
    bool lastUsageEstimated;
    bool sourceDiffersFromHead = true;

    public HistoryEntry Entry { get; }

    public HistoryRow(HistoryEntry entry)
    {
        Entry = entry;
        GroupKey = entry.GroupKey;
        GroupEntries = [entry];
        GroupVersionCount = 1;
        ShowSourcePreview = true;
        DisplayCost = entry.Cost;
        SnapshotEntryToolTipFields();
    }

    bool SnapshotEntryToolTipFields()
    {
        var changed = lastEntryAt != Entry.At ||
                      !string.Equals(lastEntryOutput, Entry.Output, StringComparison.Ordinal) ||
                      lastPromptTokens != Entry.PromptTokens ||
                      lastCompletionTokens != Entry.CompletionTokens ||
                      lastEntryCost != Entry.Cost ||
                      lastUsageEstimated != Entry.UsageEstimated;
        lastEntryAt = Entry.At;
        lastEntryOutput = Entry.Output;
        lastPromptTokens = Entry.PromptTokens;
        lastCompletionTokens = Entry.CompletionTokens;
        lastEntryCost = Entry.Cost;
        lastUsageEstimated = Entry.UsageEstimated;
        return changed;
    }

    public string GroupKey { get; private set; }
    public IReadOnlyList<HistoryEntry> GroupEntries { get; private set; }
    public int GroupVersionCount { get; private set; }
    public bool HasVersions => GroupVersionCount > 1;
    public bool IsExpanded { get; private set; }
    public bool IsChild { get; private set; }
    public bool IsGroupHead => HasVersions && !IsChild;
    public bool IsCollapsedGroup => IsGroupHead && !IsExpanded;
    public bool HasStarredChild { get; private set; }
    public bool ShowSourcePreview { get; private set; }
    public bool IsChildPrimaryOutput => !ShowSourcePreview;
    public string DiffLabel { get; private set; } = "";
    public bool HasDiffLabel => DiffLabel.Length > 0;
    public string DiffLabelPrefix => DiffLabel.Length > 0 ? DiffLabel + " · " : "";
    public double DisplayCost { get; private set; }
    public bool HasDisplayCost => DisplayCost > 0;
    public string DisplayCostShort => DisplayCost > 0 ? "$" + DisplayCost.ToString("0.0000", CultureInfo.InvariantCulture) : "";
    public string VersionBadgeText => GroupVersionCount.ToString(CultureInfo.InvariantCulture);
    public MaterialIconKind ExpandChevronIcon => IsExpanded ? MaterialIconKind.ChevronUp : MaterialIconKind.ChevronDown;
    public string ToggleVersionsTip => IsExpanded ? Loc.T("History_CollapseVersionsTip") : Loc.T("History_ExpandVersionsTip");
    public string ToggleVersionsName => Loc.T("History_ToggleVersionsName", GroupVersionCount);

    public string ToolTip
    {
        get
        {
            var baseTip = Entry.RowToolTip;
            if (!IsCollapsedGroup) return baseTip;
            var groupLine = DisplayCost > 0
                ? Loc.T("VM_History_GroupVersionsTooltip", GroupVersionCount, Pricing.CostLabel(DisplayCost), Pricing.CostLabel(Entry.Cost))
                : Loc.T("VM_History_GroupVersionsTooltipNoCost", GroupVersionCount);
            return $"{baseTip}\n{groupLine}";
        }
    }

    internal void Update(
        string groupKey,
        IReadOnlyList<HistoryEntry> groupEntries,
        int groupVersionCount,
        bool isExpanded,
        bool isChild,
        bool hasStarredChild,
        bool sourceDiffersFromHead,
        string diffLabel,
        double displayCost)
    {
        var prevHasVersions = HasVersions;
        var prevIsGroupHead = IsGroupHead;
        var prevIsCollapsedGroup = IsCollapsedGroup;
        var tooltipChanged = false;
        this.sourceDiffersFromHead = sourceDiffersFromHead;
        var showSourcePreview = !isChild || sourceDiffersFromHead || !Entry.HasOutputPreview;

        if (!string.Equals(GroupKey, groupKey, StringComparison.Ordinal))
        {
            GroupKey = groupKey;
            OnPropertyChanged(nameof(GroupKey));
        }

        GroupEntries = groupEntries;

        if (GroupVersionCount != groupVersionCount)
        {
            GroupVersionCount = groupVersionCount;
            Notify(nameof(GroupVersionCount), nameof(VersionBadgeText), nameof(ToggleVersionsName));
            tooltipChanged = true;
        }

        if (IsExpanded != isExpanded)
        {
            IsExpanded = isExpanded;
            Notify(nameof(IsExpanded), nameof(ExpandChevronIcon), nameof(ToggleVersionsTip));
            tooltipChanged = true;
        }

        if (IsChild != isChild)
        {
            IsChild = isChild;
            OnPropertyChanged(nameof(IsChild));
            tooltipChanged = true;
        }

        if (HasVersions != prevHasVersions)
            OnPropertyChanged(nameof(HasVersions));
        if (IsGroupHead != prevIsGroupHead)
            OnPropertyChanged(nameof(IsGroupHead));
        if (IsCollapsedGroup != prevIsCollapsedGroup)
        {
            OnPropertyChanged(nameof(IsCollapsedGroup));
            tooltipChanged = true;
        }

        if (HasStarredChild != hasStarredChild)
        {
            HasStarredChild = hasStarredChild;
            OnPropertyChanged(nameof(HasStarredChild));
        }

        if (ShowSourcePreview != showSourcePreview)
        {
            ShowSourcePreview = showSourcePreview;
            Notify(nameof(ShowSourcePreview), nameof(IsChildPrimaryOutput));
        }

        if (!string.Equals(DiffLabel, diffLabel, StringComparison.Ordinal))
        {
            DiffLabel = diffLabel;
            Notify(nameof(DiffLabel), nameof(HasDiffLabel), nameof(DiffLabelPrefix));
        }

        if (DisplayCost != displayCost)
        {
            DisplayCost = displayCost;
            Notify(nameof(DisplayCost), nameof(HasDisplayCost), nameof(DisplayCostShort));
            tooltipChanged = true;
        }

        if (SnapshotEntryToolTipFields())
            tooltipChanged = true;

        if (tooltipChanged)
            OnPropertyChanged(nameof(ToolTip));
    }

    internal void RefreshOutputState()
    {
        var showSourcePreview = !IsChild || sourceDiffersFromHead || !Entry.HasOutputPreview;
        if (ShowSourcePreview != showSourcePreview)
        {
            ShowSourcePreview = showSourcePreview;
            Notify(nameof(ShowSourcePreview), nameof(IsChildPrimaryOutput));
        }
        SnapshotEntryToolTipFields();
        OnPropertyChanged(nameof(ToolTip));
    }

    internal void DetachGroupSnapshot()
    {
        if (GroupEntries.Count > 1 || (GroupEntries.Count == 1 && !ReferenceEquals(GroupEntries[0], Entry)))
            GroupEntries = [Entry];
    }

    internal void RaiseAgoAndToolTipChanged()
    {
        SnapshotEntryToolTipFields();
        OnPropertyChanged(nameof(ToolTip));
    }

    internal void RaiseLocalizationChanged() =>
        Notify(nameof(ToggleVersionsTip), nameof(ToggleVersionsName), nameof(ToolTip),
            nameof(DiffLabel), nameof(HasDiffLabel), nameof(DiffLabelPrefix));
}
