using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.ViewModels;

/// <summary>The history sidebar: grouped accordion rows, favorites filter, search and star / delete / clear actions.</summary>
public sealed partial class HistoryViewModel : Observable, IDisposable
{
    readonly History history;
    readonly Action<string> report;
    readonly Action<HistoryEntry> restore;
    readonly Func<string, Task>? copyText;
    readonly Action<HistoryDraft>? restoreDraft;
    readonly Dictionary<HistoryEntry, HistoryRow> rowCache = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<string> expandedGroups = new(StringComparer.Ordinal);
    readonly HashSet<string> searchCollapsedGroups = new(StringComparer.Ordinal);
    readonly Lock refreshGate = new();
    bool selfMutating;
    bool syncingSelection;
    bool suppressRestoreDuringFilter;
    bool disposed;

    public HistoryViewModel(History history, Action<string> report, Action<HistoryEntry> restore,
        Func<string, Task>? copyText = null, Action<HistoryDraft>? restoreDraft = null)
    {
        this.history = history;
        this.report = report;
        this.restore = restore;
        this.copyText = copyText;
        this.restoreDraft = restoreDraft;
        history.Changed += OnHistoryChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Refresh();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        history.Changed -= OnHistoryChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    void OnLanguageChanged()
    {
        if (disposed) return;
        foreach (var entry in history.SnapshotEntries())
            entry.RaiseLocalizationChanged();
        foreach (var draft in history.SnapshotDrafts())
            draft.RaiseLocalizationChanged();
        Refresh();
        foreach (var row in Rows)
            row.RaiseLocalizationChanged();
        RaiseActionState();
        Notify(nameof(SearchMatchLabel), nameof(ClearButtonText), nameof(DeleteButtonText), nameof(DeleteRailText),
            nameof(DraftsHeaderLabel), nameof(ClearDraftsTip), nameof(ClearDraftsButtonName));
    }

    void OnHistoryChanged()
    {
        if (disposed || selfMutating) return;
        UiThread.PostOrRun(() =>
        {
            if (!disposed) Refresh();
        });
    }

    void RunMutation(Action action)
    {
        selfMutating = true;
        try { action(); }
        finally { selfMutating = false; }
    }

    /// <summary>Visible rows bound to the sidebar ListBox (group heads and expanded children).</summary>
    public ObservableCollection<HistoryRow> Rows { get; } = [];

    /// <summary>Synchronized projection of the entries shown in <see cref="Rows"/> for compatibility with callers/tests.</summary>
    public ObservableCollection<HistoryEntry> Entries { get; } = [];
    public ObservableCollection<HistoryDraft> DraftRows { get; } = [];

    [ObservableProperty] private HistoryDraft? selectedDraft;
    [ObservableProperty] private bool isDraftsExpanded = true;
    [ObservableProperty] private bool clearDraftsArmed;

    HistoryDraft? currentDraft;
    HistoryDraft? suppressRestoreDraft;

    public HistoryDraft? CurrentDraft
    {
        get => currentDraft;
        set
        {
            if (ReferenceEquals(currentDraft, value)) return;
            currentDraft = value;
            OnPropertyChanged();
        }
    }

    public int TotalDraftsCount { get; private set; }
    public int MatchedDraftsCount { get; private set; }
    public bool HasDrafts => TotalDraftsCount > 0;
    public bool ShowDraftsSection => !FavoritesOnly && DraftRows.Count > 0;
    public string DraftsHeaderLabel => HasSearchText
        ? Loc.T("History_DraftsHeaderFiltered", MatchedDraftsCount, TotalDraftsCount)
        : Loc.T("History_DraftsHeader", TotalDraftsCount);
    public MaterialIconKind DraftsExpandIcon => IsDraftsExpanded ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronRight;
    public string ClearDraftsTip => ClearDraftsArmed
        ? Loc.T("History_ClearDraftsConfirmTip", TotalDraftsCount)
        : Loc.T("History_ClearDraftsTip");
    public string ClearDraftsButtonName => ClearDraftsArmed
        ? Loc.T("History_ClearDraftsConfirmTip", TotalDraftsCount)
        : Loc.T("History_ClearDraftsName");

    /// <summary>Raised when draft selection is cleared from code so DraftsList clears SelectedItem too.</summary>
    public event Action? DraftSelectionCleared;

    partial void OnIsDraftsExpandedChanged(bool value) => OnPropertyChanged(nameof(DraftsExpandIcon));

    partial void OnClearDraftsArmedChanged(bool value) =>
        Notify(nameof(ClearDraftsTip), nameof(ClearDraftsButtonName));

    void ClearHistorySelectionCore()
    {
        if (SelectedRow is null && SelectedEntry is null && SelectedRows.Count == 0)
            return;
        syncingSelection = true;
        try
        {
            SelectedRow = null;
            SelectedEntry = null;
        }
        finally { syncingSelection = false; }
        SetRowSelection([]);
        SelectionCleared?.Invoke();
    }

    partial void OnSelectedDraftChanged(HistoryDraft? value)
    {
        if (syncingSelection) return;
        Disarm();
        if (value is not null)
        {
            ClearHistorySelectionCore();
            if (ReferenceEquals(value, suppressRestoreDraft))
                suppressRestoreDraft = null;
            else if (!suppressRestoreDuringFilter)
                restoreDraft?.Invoke(value);
        }
    }

    /// <summary>Selects <paramref name="draft"/> in the sidebar without restoring it into the workspace.</summary>
    public void SelectDraftWithoutRestore(HistoryDraft? draft)
    {
        if (draft is null)
        {
            suppressRestoreDraft = null;
            syncingSelection = true;
            try { SelectedDraft = null; }
            finally { syncingSelection = false; }
            DraftSelectionCleared?.Invoke();
            return;
        }
        if (ReferenceEquals(SelectedDraft, draft))
        {
            suppressRestoreDraft = null;
            ClearHistorySelectionCore();
            return;
        }
        suppressRestoreDraft = draft;
        SelectedDraft = draft;
        suppressRestoreDraft = null;
    }

    /// <summary>Disarms pending confirm actions and restores <paramref name="draft"/> into the workspace.</summary>
    public void RestoreDraft(HistoryDraft draft)
    {
        if (draft is null) return;
        Disarm();
        restoreDraft?.Invoke(draft);
    }

    [RelayCommand]
    void ToggleDraftsExpanded() => IsDraftsExpanded = !IsDraftsExpanded;

    [RelayCommand]
    void DeleteDraft(HistoryDraft? draft)
    {
        if (draft is null) return;
        Disarm();
        var removed = false;
        RunMutation(() => removed = history.RemoveDraft(draft));
        if (!removed) return;
        if (ReferenceEquals(CurrentDraft, draft)) CurrentDraft = null;
        if (ReferenceEquals(SelectedDraft, draft)) SelectDraftWithoutRestore(null);
        Refresh();
    }

    [RelayCommand]
    Task CopyDraftSourceAsync(HistoryDraft? draft)
    {
        if (draft is null || string.IsNullOrEmpty(draft.Source) || copyText is null)
            return Task.CompletedTask;
        return copyText(draft.Source);
    }

    [RelayCommand(CanExecute = nameof(HasDrafts))]
    void ClearDrafts()
    {
        if (history.SnapshotDrafts().Length == 0) return;
        if (!ClearDraftsArmed)
        {
            Disarm();
            var confirm = Loc.T("VM_History_ClearDraftsConfirmStatus");
            armedConfirmStatus = confirm;
            ClearDraftsArmed = true;
            report(confirm);
            return;
        }

        RunMutation(history.ClearDrafts);
        CurrentDraft = null;
        SelectDraftWithoutRestore(null);
        if (!Refresh())
            report(Loc.T("VM_History_DraftsClearedStatus"));
    }

    [ObservableProperty] private bool favoritesOnly;
    [ObservableProperty] private HistoryRow? selectedRow;
    [ObservableProperty] private HistoryEntry? selectedEntry;
    [ObservableProperty] private bool isEmpty;
    [ObservableProperty] private string emptyText = "";
    [ObservableProperty] private string? searchText;
    [ObservableProperty] private bool clearArmed;
    [ObservableProperty] private bool deleteArmed;

    HistoryEntry? current;
    HistoryEntry? suppressRestoreEntry;
    string? armedConfirmStatus;

    internal string? ConsumeArmedConfirmStatus()
    {
        var value = armedConfirmStatus;
        armedConfirmStatus = null;
        return value;
    }

    /// <summary>
    /// The entry the star acts on. Kept apart from the list selection so a fresh translation can be starred,
    /// and notified so the header star and the sidebar button follow it.
    /// </summary>
    public HistoryEntry? Current
    {
        get => current;
        set
        {
            if (ReferenceEquals(current, value)) return;
            current = value;
            OnPropertyChanged();
            RaiseActionState();
        }
    }

    public bool IsAllFilter => !FavoritesOnly;

    /// <summary>Total spent across every stored entry, not just the visible filter: it is the running bill.</summary>
    public string SpendLabel { get; private set; } = "";
    public bool HasSpend { get; private set; }
    public int TotalCount { get; private set; }
    public int TotalVersionsCount { get; private set; }
    public int MatchedCount { get; private set; }
    public int FavoritesCount { get; private set; }
    public bool HasEntries => TotalCount > 0;
    public string AllTabLabel => TotalCount > 0 ? Loc.T("VM_History_AllCount", TotalCount) : Loc.T("VM_History_All");
    public string FavTabLabel => FavoritesCount > 0 ? Loc.T("VM_History_FavoritesCount", FavoritesCount) : Loc.T("VM_History_Favorites");
    public string SearchMatchLabel => Loc.T("VM_History_SearchMatch", MatchedCount, FavoritesOnly ? FavoritesCount : TotalCount);
    public MaterialIconKind EmptyIcon => HasSearchText
        ? MaterialIconKind.Magnify
        : FavoritesOnly ? MaterialIconKind.StarOutline : MaterialIconKind.History;
    public bool IsFavoritesFilter => FavoritesOnly;
    public bool HasCurrent => current is not null;
    public bool CanAct => current is not null || Selection.Count > 0;
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    public bool HasSelection => Selection.Count > 0;
    public bool HasMultiSelection => Selection.Count > 1;

    bool isContextMenuOpen;
    internal bool IsContextMenuOpen
    {
        get => isContextMenuOpen;
        set
        {
            if (isContextMenuOpen == value) return;
            isContextMenuOpen = value;
            OnPropertyChanged(nameof(ShowDeleteInFooter));
        }
    }

    public bool ShowDeleteInFooter => HasMultiSelection || (DeleteArmed && !IsContextMenuOpen);
    public bool HasSummary => (TotalCount > 0 || HasSpend) && !HasMultiSelection;
    public string SummaryLabel
    {
        get
        {
            if (TotalCount == 0) return SpendLabel;
            var countText = Loc.Plural("VM_History_EntrySingular", "VM_History_EntryPlural", TotalCount);
            return HasSpend
                ? Loc.T("VM_History_SummaryWithSpend", countText, SpendLabel)
                : countText;
        }
    }
    public string SelectionLabel => Loc.Plural("VM_History_SelectionSingular", "VM_History_SelectionPlural", Selection.Count);

    /// <summary>Raised when ClearSelection runs so the ListBox can clear SelectedItems as well.</summary>
    public event Action? SelectionCleared;

    /// <summary>Raised when collapsing a group from a child row so the sidebar restores keyboard focus to the head row.</summary>
    public event Action<HistoryRow>? RowFocusRequested;

    /// <summary>Every row picked in the list: Shift+click extends, Ctrl+click toggles one.</summary>
    public IReadOnlyList<HistoryRow> SelectedRows { get; private set; } = [];

    /// <summary>Every entry picked in the list, projected from <see cref="SelectedRows"/>.</summary>
    public IReadOnlyList<HistoryEntry> Selection { get; private set; } = [];

    public void SetRowSelection(IEnumerable<HistoryRow> rows)
    {
        var nextRows = rows as HistoryRow[] ?? [.. rows];
        var changed = SelectedRows.Count != nextRows.Length ||
                      !SelectedRows.SequenceEqual(nextRows, ReferenceEqualityComparer.Instance);
        SelectedRows = nextRows;
        Selection = nextRows.Length == 0 ? [] : Array.ConvertAll(nextRows, r => r.Entry);
        if (changed) Disarm();
        RaiseActionState();
    }

    public void SetSelection(IEnumerable<HistoryEntry> entries)
    {
        var nextEntries = entries as HistoryEntry[] ?? [.. entries];
        var nextRows = nextEntries.Length == 0
            ? []
            : Array.ConvertAll(nextEntries, ResolveRowForEntry);
        var changed = Selection.Count != nextEntries.Length ||
                      !Selection.SequenceEqual(nextEntries, ReferenceEqualityComparer.Instance);
        SelectedRows = nextRows;
        Selection = nextEntries;
        if (changed) Disarm();
        RaiseActionState();
    }

    HistoryRow ResolveRowForEntry(HistoryEntry entry)
    {
        lock (refreshGate)
        {
            for (var i = 0; i < Rows.Count; i++)
                if (ReferenceEquals(Rows[i].Entry, entry)) return Rows[i];
            return new HistoryRow(entry);
        }
    }

    HistoryRow? SingleGroupRow()
    {
        if (SelectedRows.Count == 1)
            return SelectedRows[0].HasVersions ? SelectedRows[0] : null;
        if (SelectedRows.Count == 0 && SelectedRow is { HasVersions: true } row)
            return row;
        return null;
    }

    public bool CanToggleSelectedGroup => SingleGroupRow() is not null;

    public string ToggleSelectedGroupText
    {
        get
        {
            if (SingleGroupRow() is not { } row) return "";
            return row.IsChild || row.IsExpanded
                ? Loc.T("History_CollapseVersionsMenu")
                : Loc.T("History_ExpandVersionsMenu", row.GroupVersionCount);
        }
    }

    bool WillStarSelected
    {
        get
        {
            var targets = Targets();
            return targets.Count == 0 || targets.Any(e => !e.Favorite);
        }
    }

    public MaterialIconKind FavoriteIcon => WillStarSelected ? MaterialIconKind.StarOutline : MaterialIconKind.Star;
    public string FavoriteText => WillStarSelected ? Loc.T("VM_History_Favorite") : Loc.T("VM_History_Unfavorite");
    public string FavoriteTip
    {
        get
        {
            var targets = Targets();
            if (targets.Count == 0) return Loc.T("VM_History_FavoriteTipEmpty");
            var star = targets.Any(e => !e.Favorite);
            if (targets.Count > 1)
                return star
                    ? Loc.T("VM_History_FavoriteTipAddMany", targets.Count)
                    : Loc.T("VM_History_FavoriteTipRemoveMany", targets.Count);
            return star ? Loc.T("VM_History_FavoriteTipAddOne") : Loc.T("VM_History_FavoriteTipRemoveOne");
        }
    }

    public MaterialIconKind CurrentFavoriteIcon => current is { Favorite: true } ? MaterialIconKind.Star : MaterialIconKind.StarOutline;
    public string CurrentFavoriteTip => current switch
    {
        { Favorite: true } => Loc.T("VM_History_FavoriteTipRemoveOne"),
        not null => Loc.T("VM_History_FavoriteTipAddOne"),
        _ => Loc.T("VM_History_CurrentFavoriteTipEmpty"),
    };

    // short label: the rail is 210px and "Clear history" beside "Unfavorite" overflows the row
    public string ClearButtonText => ClearArmed
        ? Loc.T("VM_History_ClearConfirmCount", TotalVersionsCount)
        : Loc.T("VM_History_Clear");

    /// <summary>Says how much the armed click will delete, instead of a bare "confirm".</summary>
    public string ClearTip => ClearArmed
        ? Loc.T("VM_History_ClearTipArmed", TotalVersionsCount)
        : Loc.T("VM_History_ClearTip");

    public string DeleteButtonText
    {
        get
        {
            if (!DeleteArmed) return Loc.T("VM_History_DeleteSelected");
            var count = DeleteTargets().Count;
            return count > 1
                ? Loc.T("VM_History_ConfirmDeleteCount", count)
                : Loc.T("VM_History_ConfirmDelete");
        }
    }

    public string DeleteRailText
    {
        get
        {
            if (!DeleteArmed) return Loc.T("VM_History_Delete");
            var count = DeleteTargets().Count;
            return count > 1
                ? Loc.T("VM_History_ConfirmDeleteCount", count)
                : Loc.T("VM_History_Confirm");
        }
    }

    /// <summary>Says how much the armed click will delete, instead of a bare "confirm".</summary>
    public string DeleteTip
    {
        get
        {
            if (!DeleteArmed) return Loc.T("VM_History_DeleteTip");
            var count = DeleteTargets().Count;
            return count == 1 ? Loc.T("VM_History_DeleteTipArmedOne") : Loc.T("VM_History_DeleteTipArmedMany", count);
        }
    }

    void RaiseActionState()
    {
        Notify(nameof(CanAct), nameof(HasCurrent), nameof(HasSelection), nameof(HasMultiSelection),
            nameof(ShowDeleteInFooter), nameof(HasSummary), nameof(SelectionLabel),
            nameof(FavoriteIcon), nameof(FavoriteText), nameof(FavoriteTip),
            nameof(CurrentFavoriteIcon), nameof(CurrentFavoriteTip),
            nameof(DeleteButtonText), nameof(DeleteRailText), nameof(DeleteTip),
            nameof(CanToggleSelectedGroup), nameof(ToggleSelectedGroupText));
        ToggleCurrentFavoriteCommand.NotifyCanExecuteChanged();
        ToggleSelectedGroupCommand.NotifyCanExecuteChanged();
        CopyTranslationCommand.NotifyCanExecuteChanged();
        CopySourceCommand.NotifyCanExecuteChanged();
    }

    string lastAppliedQuery = "";

    partial void OnFavoritesOnlyChanged(bool value) => ApplyFilter();

    partial void OnSearchTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        var trimmed = value?.Trim() ?? "";
        lock (refreshGate)
        {
            if (string.Equals(trimmed, lastAppliedQuery, StringComparison.Ordinal)) return;
            searchCollapsedGroups.Clear();
            ApplyFilterCore();
        }
    }

    partial void OnClearArmedChanged(bool value) =>
        Notify(nameof(ClearButtonText), nameof(ClearTip));

    partial void OnDeleteArmedChanged(bool value) =>
        Notify(nameof(DeleteButtonText), nameof(DeleteRailText), nameof(DeleteTip), nameof(ShowDeleteInFooter));

    partial void OnSelectedRowChanged(HistoryRow? value)
    {
        if (syncingSelection) return;
        Disarm();
        var clearedDraft = false;
        syncingSelection = true;
        try
        {
            SelectedEntry = value?.Entry;
            if (value is not null && SelectedDraft is not null)
            {
                SelectedDraft = null;
                clearedDraft = true;
            }
        }
        finally { syncingSelection = false; }
        if (clearedDraft) DraftSelectionCleared?.Invoke();

        if (value is not null)
        {
            if (ReferenceEquals(value.Entry, suppressRestoreEntry))
                suppressRestoreEntry = null;
            else if (!suppressRestoreDuringFilter)
                restore(value.Entry);
        }
        RaiseActionState();
    }

    partial void OnSelectedEntryChanged(HistoryEntry? value)
    {
        if (syncingSelection) return;
        Disarm();
        var matchingRow = value is null
            ? null
            : Rows.FirstOrDefault(r => ReferenceEquals(r.Entry, value));
        var clearedDraft = false;
        syncingSelection = true;
        try
        {
            SelectedRow = matchingRow;
            if (value is not null && SelectedDraft is not null)
            {
                SelectedDraft = null;
                clearedDraft = true;
            }
        }
        finally { syncingSelection = false; }
        if (clearedDraft) DraftSelectionCleared?.Invoke();

        if (value is not null)
        {
            if (ReferenceEquals(value, suppressRestoreEntry))
                suppressRestoreEntry = null;
            else if (!suppressRestoreDuringFilter)
                restore(value);
        }
        RaiseActionState();
    }

    /// <summary>Selects <paramref name="row"/> in the sidebar without restoring it into the workspace.</summary>
    internal void SelectWithoutRestore(HistoryRow row)
    {
        if (row is null) return;
        if (ReferenceEquals(SelectedRow, row))
        {
            suppressRestoreEntry = null;
            return;
        }
        suppressRestoreEntry = row.Entry;
        SelectedRow = row;
        suppressRestoreEntry = null;
    }

    /// <summary>Selects <paramref name="entry"/> in the sidebar without restoring it into the workspace.</summary>
    internal void SelectWithoutRestore(HistoryEntry entry)
    {
        if (entry is null) return;
        if (ReferenceEquals(SelectedEntry, entry))
        {
            suppressRestoreEntry = null;
            return;
        }
        suppressRestoreEntry = entry;
        SelectedEntry = entry;
        suppressRestoreEntry = null;
    }

    /// <summary>Disarms pending confirm actions and restores <paramref name="entry"/> into the workspace.</summary>
    public void RestoreEntry(HistoryEntry entry)
    {
        if (entry is null) return;
        Disarm();
        restore(entry);
        RaiseActionState();
    }

    public bool Refresh()
    {
        // a save that failed (disk full, denied) is reported once, exactly like a failed load
        var reportedSaveNotice = false;
        if (history.SaveNotice is { } saveNotice)
        {
            history.ClearSaveNotice();
            report(saveNotice);
            reportedSaveNotice = true;
        }

        lock (refreshGate)
        {
            var snapshot = history.SnapshotEntries();
            TotalVersionsCount = snapshot.Length;
            var favCount = 0;
            foreach (var entry in snapshot)
                if (entry.Favorite) favCount++;
            var spent = history.TotalSpent;
            FavoritesCount = favCount;
            HasSpend = spent > 0;
            SpendLabel = HasSpend ? Loc.T("VM_History_Spent", Pricing.CostLabel(spent)) : "";

            ApplyFilterCore(snapshot);
        }

        Notify(nameof(SpendLabel), nameof(HasSpend), nameof(TotalCount), nameof(TotalVersionsCount),
            nameof(FavoritesCount), nameof(HasEntries), nameof(AllTabLabel), nameof(FavTabLabel),
            nameof(HasSummary), nameof(SummaryLabel), nameof(ClearButtonText), nameof(ClearTip),
            nameof(FavoriteIcon), nameof(FavoriteText), nameof(FavoriteTip),
            nameof(CurrentFavoriteIcon), nameof(CurrentFavoriteTip),
            nameof(CanToggleSelectedGroup), nameof(ToggleSelectedGroupText));
        ClearCommand.NotifyCanExecuteChanged();
        ToggleSelectedGroupCommand.NotifyCanExecuteChanged();
        CopyTranslationCommand.NotifyCanExecuteChanged();
        CopySourceCommand.NotifyCanExecuteChanged();
        return reportedSaveNotice;
    }

    HistoryRow GetOrCreateRow(HistoryEntry entry)
    {
        if (!rowCache.TryGetValue(entry, out var row))
        {
            row = new HistoryRow(entry);
            rowCache[entry] = row;
        }
        return row;
    }

    void ApplyFilter(HistoryEntry[]? snapshot = null)
    {
        lock (refreshGate)
            ApplyFilterCore(snapshot);
    }

    void ApplyFilterCore(HistoryEntry[]? snapshot = null)
    {
        var all = snapshot ?? history.SnapshotEntries();
        TotalVersionsCount = all.Length;

        var groupOrder = new List<string>();
        var groupMap = new Dictionary<string, List<HistoryEntry>>(StringComparer.Ordinal);
        var aliveEntries = new HashSet<HistoryEntry>(ReferenceEqualityComparer.Instance);
        foreach (var entry in all)
        {
            aliveEntries.Add(entry);
            var key = entry.GroupKey;
            if (!groupMap.TryGetValue(key, out var list))
            {
                list = [];
                groupMap[key] = list;
                groupOrder.Add(key);
            }
            list.Add(entry);
        }

        TotalCount = groupOrder.Count;

        // Prune stale cache entries and expansion state for removed entries/groups.
        if (rowCache.Count > 0)
        {
            List<HistoryEntry>? dead = null;
            foreach (var key in rowCache.Keys)
            {
                if (!aliveEntries.Contains(key))
                    (dead ??= []).Add(key);
            }
            if (dead is not null)
            {
                foreach (var key in dead) rowCache.Remove(key);
            }
        }
        if (expandedGroups.Count > 0)
            expandedGroups.RemoveWhere(k => !groupMap.ContainsKey(k));
        if (searchCollapsedGroups.Count > 0)
            searchCollapsedGroups.RemoveWhere(k => !groupMap.ContainsKey(k));

        var query = SearchText?.Trim() ?? "";
        lastAppliedQuery = query;
        var tokens = query.Length == 0
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var wantedRows = new List<HistoryRow>(all.Length);
        var matched = 0;

        foreach (var groupKey in groupOrder)
        {
            var members = groupMap[groupKey];
            if (FavoritesOnly)
            {
                var favMembers = new List<HistoryEntry>(members.Count);
                for (var i = 0; i < members.Count; i++)
                    if (members[i].Favorite) favMembers.Add(members[i]);
                if (favMembers.Count == 0) continue;

                var head = favMembers[0];
                var count = favMembers.Count;
                if (tokens.Length == 0)
                {
                    matched += count;
                    var isExpanded = count > 1 && expandedGroups.Contains(groupKey);
                    var groupCost = SumCost(favMembers);
                    AddGroupRows(wantedRows, groupKey, favMembers, favMembers, head, count, isExpanded,
                        hasStarredChild: false, groupCost);
                }
                else
                {
                    var headMatches = Matches(head, tokens);
                    var matchedChildren = new List<HistoryEntry>();
                    for (var i = 1; i < count; i++)
                        if (Matches(favMembers[i], tokens)) matchedChildren.Add(favMembers[i]);
                    if (!headMatches && matchedChildren.Count == 0) continue;

                    matched += (headMatches ? 1 : 0) + matchedChildren.Count;
                    var hasInnerMatch = matchedChildren.Count > 0;
                    var isExpanded = count > 1 && !searchCollapsedGroups.Contains(groupKey) &&
                                     (hasInnerMatch || expandedGroups.Contains(groupKey));
                    var visibleChildren = hasInnerMatch ? matchedChildren : favMembers.GetRange(1, count - 1);
                    var groupCost = SumCost(favMembers);
                    AddGroupRows(wantedRows, groupKey, favMembers, visibleChildren, head, count, isExpanded,
                        hasStarredChild: false, groupCost, childrenAlreadyFiltered: true);
                }
            }
            else
            {
                var head = members[0];
                var count = members.Count;
                var groupCost = SumCost(members);
                if (tokens.Length == 0)
                {
                    matched++;
                    var isExpanded = count > 1 && expandedGroups.Contains(groupKey);
                    var hasStarredChild = count > 1 && !isExpanded && !head.Favorite && HasAnyFavorite(members, startIndex: 1);
                    AddGroupRows(wantedRows, groupKey, members, members, head, count, isExpanded,
                        hasStarredChild, groupCost);
                }
                else
                {
                    var headMatches = Matches(head, tokens);
                    var matchedChildren = new List<HistoryEntry>();
                    for (var i = 1; i < count; i++)
                        if (Matches(members[i], tokens)) matchedChildren.Add(members[i]);
                    if (!headMatches && matchedChildren.Count == 0) continue;

                    matched++;
                    var hasInnerMatch = matchedChildren.Count > 0;
                    var isExpanded = count > 1 && !searchCollapsedGroups.Contains(groupKey) &&
                                     (hasInnerMatch || expandedGroups.Contains(groupKey));
                    var hasStarredChild = count > 1 && !isExpanded && !head.Favorite && HasAnyFavorite(members, startIndex: 1);
                    var visibleChildren = hasInnerMatch ? matchedChildren : members.GetRange(1, count - 1);
                    AddGroupRows(wantedRows, groupKey, members, visibleChildren, head, count, isExpanded,
                        hasStarredChild, groupCost, childrenAlreadyFiltered: true);
                }
            }
        }

        MatchedCount = matched;

        var allDrafts = history.SnapshotDrafts();
        TotalDraftsCount = allDrafts.Length;
        var wantedDrafts = new List<HistoryDraft>(allDrafts.Length);
        if (!FavoritesOnly)
        {
            for (var i = 0; i < allDrafts.Length; i++)
            {
                var draft = allDrafts[i];
                if (tokens.Length == 0 || MatchesDraft(draft, tokens))
                    wantedDrafts.Add(draft);
            }
        }
        MatchedDraftsCount = wantedDrafts.Count;

        // Reference equality keeps ListBoxItem containers, focus, and selection intact across refreshes.
        // Suppress restore while syncing so Avalonia ListBox selection shifts caused by collapsing/filtering
        // never overwrite the user's unsaved workspace.
        suppressRestoreDuringFilter = true;
        try
        {
            CollectionSync.InPlace(Rows, wantedRows, ReferenceEqualityComparer.Instance);
            var wantedEntries = wantedRows.ConvertAll(r => r.Entry);
            CollectionSync.InPlace(Entries, wantedEntries, ReferenceEqualityComparer.Instance);
            CollectionSync.InPlace(DraftRows, wantedDrafts, ReferenceEqualityComparer.Instance);
        }
        finally
        {
            suppressRestoreDuringFilter = false;
        }

        if (SelectedDraft is { } selDraft && !DraftRows.Contains(selDraft))
        {
            syncingSelection = true;
            try { SelectedDraft = null; }
            finally { syncingSelection = false; }
        }
        if (CurrentDraft is { } curDraft && !Array.Exists(allDrafts, d => ReferenceEquals(d, curDraft)))
            CurrentDraft = null;

        var visibleRows = new HashSet<HistoryRow>(Rows, ReferenceEqualityComparer.Instance);
        foreach (var cachedRow in rowCache.Values)
        {
            if (!visibleRows.Contains(cachedRow))
                cachedRow.DetachGroupSnapshot();
        }
        var selectionPruned = false;
        if (SelectedRow is { } currentRow && !visibleRows.Contains(currentRow))
        {
            syncingSelection = true;
            try
            {
                var removedEntry = currentRow.Entry;
                SelectedRow = null;
                if (ReferenceEquals(SelectedEntry, removedEntry))
                    SelectedEntry = null;
            }
            finally { syncingSelection = false; }
            selectionPruned = true;
        }
        else if (SelectedEntry is { } selEntry && !aliveEntries.Contains(selEntry))
        {
            syncingSelection = true;
            try { SelectedEntry = null; }
            finally { syncingSelection = false; }
            selectionPruned = true;
        }

        if (SelectedRows.Count > 0)
        {
            var keptRows = new List<HistoryRow>(SelectedRows.Count);
            for (var i = 0; i < SelectedRows.Count; i++)
                if (visibleRows.Contains(SelectedRows[i])) keptRows.Add(SelectedRows[i]);
            if (keptRows.Count != SelectedRows.Count)
            {
                var keptArray = keptRows.Count == 0 ? [] : keptRows.ToArray();
                SelectedRows = keptArray;
                Selection = keptArray.Length == 0 ? [] : Array.ConvertAll(keptArray, r => r.Entry);
                selectionPruned = true;
            }
        }

        IsEmpty = Rows.Count == 0 && (!HasSearchText || DraftRows.Count == 0);
        EmptyText = query.Length > 0
            ? Loc.T("VM_History_EmptySearch")
            : FavoritesOnly
                ? Loc.T("VM_History_EmptyFavorites")
                : Loc.T("VM_History_Empty");
        Disarm();
        if (selectionPruned)
            RaiseActionState();
        Notify(nameof(SearchMatchLabel), nameof(EmptyIcon), nameof(TotalCount), nameof(MatchedCount),
            nameof(AllTabLabel), nameof(SummaryLabel), nameof(HasSummary), nameof(HasEntries),
            nameof(CanToggleSelectedGroup), nameof(ToggleSelectedGroupText),
            nameof(TotalDraftsCount), nameof(MatchedDraftsCount), nameof(HasDrafts),
            nameof(ShowDraftsSection), nameof(DraftsHeaderLabel),
            nameof(ClearDraftsTip), nameof(ClearDraftsButtonName));
        ToggleSelectedGroupCommand.NotifyCanExecuteChanged();
        ClearDraftsCommand.NotifyCanExecuteChanged();
    }

    void AddGroupRows(
        List<HistoryRow> target,
        string groupKey,
        List<HistoryEntry> groupMembers,
        List<HistoryEntry> childrenSource,
        HistoryEntry head,
        int count,
        bool isExpanded,
        bool hasStarredChild,
        double groupCost,
        bool childrenAlreadyFiltered = false)
    {
        var headRow = GetOrCreateRow(head);
        var headDisplayCost = count > 1 && !isExpanded ? groupCost : head.Cost;
        headRow.Update(
            groupKey: groupKey,
            groupEntries: groupMembers,
            groupVersionCount: count,
            isExpanded: isExpanded,
            isChild: false,
            hasStarredChild: hasStarredChild,
            sourceDiffersFromHead: true,
            diffLabel: "",
            displayCost: headDisplayCost);
        target.Add(headRow);

        if (!isExpanded) return;

        var headSourceTrim = head.Source.Trim();
        var startIdx = childrenAlreadyFiltered ? 0 : 1;
        for (var i = startIdx; i < childrenSource.Count; i++)
        {
            var child = childrenSource[i];
            var sourceDiffers = !string.Equals(child.Source.Trim(), headSourceTrim, StringComparison.Ordinal);
            var diffLabel = HistoryGrouping.BuildChildDiffLabel(child, head);
            var childRow = GetOrCreateRow(child);
            childRow.Update(
                groupKey: groupKey,
                groupEntries: groupMembers,
                groupVersionCount: count,
                isExpanded: true,
                isChild: true,
                hasStarredChild: false,
                sourceDiffersFromHead: sourceDiffers,
                diffLabel: diffLabel,
                displayCost: child.Cost);
            target.Add(childRow);
        }
    }

    static double SumCost(List<HistoryEntry> entries)
    {
        double sum = 0;
        for (var i = 0; i < entries.Count; i++)
            sum += entries[i].Cost;
        return sum;
    }

    static bool HasAnyFavorite(List<HistoryEntry> entries, int startIndex)
    {
        for (var i = startIndex; i < entries.Count; i++)
            if (entries[i].Favorite) return true;
        return false;
    }

    static bool Matches(HistoryEntry entry, string[] tokens)
    {
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!MatchesToken(entry, tokens[i])) return false;
        }
        return true;
    }

    static bool MatchesToken(HistoryEntry entry, string token) =>
        entry.Source.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.Output.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.CachedRoute.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.Model.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.PresetName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        entry.Context.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        // the stored extras are searched too (parsed values only, cached per entry, no JSON key noise)
        entry.ExtrasSearchText.Contains(token, StringComparison.OrdinalIgnoreCase);

    static bool MatchesDraft(HistoryDraft draft, string[] tokens)
    {
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (!draft.Source.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                !draft.CachedRoute.Contains(token, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>Re-renders the relative timestamps without rebuilding the list.</summary>
    public void RefreshAgo()
    {
        foreach (var row in Rows)
        {
            row.Entry.RaiseAgoChanged();
            row.RaiseAgoAndToolTipChanged();
        }
        foreach (var draft in DraftRows)
            draft.RaiseAgoChanged();
    }

    /// <summary>A selection change, list refresh, or Esc cancels a pending confirm-click.</summary>
    public bool Disarm()
    {
        var disarmed = ClearArmed || DeleteArmed || ClearDraftsArmed;
        if (ClearArmed) ClearArmed = false;
        if (DeleteArmed) DeleteArmed = false;
        if (ClearDraftsArmed) ClearDraftsArmed = false;
        return disarmed;
    }

    [RelayCommand]
    void ToggleGroupExpanded(HistoryRow? row)
    {
        if (row is null || !row.HasVersions) return;
        if (row.IsExpanded)
            CollapseGroup(row);
        else
            ExpandGroup(row);
    }

    [RelayCommand(CanExecute = nameof(CanToggleSelectedGroup))]
    void ToggleSelectedGroup()
    {
        if (SingleGroupRow() is not { } row) return;
        if (row.IsChild || row.IsExpanded)
        {
            var head = CollapseGroup(row);
            var targetHead = head ?? (!row.IsChild ? row : null);
            if (head is not null)
                SelectWithoutRestore(head);
            if (targetHead is not null)
                RowFocusRequested?.Invoke(targetHead);
        }
        else
        {
            ExpandGroup(row);
        }
    }

    public bool ExpandGroup(HistoryRow? row)
    {
        if (row is null || !row.IsGroupHead || row.IsExpanded) return false;
        lock (refreshGate)
        {
            searchCollapsedGroups.Remove(row.GroupKey);
            expandedGroups.Add(row.GroupKey);
            ApplyFilterCore();
        }
        RaiseActionState();
        return true;
    }

    public HistoryRow? CollapseGroup(HistoryRow? row)
    {
        if (row is null || !row.HasVersions) return null;
        if (!row.IsChild && !row.IsExpanded) return null;
        var groupKey = row.GroupKey;
        var wasChild = row.IsChild;
        HistoryRow? head = null;
        lock (refreshGate)
        {
            expandedGroups.Remove(groupKey);
            if (lastAppliedQuery.Length > 0)
                searchCollapsedGroups.Add(groupKey);
            ApplyFilterCore();
            if (wasChild)
                head = Rows.FirstOrDefault(r => !r.IsChild && string.Equals(r.GroupKey, groupKey, StringComparison.Ordinal));
        }
        RaiseActionState();
        return head;
    }

    [RelayCommand] void ClearSearch() => SearchText = "";

    [RelayCommand]
    void ClearSelection()
    {
        Disarm();
        SelectedRow = null;
        SelectedEntry = null;
        SetRowSelection([]);
        SelectionCleared?.Invoke();
    }

    [RelayCommand] void ShowAll() => Show(favoritesOnly: false);
    [RelayCommand] void ShowFavorites() => Show(favoritesOnly: true);

    void Show(bool favoritesOnly)
    {
        FavoritesOnly = favoritesOnly;
        // A toggle button writes IsChecked locally when clicked, so republish even if the filter did not change.
        OnPropertyChanged(nameof(IsAllFilter));
        OnPropertyChanged(nameof(IsFavoritesFilter));
    }

    /// <summary>Clearing every entry is not undoable, so the first click only arms the button.</summary>
    [RelayCommand(CanExecute = nameof(HasEntries))]
    void Clear()
    {
        if (history.SnapshotEntries().Length == 0) return;
        if (!ClearArmed)
        {
            Disarm();
            var confirm = Loc.T("VM_History_ClearConfirmStatus");
            armedConfirmStatus = confirm;
            ClearArmed = true;
            report(confirm);
            return;
        }

        RunMutation(history.Clear);
        lock (refreshGate)
        {
            expandedGroups.Clear();
            searchCollapsedGroups.Clear();
        }
        Current = null;
        SelectedRow = null;
        SelectedEntry = null;
        SetRowSelection([]); // ghost rows must not stay actionable after the clear
        if (!Refresh())
            report(Loc.T("VM_History_ClearedStatus"));
    }

    [RelayCommand]
    void ToggleFavorite()
    {
        var entries = Targets();
        if (entries.Count == 0)
        {
            report(Loc.T("VM_History_NothingToFavorite"));
            return;
        }

        // One drive for the whole batch: anything still unstarred means star them all, else unstar all.
        var star = entries.Any(e => !e.Favorite);
        foreach (var entry in entries) entry.Favorite = star;
        if (!AfterFavoriteChange())
            report(entries.Count == 1
                ? star ? Loc.T("VM_History_AddedFavorite") : Loc.T("VM_History_RemovedFavorite")
                : star ? Loc.T("VM_History_AddedFavoritesMany", entries.Count) : Loc.T("VM_History_RemovedFavoritesMany", entries.Count));
    }

    [RelayCommand(CanExecute = nameof(HasCurrent))]
    void ToggleCurrentFavorite()
    {
        if (current is not { } entry)
        {
            report(Loc.T("VM_History_NothingToFavorite"));
            return;
        }
        Toggle(entry);
    }

    [RelayCommand]
    void ToggleFavoriteFor(HistoryEntry? entry)
    {
        if (entry is not null) Toggle(entry);
    }

    bool CanCopyTranslation() => SelectedFieldText(e => e.Output).Length > 0;
    bool CanCopySource() => SelectedFieldText(e => e.Source).Length > 0;

    string SelectedFieldText(Func<HistoryEntry, string> selector)
    {
        var parts = Targets().Select(selector).Where(s => !string.IsNullOrEmpty(s)).ToList();
        return parts.Count switch
        {
            0 => "",
            1 => parts[0],
            _ => string.Join("\n\n", parts),
        };
    }

    [RelayCommand]
    Task CopyOutputForAsync(HistoryEntry? entry)
    {
        if (entry is null || string.IsNullOrEmpty(entry.Output) || copyText is null)
            return Task.CompletedTask;
        return copyText(entry.Output);
    }

    [RelayCommand(CanExecute = nameof(CanCopyTranslation))]
    Task CopyTranslationAsync()
    {
        var text = SelectedFieldText(e => e.Output);
        if (text.Length == 0 || copyText is null) return Task.CompletedTask;
        return copyText(text);
    }

    [RelayCommand(CanExecute = nameof(CanCopySource))]
    Task CopySourceAsync()
    {
        var text = SelectedFieldText(e => e.Source);
        if (text.Length == 0 || copyText is null) return Task.CompletedTask;
        return copyText(text);
    }

    /// <summary>
    /// Speech is billed outside the translation (the mic before it, the sound button after it), so the amount
    /// is added to the entry the panel is showing. False when there is no such entry.
    /// </summary>
    public bool AddCost(double cost) => current is not null && AddCost(current, cost);

    /// <summary>Adds the amount to the given entry; false when it is gone from the history by now.</summary>
    public bool AddCost(HistoryEntry entry, double cost)
    {
        var updated = false;
        RunMutation(() => updated = history.AddCost(entry, cost));
        if (!updated) return false;
        Refresh(); // the spend label and group cost follow; the entry chip follows through the setter's raise
        return true;
    }

    /// <summary>Adds an extra request's usage to the given entry; unlike AddCost the tokens count even
    /// when no price is configured, so the cost may stay 0. False when the entry is gone by now.</summary>
    public bool AddUsage(HistoryEntry entry, TokenUsage usage, double cost)
    {
        var updated = false;
        RunMutation(() => updated = history.AddUsage(entry, usage, cost));
        if (!updated) return false;
        Refresh();
        return true;
    }

    /// <summary>
    /// The romanisation arrives after the entry is stored, so the row is written again with it. Nobody
    /// else sees this text: the sidebar row shows the source, the panes read it back on restore.
    /// </summary>
    public void SaveTransliteration(HistoryEntry entry, string source, string target) =>
        RunMutation(() => history.SaveTransliteration(entry, source, target));

    /// <summary>Alternatives arrive after the entry is stored, so the row is written again with them;
    /// a restored entry shows them without paying for the same request twice. No-op when the entry
    /// is gone from the history by now.</summary>
    public void SaveAlternatives(HistoryEntry? entry, string description, List<Alternative> items) =>
        RunMutation(() => history.SaveAlternatives(entry, description, items));

    /// <summary>Word insights likewise ride the entry they were read from.</summary>
    public void SaveInsights(HistoryEntry? entry, List<WordInsight> insights) =>
        RunMutation(() => history.SaveInsights(entry, insights));

    /// <summary>The same, with the insights of the wordings that are not on screen now.</summary>
    public void SaveInsightVersions(HistoryEntry? entry, List<WordInsight> insights, List<InsightVersion> versions) =>
        RunMutation(() => history.SaveInsightVersions(entry, insights, versions));

    /// <summary>Updates row preview visibility and tooltip when an entry's output changes live or is saved.</summary>
    internal void NotifyEntryOutputChanged(HistoryEntry? entry)
    {
        if (entry is null) return;
        HistoryRow? row;
        lock (refreshGate)
            row = rowCache.TryGetValue(entry, out var cached) ? cached : null;
        row?.RefreshOutputState();
        CopyTranslationCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Persists a post-edited or variant-substituted translation onto the entry.</summary>
    public void SaveOutput(HistoryEntry? entry, string output)
    {
        RunMutation(() => history.SaveOutput(entry, output));
        NotifyEntryOutputChanged(entry);
    }

    void Toggle(HistoryEntry entry)
    {
        entry.Favorite = !entry.Favorite;
        if (!AfterFavoriteChange())
            report(entry.Favorite ? Loc.T("VM_History_AddedFavorite") : Loc.T("VM_History_RemovedFavorite"));
    }

    bool AfterFavoriteChange()
    {
        RunMutation(history.Save);
        var reportedSaveNotice = Refresh();
        RaiseActionState();
        return reportedSaveNotice;
    }

    List<HistoryRow> TargetRows()
    {
        if (SelectedRows.Count > 0) return [.. SelectedRows];
        if (SelectedRow is { } pickedRow) return [pickedRow];
        if (SelectedEntry is { } pickedEntry) return [ResolveRowForEntry(pickedEntry)];
        if (current is { } entry) return [ResolveRowForEntry(entry)];
        return [];
    }

    /// <summary>The specific entries that copy and star act on (never silently touching hidden versions).</summary>
    List<HistoryEntry> Targets()
    {
        if (Selection.Count > 0) return [.. Selection];
        if (SelectedEntry is { } picked) return [picked];
        return current is { } entry ? [entry] : [];
    }

    /// <summary>
    /// The entries that Delete removes: a collapsed group deletes all of its visible group versions
    /// (all versions on the All tab, or the starred versions in that group on the Favorites tab);
    /// an expanded head, a child row, or a single-version row deletes only that specific version.
    /// </summary>
    internal List<HistoryEntry> DeleteTargets()
    {
        var rows = TargetRows();
        if (rows.Count == 0) return [];
        var seen = new HashSet<HistoryEntry>(ReferenceEqualityComparer.Instance);
        var result = new List<HistoryEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (row.IsCollapsedGroup)
            {
                foreach (var member in row.GroupEntries)
                    if (seen.Add(member)) result.Add(member);
            }
            else if (seen.Add(row.Entry))
            {
                result.Add(row.Entry);
            }
        }
        return result;
    }

    /// <summary>Deleting is not undoable, so the first click only arms the menu item.</summary>
    [RelayCommand]
    void DeleteSelected()
    {
        var entries = DeleteTargets();
        if (entries.Count == 0)
        {
            report(Loc.T("VM_History_SelectEntryFirst"));
            return;
        }

        if (!DeleteArmed)
        {
            Disarm();
            var confirm = entries.Count == 1
                ? Loc.T("VM_History_DeleteConfirmOne")
                : Loc.T("VM_History_DeleteConfirmMany", entries.Count);
            armedConfirmStatus = confirm;
            DeleteArmed = true;
            // the menu stays open on this click, so the confirm is the item now showing
            report(confirm);
            return;
        }

        RunMutation(() => history.Remove(entries));
        if (current is not null && entries.Contains(current)) Current = null;
        SelectedRow = null;
        SelectedEntry = null;
        SetRowSelection([]); // notify: CanAct must not stay true on the deleted rows
        if (!Refresh())
            report(entries.Count == 1 ? Loc.T("VM_History_DeletedOne") : Loc.T("VM_History_DeletedMany", entries.Count));
    }
}
