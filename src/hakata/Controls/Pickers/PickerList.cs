using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Hakata.Controls;

/// <summary>
/// The searchable list portion shared by pickers and menus: focused search box over a virtualized
/// row list with exact-id-first ranking, pointer/keyboard commit, Escape cancel, configurable
/// search placeholder/empty text, and an optional per-row action button. The host decides what a
/// commit means (close a popup, hide a flyout) by handling <see cref="RowCommitted"/>.
/// </summary>
public class PickerList : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<PickerRow>?> ItemsProperty =
        AvaloniaProperty.Register<PickerList, IReadOnlyList<PickerRow>?>(nameof(Items));

    public static readonly StyledProperty<string?> SearchPlaceholderProperty =
        AvaloniaProperty.Register<PickerList, string?>(nameof(SearchPlaceholder));

    public static readonly StyledProperty<string?> EmptyTextProperty =
        AvaloniaProperty.Register<PickerList, string?>(nameof(EmptyText));

    public static readonly StyledProperty<string?> SearchAutomationNameProperty =
        AvaloniaProperty.Register<PickerList, string?>(nameof(SearchAutomationName));

    public static readonly StyledProperty<bool> ShowSearchProperty =
        AvaloniaProperty.Register<PickerList, bool>(nameof(ShowSearch), true);

    readonly Grid body;
    readonly TextBox searchBox;
    readonly IconButton clearSearchButton;
    readonly ListBox listBox;
    readonly TextBlock emptyLabel;
    INotifyCollectionChanged? watchedItems;
    string lastQuery = "";
    bool preserveScrollOnNextRefresh;
    bool selectionMovedByUser;
    Vector? savedScrollOffset;

    public event EventHandler<PickerRow>? RowCommitted;
    public event EventHandler<PickerRow>? RowActionInvoked;
    public event EventHandler? CancelRequested;

    public PickerList()
    {
        var searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Magnify,
            IconSize = 14,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            [!MaterialIcon.ForegroundProperty] = this.GetResourceObservable("TextMuted").ToBinding(),
        };

        clearSearchButton = new IconButton
        {
            Classes = { "pickerAction" },
            Focusable = false,
            Icon = MaterialIconKind.Close,
            IconSize = 12,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        clearSearchButton.Click += OnClearSearchClick;

        searchBox = new TextBox
        {
            FontSize = 12,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(6, 4),
            InnerLeftContent = searchIcon,
            InnerRightContent = clearSearchButton,
        };
        searchBox.TextChanged += OnSearchTextChanged;
        searchBox.KeyDown += OnSearchKeyDown;

        listBox = new ListBox
        {
            MaxHeight = 290,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionMode = SelectionMode.Single,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<PickerRow>((row, _) => BuildRow(row)),
        };
        var rowStyle = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x));
        rowStyle.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(8, 5)));
        rowStyle.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, 0d));
        rowStyle.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.CornerRadiusProperty, new CornerRadius(5)));
        listBox.Styles.Add(rowStyle);
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        listBox.AddHandler(PointerReleasedEvent, OnListPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        listBox.KeyDown += OnListKeyDown;

        emptyLabel = new TextBlock
        {
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14),
            IsVisible = false,
            [!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextMuted").ToBinding(),
        };

        var listHost = new Grid();
        listHost.Children.Add(listBox);
        listHost.Children.Add(emptyLabel);

        body = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 6,
        };
        Grid.SetRow(searchBox, 0);
        Grid.SetRow(listHost, 1);
        body.Children.Add(searchBox);
        body.Children.Add(listHost);
        Content = body;
        SyncLocalizedLabels();
        RefreshFilteredRows();
    }

    public IReadOnlyList<PickerRow>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public string? SearchPlaceholder
    {
        get => GetValue(SearchPlaceholderProperty);
        set => SetValue(SearchPlaceholderProperty, value);
    }

    public string? EmptyText
    {
        get => GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string? SearchAutomationName
    {
        get => GetValue(SearchAutomationNameProperty);
        set => SetValue(SearchAutomationNameProperty, value);
    }

    public bool ShowSearch
    {
        get => GetValue(ShowSearchProperty);
        set => SetValue(ShowSearchProperty, value);
    }

    /// <summary>Clears the query and rebuilds the rows without touching the caller's selection.</summary>
    public void ResetSearch()
    {
        selectionMovedByUser = false;
        var hadText = !string.IsNullOrEmpty(searchBox.Text);
        searchBox.Text = "";
        clearSearchButton.IsVisible = false;
        if (!hadText) RefreshFilteredRows();
    }

    public void FocusSearch()
    {
        selectionMovedByUser = false;
        if (!ShowSearch)
        {
            FocusList();
            return;
        }
        SelectAndScrollSelectedRow();
        searchBox.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (!searchBox.IsEffectivelyVisible) return;
            if (!selectionMovedByUser && string.IsNullOrEmpty(searchBox.Text))
                SelectAndScrollSelectedRow();
            searchBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    void FocusList()
    {
        selectionMovedByUser = false;
        SelectAndScrollSelectedRow(fallbackFirst: true);
        listBox.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (!listBox.IsEffectivelyVisible) return;
            if (!selectionMovedByUser)
                SelectAndScrollSelectedRow(fallbackFirst: true);
            listBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    void SelectAndScrollSelectedRow(bool fallbackFirst = false)
    {
        if (listBox.ItemsSource is not IReadOnlyList<PickerRow> rows || rows.Count == 0) return;
        var idx = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelected) { idx = i; break; }
        }
        if (idx < 0 && fallbackFirst) idx = 0;
        if (idx < 0) return;
        listBox.SelectedIndex = idx;
        if (rows.Count > 8) listBox.ScrollIntoView(rows[idx]);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        if (watchedItems is not null)
        {
            watchedItems.CollectionChanged -= OnItemsCollectionChanged;
            watchedItems.CollectionChanged += OnItemsCollectionChanged;
        }
        SyncLocalizedLabels();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsCollectionChanged;
        base.OnDetachedFromVisualTree(e);
    }

    internal void RefreshLocalizedLabels() => SyncLocalizedLabels();

    void OnLanguageChanged() => SyncLocalizedLabels();

    void SyncLocalizedLabels()
    {
        ToolTip.SetTip(clearSearchButton, Loc.T("Controls_Picker_ClearSearchTip"));
        AutomationProperties.SetName(clearSearchButton, Loc.T("Controls_Picker_ClearSearchName"));
        searchBox.PlaceholderText = SearchPlaceholder ?? Loc.T("Controls_Picker_SearchPlaceholder");
        AutomationProperties.SetName(searchBox, SearchAutomationName ?? Loc.T("Controls_Picker_SearchName"));
        emptyLabel.Text = EmptyText ?? Loc.T("Controls_Picker_NoMatches");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsCollectionChanged;
            watchedItems = change.NewValue as INotifyCollectionChanged;
            if (watchedItems is not null) watchedItems.CollectionChanged += OnItemsCollectionChanged;
            RefreshFilteredRows();
        }
        else if (change.Property == SearchPlaceholderProperty)
        {
            searchBox.PlaceholderText = change.GetNewValue<string?>() ?? Loc.T("Controls_Picker_SearchPlaceholder");
        }
        else if (change.Property == EmptyTextProperty)
        {
            emptyLabel.Text = change.GetNewValue<string?>() ?? Loc.T("Controls_Picker_NoMatches");
        }
        else if (change.Property == SearchAutomationNameProperty)
        {
            AutomationProperties.SetName(searchBox, change.GetNewValue<string?>() ?? Loc.T("Controls_Picker_SearchName"));
        }
        else if (change.Property == ShowSearchProperty)
        {
            var show = change.GetNewValue<bool>();
            searchBox.IsVisible = show;
            body.RowSpacing = show ? 6 : 0;
        }
    }

    void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshFilteredRows();

    void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        searchBox.Text = "";
        searchBox.Focus();
    }

    void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        clearSearchButton.IsVisible = !string.IsNullOrEmpty(searchBox.Text);
        RefreshFilteredRows();
    }

    void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (e.Key == Key.Down)
        {
            selectionMovedByUser = true;
            MoveHighlight(+1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up)
        {
            selectionMovedByUser = true;
            MoveHighlight(-1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            CommitHighlightedOrFirst();
            e.Handled = true;
            return;
        }
        if (IsRowActionShortcut(e))
        {
            if (InvokeHighlightedRowAction())
                e.Handled = true;
            return;
        }
        if (IsClearSearchShortcut(e) && !string.IsNullOrEmpty(searchBox.Text))
        {
            searchBox.Text = "";
            e.Handled = true;
        }
    }

    void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            selectionMovedByUser = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (listBox.SelectedItem is PickerRow row)
                CommitSelection(row);
            e.Handled = true;
        }
        else if (IsRowActionShortcut(e) && InvokeHighlightedRowAction())
        {
            e.Handled = true;
        }
    }

    static bool IsRowActionShortcut(KeyEventArgs e) =>
        (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Alt) ||
        (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control) ||
        (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None);

    static bool IsClearSearchShortcut(KeyEventArgs e) =>
        (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Control) ||
        (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Alt);

    bool InvokeHighlightedRowAction()
    {
        var target = listBox.SelectedItem as PickerRow
            ?? (listBox.ItemsSource is IReadOnlyList<PickerRow> rows && rows.Count > 0 ? rows[0] : null);
        if (target is not { HasRowAction: true }) return false;
        InvokeRowAction(target);
        return true;
    }

    void InvokeRowAction(PickerRow target)
    {
        savedScrollOffset = listBox.FindDescendantOfType<ScrollViewer>()?.Offset;
        preserveScrollOnNextRefresh = true;
        try
        {
            RowActionInvoked?.Invoke(this, target);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                preserveScrollOnNextRefresh = false;
                savedScrollOffset = null;
            }, DispatcherPriority.Background);
        }
    }

    void OnListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (e.Source is not Visual v) return;
        if (v.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (v.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;
        if (v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is PickerRow row)
        {
            CommitSelection(row);
            e.Handled = true;
        }
    }

    void MoveHighlight(int delta)
    {
        if (listBox.ItemsSource is not IReadOnlyList<PickerRow> rows || rows.Count == 0) return;
        var next = listBox.SelectedIndex < 0
            ? (delta > 0 ? 0 : rows.Count - 1)
            : Math.Clamp(listBox.SelectedIndex + delta, 0, rows.Count - 1);
        listBox.SelectedIndex = next;
        listBox.ScrollIntoView(rows[next]);
    }

    bool CommitHighlightedOrFirst()
    {
        if (listBox.SelectedItem is PickerRow selected)
        {
            CommitSelection(selected);
            return true;
        }
        if (listBox.ItemsSource is IReadOnlyList<PickerRow> rows && rows.Count > 0)
        {
            CommitSelection(rows[0]);
            return true;
        }
        return false;
    }

    void CommitSelection(PickerRow row) => RowCommitted?.Invoke(this, row);

    void RefreshFilteredRows()
    {
        var query = searchBox.Text?.Trim() ?? "";
        var sameQuery = string.Equals(query, lastQuery, StringComparison.Ordinal);
        var prevId = sameQuery ? (listBox.SelectedItem as PickerRow)?.Id : null;
        var preserveScroll = preserveScrollOnNextRefresh && sameQuery;
        var offsetToRestore = preserveScroll ? savedScrollOffset : null;
        lastQuery = query;

        var source = Items ?? [];
        List<PickerRow> rows;
        if (query.Length == 0)
        {
            rows = new List<PickerRow>(source.Count);
            rows.AddRange(source);
        }
        else
        {
            var ranked = new List<(PickerRow Row, int Tier, int Index)>(32);
            for (var i = 0; i < source.Count; i++)
            {
                var row = source[i];
                var tier = RankRow(query, row);
                if (tier < FuzzyMatch.NoMatch)
                    ranked.Add((row, tier, i));
            }
            ranked.Sort((a, b) =>
            {
                var cmp = a.Tier.CompareTo(b.Tier);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
            rows = new List<PickerRow>(ranked.Count);
            foreach (var entry in ranked)
                rows.Add(entry.Row);
        }

        listBox.ItemsSource = rows;
        listBox.Padding = rows.Count <= 8 ? new Thickness(0) : new Thickness(0, 0, 14, 0);
        emptyLabel.IsVisible = rows.Count == 0;

        if (prevId is not null)
        {
            var idx = rows.FindIndex(r => string.Equals(r.Id, prevId, StringComparison.OrdinalIgnoreCase));
            listBox.SelectedIndex = idx >= 0 ? idx : (query.Length > 0 && rows.Count > 0 ? 0 : -1);
            if (!preserveScroll && idx >= 0 && rows.Count > 8) listBox.ScrollIntoView(rows[idx]);
        }
        else if (query.Length > 0 && rows.Count > 0)
            listBox.SelectedIndex = 0;
        else
            listBox.SelectedIndex = -1;

        if (offsetToRestore is { } offset)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (listBox.FindDescendantOfType<ScrollViewer>() is { } sv)
                {
                    var maxY = Math.Max(0, sv.ScrollBarMaximum.Y);
                    var maxX = Math.Max(0, sv.ScrollBarMaximum.X);
                    sv.Offset = new Vector(Math.Clamp(offset.X, 0, maxX), Math.Clamp(offset.Y, 0, maxY));
                }
            }, DispatcherPriority.Loaded);
        }
    }

    static int RankRow(string query, PickerRow row)
    {
        if (string.Equals(row.Id, query, StringComparison.OrdinalIgnoreCase))
            return 0;

        var labelRank = FuzzyMatch.Rank(query, row.Label);
        var best = labelRank < FuzzyMatch.NoMatch ? 1 + labelRank * 2 : FuzzyMatch.NoMatch;

        var idRank = FuzzyMatch.Rank(query, row.Id);
        if (idRank < FuzzyMatch.NoMatch)
        {
            var idTier = 2 + idRank * 2;
            if (idTier < best) best = idTier;
        }

        if (!string.IsNullOrEmpty(row.SearchAliases))
        {
            if (!row.SearchAliases.Contains('\n'))
            {
                var aliasRank = FuzzyMatch.Rank(query, row.SearchAliases);
                if (aliasRank < FuzzyMatch.NoMatch)
                {
                    var aliasTier = 2 + aliasRank * 2;
                    if (aliasTier < best) best = aliasTier;
                }
            }
            else
            {
                foreach (var alias in row.SearchAliases.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var aliasRank = FuzzyMatch.Rank(query, alias);
                    if (aliasRank < FuzzyMatch.NoMatch)
                    {
                        var aliasTier = 2 + aliasRank * 2;
                        if (aliasTier < best) best = aliasTier;
                    }
                }
            }
        }

        return best;
    }

    Control BuildRow(PickerRow? row)
    {
        var nameBlock = new TextBlock
        {
            Text = row?.Label ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
        };
        if (row is not null && !string.IsNullOrEmpty(row.Label))
            ToolTip.SetTip(nameBlock, row.Label);

        var checkIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Check,
            IconSize = 13,
            Margin = new Thickness(6, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = row?.IsSelected == true,
        };
        checkIcon[!MaterialIcon.ForegroundProperty] = checkIcon.GetResourceObservable("AccentForeground").ToBinding();

        var actionBtn = new IconButton
        {
            Icon = row?.RowActionIcon ?? MaterialIconKind.StarOutline,
            IconSize = 14,
            Padding = new Thickness(4, 0),
            MinWidth = 24,
            MinHeight = 24,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            IsVisible = row?.HasRowAction == true,
        };
        actionBtn.Classes.Add("quiet");
        actionBtn.Classes.Add(row?.IsStarred == true ? "starred" : "rowAction");
        ToolTip.SetTip(actionBtn, row?.RowActionTip ?? "");
        AutomationProperties.SetName(actionBtn, row?.RowActionName ?? "");
        if (row is not null)
        {
            var captured = row;
            actionBtn.Click += (_, e) =>
            {
                e.Handled = true;
                InvokeRowAction(captured);
            };
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
        };
        Grid.SetColumn(nameBlock, 0);
        Grid.SetColumn(checkIcon, 1);
        Grid.SetColumn(actionBtn, 2);
        grid.Children.Add(nameBlock);
        grid.Children.Add(checkIcon);
        grid.Children.Add(actionBtn);
        return grid;
    }
}
