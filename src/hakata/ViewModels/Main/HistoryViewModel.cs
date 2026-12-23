using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.ViewModels;

/// <summary>The history sidebar: the visible entries, the favorites filter, search and the star / delete / clear actions.</summary>
public sealed partial class HistoryViewModel : Observable, IDisposable
{
    readonly History history;
    readonly Action<string> report;
    readonly Action<HistoryEntry> restore;
    readonly Func<string, Task>? copyText;
    bool selfMutating;
    bool disposed;

    public HistoryViewModel(History history, Action<string> report, Action<HistoryEntry> restore,
        Func<string, Task>? copyText = null)
    {
        this.history = history;
        this.report = report;
        this.restore = restore;
        this.copyText = copyText;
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
        Refresh();
        RaiseActionState();
        Notify(nameof(SearchMatchLabel), nameof(ClearButtonText), nameof(DeleteButtonText), nameof(DeleteRailText));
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

    public ObservableCollection<HistoryEntry> Entries { get; } = [];

    [ObservableProperty] private bool favoritesOnly;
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
    public int FavoritesCount { get; private set; }
    public bool HasEntries => TotalCount > 0;
    public string AllTabLabel => TotalCount > 0 ? Loc.T("VM_History_AllCount", TotalCount) : Loc.T("VM_History_All");
    public string FavTabLabel => FavoritesCount > 0 ? Loc.T("VM_History_FavoritesCount", FavoritesCount) : Loc.T("VM_History_Favorites");
    public string SearchMatchLabel => Loc.T("VM_History_SearchMatch", Entries.Count, FavoritesOnly ? FavoritesCount : TotalCount);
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
    public bool HasSummary => TotalCount > 0 && !HasMultiSelection;
    public string SummaryLabel
    {
        get
        {
            if (TotalCount == 0) return "";
            var countText = Loc.Plural("VM_History_EntrySingular", "VM_History_EntryPlural", TotalCount);
            return HasSpend
                ? Loc.T("VM_History_SummaryWithSpend", countText, SpendLabel)
                : countText;
        }
    }
    public string SelectionLabel => Loc.Plural("VM_History_SelectionSingular", "VM_History_SelectionPlural", Selection.Count);

    /// <summary>Raised when ClearSelection runs so the ListBox can clear SelectedItems as well.</summary>
    public event Action? SelectionCleared;

    /// <summary>Every row picked in the list: Shift+click extends, Ctrl+click toggles one.</summary>
    public IReadOnlyList<HistoryEntry> Selection { get; private set; } = [];

    public void SetSelection(IEnumerable<HistoryEntry> entries)
    {
        var next = entries as HistoryEntry[] ?? [.. entries];
        var changed = Selection.Count != next.Length || !Selection.SequenceEqual(next);
        Selection = next;
        if (changed) Disarm();
        RaiseActionState();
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
        ? Loc.T("VM_History_ClearConfirmCount", history.SnapshotEntries().Length)
        : Loc.T("VM_History_Clear");

    /// <summary>Says how much the armed click will delete, instead of a bare "confirm".</summary>
    public string ClearTip => ClearArmed
        ? Loc.T("VM_History_ClearTipArmed", history.SnapshotEntries().Length)
        : Loc.T("VM_History_ClearTip");

    public string DeleteButtonText => DeleteArmed ? Loc.T("VM_History_ConfirmDelete") : Loc.T("VM_History_DeleteSelected");
    public string DeleteRailText => DeleteArmed ? Loc.T("VM_History_Confirm") : Loc.T("VM_History_Delete");

    /// <summary>Says how much the armed click will delete, instead of a bare "confirm".</summary>
    public string DeleteTip
    {
        get
        {
            if (!DeleteArmed) return Loc.T("VM_History_DeleteTip");
            var count = Targets().Count;
            return count == 1 ? Loc.T("VM_History_DeleteTipArmedOne") : Loc.T("VM_History_DeleteTipArmedMany", count);
        }
    }

    void RaiseActionState()
    {
        Notify(nameof(CanAct), nameof(HasCurrent), nameof(HasSelection), nameof(HasMultiSelection),
            nameof(ShowDeleteInFooter), nameof(HasSummary), nameof(SelectionLabel),
            nameof(FavoriteIcon), nameof(FavoriteText), nameof(FavoriteTip),
            nameof(CurrentFavoriteIcon), nameof(CurrentFavoriteTip), nameof(DeleteTip));
        ToggleCurrentFavoriteCommand.NotifyCanExecuteChanged();
        CopyTranslationCommand.NotifyCanExecuteChanged();
        CopySourceCommand.NotifyCanExecuteChanged();
    }

    string lastAppliedQuery = "";

    partial void OnFavoritesOnlyChanged(bool value) => ApplyFilter();

    partial void OnSearchTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        var trimmed = value?.Trim() ?? "";
        if (string.Equals(trimmed, lastAppliedQuery, StringComparison.Ordinal)) return;
        ApplyFilter();
    }

    partial void OnClearArmedChanged(bool value) =>
        Notify(nameof(ClearButtonText), nameof(ClearTip));

    partial void OnDeleteArmedChanged(bool value) =>
        Notify(nameof(DeleteButtonText), nameof(DeleteRailText), nameof(DeleteTip), nameof(ShowDeleteInFooter));

    partial void OnSelectedEntryChanged(HistoryEntry? value)
    {
        Disarm();
        if (value is not null)
        {
            if (ReferenceEquals(value, suppressRestoreEntry))
                suppressRestoreEntry = null;
            else
                restore(value);
        }
        RaiseActionState();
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

        var snapshot = history.SnapshotEntries();
        TotalCount = snapshot.Length;
        var favCount = 0;
        var spent = 0d;
        foreach (var entry in snapshot)
        {
            if (entry.Favorite) favCount++;
            spent += entry.Cost;
        }
        FavoritesCount = favCount;
        HasSpend = spent > 0;
        SpendLabel = HasSpend ? Loc.T("VM_History_Spent", Pricing.CostLabel(spent)) : "";

        ApplyFilter(snapshot);

        Notify(nameof(SpendLabel), nameof(HasSpend), nameof(TotalCount), nameof(FavoritesCount),
            nameof(HasEntries), nameof(AllTabLabel), nameof(FavTabLabel),
            nameof(HasSummary), nameof(SummaryLabel), nameof(ClearTip),
            nameof(FavoriteIcon), nameof(FavoriteText), nameof(FavoriteTip),
            nameof(CurrentFavoriteIcon), nameof(CurrentFavoriteTip));
        ClearCommand.NotifyCanExecuteChanged();
        CopyTranslationCommand.NotifyCanExecuteChanged();
        CopySourceCommand.NotifyCanExecuteChanged();
        return reportedSaveNotice;
    }

    void ApplyFilter(HistoryEntry[]? snapshot = null)
    {
        var all = snapshot ?? history.SnapshotEntries();
        var query = SearchText?.Trim() ?? "";
        lastAppliedQuery = query;
        var tokens = query.Length == 0
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var wanted = new List<HistoryEntry>(all.Length);
        foreach (var entry in all)
        {
            if (FavoritesOnly && !entry.Favorite) continue;
            if (tokens.Length == 0 || Matches(entry, tokens)) wanted.Add(entry);
        }

        // Reference equality: HistoryEntry is a record whose value-equality compares every string field.
        CollectionSync.InPlace(Entries, wanted, ReferenceEqualityComparer.Instance);

        IsEmpty = Entries.Count == 0;
        EmptyText = query.Length > 0
            ? Loc.T("VM_History_EmptySearch")
            : FavoritesOnly
                ? Loc.T("VM_History_EmptyFavorites")
                : Loc.T("VM_History_Empty");
        Disarm();
        Notify(nameof(SearchMatchLabel), nameof(EmptyIcon));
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
        // the stored extras are searched too (parsed values only, cached per entry, no JSON key noise)
        entry.ExtrasSearchText.Contains(token, StringComparison.OrdinalIgnoreCase);

    /// <summary>Re-renders the relative timestamps without rebuilding the list.</summary>
    public void RefreshAgo()
    {
        foreach (var entry in Entries) entry.RaiseAgoChanged();
    }

    /// <summary>A selection change, list refresh, or Esc cancels a pending confirm-click.</summary>
    public bool Disarm()
    {
        var disarmed = ClearArmed || DeleteArmed;
        if (ClearArmed) ClearArmed = false;
        if (DeleteArmed) DeleteArmed = false;
        return disarmed;
    }

    [RelayCommand] void ClearSearch() => SearchText = "";

    [RelayCommand]
    void ClearSelection()
    {
        Disarm();
        SelectedEntry = null;
        SetSelection([]);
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
            var confirm = Loc.T("VM_History_ClearConfirmStatus");
            armedConfirmStatus = confirm;
            ClearArmed = true;
            report(confirm);
            return;
        }

        RunMutation(history.Clear);
        Current = null;
        SetSelection([]); // ghost rows must not stay actionable after the clear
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
        Refresh(); // the spend label follows; the chip follows through the setter's raise
        return true;
    }

    /// <summary>Adds an extra request's usage to the given entry; unlike AddCost the tokens count even
    /// when no price is configured, so the cost may stay 0. False when the entry is gone by now.</summary>
    public bool AddUsage(HistoryEntry entry, TokenUsage usage, double cost)
    {
        var updated = false;
        RunMutation(() => updated = history.AddUsage(entry, usage, cost));
        if (!updated) return false;
        Refresh(); // the spend label follows; the chip follows through the setter's raise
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

    /// <summary>Persists a post-edited or variant-substituted translation onto the entry.</summary>
    public void SaveOutput(HistoryEntry? entry, string output) =>
        RunMutation(() => history.SaveOutput(entry, output));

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

    /// <summary>The rows the star and delete buttons act on: the whole selection, else the picked row.</summary>
    List<HistoryEntry> Targets()
    {
        if (Selection.Count > 0) return [.. Selection];
        if (SelectedEntry is { } picked) return [picked];
        return current is { } entry ? [entry] : [];
    }

    /// <summary>Deleting is not undoable, so the first click only arms the menu item.</summary>
    [RelayCommand]
    void DeleteSelected()
    {
        var entries = Targets();
        if (entries.Count == 0)
        {
            report(Loc.T("VM_History_SelectEntryFirst"));
            return;
        }

        if (!DeleteArmed)
        {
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
        SelectedEntry = null;
        SetSelection([]); // notify: CanAct must not stay true on the deleted rows
        if (!Refresh())
            report(entries.Count == 1 ? Loc.T("VM_History_DeletedOne") : Loc.T("VM_History_DeletedMany", entries.Count));
    }
}
