using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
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

/// <summary>One row of a searchable picker: stable id (exact-match ranking and row action payload),
/// display label, selection/star state, and optional per-row action chrome.</summary>
public sealed record PickerRow(
    string Id,
    string Label,
    bool IsSelected = false,
    bool IsStarred = false,
    bool HasRowAction = false,
    MaterialIconKind RowActionIcon = MaterialIconKind.StarOutline,
    string? RowActionTip = null,
    string? RowActionName = null,
    object? Value = null)
{
    public override string ToString() => Label;
}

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
        var hadText = !string.IsNullOrEmpty(searchBox.Text);
        searchBox.Text = "";
        clearSearchButton.IsVisible = false;
        if (!hadText) RefreshFilteredRows();
    }

    public void FocusSearch()
    {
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
            if (string.IsNullOrEmpty(searchBox.Text))
                SelectAndScrollSelectedRow();
            searchBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    void FocusList()
    {
        SelectAndScrollSelectedRow(fallbackFirst: true);
        listBox.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (!listBox.IsEffectivelyVisible) return;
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
        if (e.Key is Key.Escape or Key.Tab)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down)
        {
            MoveHighlight(+1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up)
        {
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
        if (e.Key is Key.Escape or Key.Tab)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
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
        (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) ||
        (e.Key == Key.D && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
        e.Key == Key.F2;

    static bool IsClearSearchShortcut(KeyEventArgs e) =>
        (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
        (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Alt));

    bool InvokeHighlightedRowAction()
    {
        var target = listBox.SelectedItem as PickerRow
            ?? (listBox.ItemsSource is IReadOnlyList<PickerRow> rows && rows.Count > 0 ? rows[0] : null);
        if (target is not { HasRowAction: true }) return false;
        RowActionInvoked?.Invoke(this, target);
        return true;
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
        lastQuery = query;

        var source = Items ?? [];
        List<PickerRow>? exactId = null;
        var rows = new List<PickerRow>(query.Length == 0 ? source.Count : 32);

        foreach (var row in source)
        {
            if (query.Length > 0 && !MatchesQuery(query, row)) continue;
            if (query.Length > 0 && string.Equals(row.Id, query, StringComparison.OrdinalIgnoreCase))
                (exactId ??= []).Add(row);
            else
                rows.Add(row);
        }

        if (exactId is { Count: > 0 })
            rows.InsertRange(0, exactId);

        listBox.ItemsSource = rows;
        listBox.Padding = rows.Count <= 8 ? new Thickness(0) : new Thickness(0, 0, 10, 0);
        emptyLabel.IsVisible = rows.Count == 0;

        if (prevId is not null)
        {
            var idx = rows.FindIndex(r => string.Equals(r.Id, prevId, StringComparison.OrdinalIgnoreCase));
            listBox.SelectedIndex = idx >= 0 ? idx : (query.Length > 0 && rows.Count > 0 ? 0 : -1);
            if (idx >= 0 && rows.Count > 8) listBox.ScrollIntoView(rows[idx]);
        }
        else if (query.Length > 0 && rows.Count > 0)
            listBox.SelectedIndex = 0;
        else
            listBox.SelectedIndex = -1;
    }

    static bool MatchesQuery(string query, PickerRow row) =>
        FuzzyMatch.Matches(query, row.Label) ||
        string.Equals(row.Id, query, StringComparison.OrdinalIgnoreCase);

    Control BuildRow(PickerRow? row)
    {
        var nameBlock = new TextBlock
        {
            Text = row?.Label ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
        };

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
            MinHeight = 0,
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
                RowActionInvoked?.Invoke(this, captured);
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

/// <summary>
/// Generic picker: a trigger button showing the caller-computed label (plus optional star) that
/// opens a <see cref="PickerList"/> popup. Callers supply already-built <see cref="PickerRow"/>s
/// and react to <see cref="RowCommitted"/>; <see cref="RowActionCommand"/> receives a row's id.
/// </summary>
public class SearchablePicker : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<PickerRow>?> ItemsProperty =
        AvaloniaProperty.Register<SearchablePicker, IReadOnlyList<PickerRow>?>(nameof(Items));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SearchablePicker, string?>(nameof(Label));

    public static readonly StyledProperty<bool> IsStarredProperty =
        AvaloniaProperty.Register<SearchablePicker, bool>(nameof(IsStarred));

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<SearchablePicker, string?>(nameof(PlaceholderText));

    public static readonly StyledProperty<string?> SearchPlaceholderProperty =
        AvaloniaProperty.Register<SearchablePicker, string?>(nameof(SearchPlaceholder));

    public static readonly StyledProperty<string?> EmptyTextProperty =
        AvaloniaProperty.Register<SearchablePicker, string?>(nameof(EmptyText));

    public static readonly StyledProperty<string?> SearchAutomationNameProperty =
        AvaloniaProperty.Register<SearchablePicker, string?>(nameof(SearchAutomationName));

    public static readonly StyledProperty<ICommand?> RowActionCommandProperty =
        AvaloniaProperty.Register<SearchablePicker, ICommand?>(nameof(RowActionCommand));

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<SearchablePicker, bool>(
            nameof(IsDropDownOpen),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowSearchProperty =
        AvaloniaProperty.Register<SearchablePicker, bool>(nameof(ShowSearch), true);

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<SearchablePicker, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<object?> SelectedItemProperty =
        AvaloniaProperty.Register<SearchablePicker, object?>(
            nameof(SelectedItem),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SearchablePicker, int>(
            nameof(SelectedIndex),
            -1,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<SearchablePicker, IDataTemplate?>(nameof(ItemTemplate));

    readonly Button triggerButton;
    readonly TextBlock displayLabel;
    readonly MaterialIcon displayStarIcon;
    readonly MaterialIcon chevronIcon;
    readonly Popup popup;
    readonly Border popupFrame;
    readonly PickerList list;
    INotifyCollectionChanged? watchedItemsSource;
    bool syncingOpenState;
    bool syncingSelection;

    public event EventHandler<PickerRow>? RowCommitted;
    public event EventHandler? DropDownClosed;

    static SearchablePicker()
    {
        VerticalAlignmentProperty.OverrideDefaultValue<SearchablePicker>(VerticalAlignment.Center);
        HorizontalContentAlignmentProperty.OverrideDefaultValue<SearchablePicker>(HorizontalAlignment.Stretch);
        VerticalContentAlignmentProperty.OverrideDefaultValue<SearchablePicker>(VerticalAlignment.Stretch);
        MinHeightProperty.OverrideDefaultValue<SearchablePicker>(32);
        FontSizeProperty.OverrideDefaultValue<SearchablePicker>(13);
        PaddingProperty.OverrideDefaultValue<SearchablePicker>(new Thickness(10, 4));
    }

    public SearchablePicker()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        displayLabel = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        displayStarIcon = new MaterialIcon
        {
            Classes = { "pickerStar" },
            Kind = MaterialIconKind.Star,
            IconSize = 12,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };

        chevronIcon = new MaterialIcon
        {
            Classes = { "pickerChevron" },
            Kind = MaterialIconKind.MenuDown,
            IconSize = 16,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var triggerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
        };
        Grid.SetColumn(displayLabel, 0);
        Grid.SetColumn(displayStarIcon, 1);
        Grid.SetColumn(chevronIcon, 2);
        triggerGrid.Children.Add(displayLabel);
        triggerGrid.Children.Add(displayStarIcon);
        triggerGrid.Children.Add(chevronIcon);

        triggerButton = new Button
        {
            Classes = { "pickerTrigger" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = triggerGrid,
            [!Button.FontSizeProperty] = this.GetObservable(FontSizeProperty).ToBinding(),
            [!Button.MinHeightProperty] = this.GetObservable(MinHeightProperty).ToBinding(),
            [!Button.PaddingProperty] = this.GetObservable(PaddingProperty).ToBinding(),
        };
        triggerButton.Click += (_, _) => IsDropDownOpen = !IsDropDownOpen;
        triggerButton.KeyDown += OnTriggerKeyDown;

        list = new PickerList();
        list.RowCommitted += (_, row) =>
        {
            if (ItemsSource is not null)
                SelectedItem = row.Value;
            CloseAndFocusTrigger();
            RowCommitted?.Invoke(this, row);
        };
        list.CancelRequested += (_, _) => CloseAndFocusTrigger();
        list.RowActionInvoked += (_, row) => RowActionCommand?.Execute(row.Id);

        popupFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            MaxWidth = 360,
            Child = list,
            [!Border.BackgroundProperty] = this.GetResourceObservable("PageBg").ToBinding(),
            [!Border.BorderBrushProperty] = this.GetResourceObservable("Line").ToBinding(),
        };

        popup = new Popup
        {
            PlacementTarget = triggerButton,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Child = popupFrame,
        };
        popup.Opened += OnPopupOpened;
        popup.Closed += OnPopupClosed;

        var root = new Panel();
        root.Children.Add(triggerButton);
        root.Children.Add(popup);
        Content = root;

        UpdateTriggerDisplay();
    }

    public IReadOnlyList<PickerRow>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public bool IsStarred
    {
        get => GetValue(IsStarredProperty);
        set => SetValue(IsStarredProperty, value);
    }

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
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

    public ICommand? RowActionCommand
    {
        get => GetValue(RowActionCommandProperty);
        set => SetValue(RowActionCommandProperty, value);
    }

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    public bool ShowSearch
    {
        get => GetValue(ShowSearchProperty);
        set => SetValue(ShowSearchProperty, value);
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public IDataTemplate? ItemTemplate
    {
        get => GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        if (watchedItemsSource is not null)
        {
            watchedItemsSource.CollectionChanged -= OnItemsSourceCollectionChanged;
            watchedItemsSource.CollectionChanged += OnItemsSourceCollectionChanged;
        }
        OnLanguageChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (watchedItemsSource is not null)
            watchedItemsSource.CollectionChanged -= OnItemsSourceCollectionChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnLanguageChanged()
    {
        list.RefreshLocalizedLabels();
        if (ItemsSource is not null) RebuildRowsFromItemsSource();
        UpdateTriggerDisplay();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            if (ItemsSource is null)
                list.Items = change.GetNewValue<IReadOnlyList<PickerRow>?>();
            UpdateTriggerDisplay();
        }
        else if (change.Property == ItemsSourceProperty)
        {
            if (watchedItemsSource is not null)
                watchedItemsSource.CollectionChanged -= OnItemsSourceCollectionChanged;
            watchedItemsSource = change.NewValue as INotifyCollectionChanged;
            if (watchedItemsSource is not null)
                watchedItemsSource.CollectionChanged += OnItemsSourceCollectionChanged;
            SyncSelectionFromIndexOrItem();
            RebuildRowsFromItemsSource();
            UpdateTriggerDisplay();
        }
        else if (change.Property == SelectedItemProperty)
        {
            if (!syncingSelection && ItemsSource is not null)
            {
                syncingSelection = true;
                try { SelectedIndex = IndexOfItem(SelectedItem); }
                finally { syncingSelection = false; }
            }
            if (ItemsSource is not null) RebuildRowsFromItemsSource();
            UpdateTriggerDisplay();
        }
        else if (change.Property == SelectedIndexProperty)
        {
            if (!syncingSelection && ItemsSource is not null)
            {
                syncingSelection = true;
                try { SelectedItem = ItemAt(SelectedIndex); }
                finally { syncingSelection = false; }
            }
            if (ItemsSource is not null) RebuildRowsFromItemsSource();
            UpdateTriggerDisplay();
        }
        else if (change.Property == ItemTemplateProperty)
        {
            if (ItemsSource is not null) RebuildRowsFromItemsSource();
            UpdateTriggerDisplay();
        }
        else if (change.Property == ShowSearchProperty)
        {
            list.ShowSearch = change.GetNewValue<bool>();
        }
        else if (change.Property == LabelProperty ||
                 change.Property == PlaceholderTextProperty ||
                 change.Property == IsStarredProperty)
        {
            UpdateTriggerDisplay();
        }
        else if (change.Property == SearchPlaceholderProperty)
        {
            list.SearchPlaceholder = change.GetNewValue<string?>();
        }
        else if (change.Property == EmptyTextProperty)
        {
            list.EmptyText = change.GetNewValue<string?>();
        }
        else if (change.Property == SearchAutomationNameProperty)
        {
            list.SearchAutomationName = change.GetNewValue<string?>();
        }
        else if (change.Property == IsDropDownOpenProperty && !syncingOpenState)
        {
            var open = change.GetNewValue<bool>();
            if (open && HasItems())
            {
                if (ItemsSource is not null) RebuildRowsFromItemsSource();
                popupFrame.MinWidth = Math.Max(Bounds.Width, ShowSearch ? 250 : 120);
                list.ResetSearch();
                popup.IsOpen = true;
            }
            else
            {
                if (open) SetOpenState(false);
                popup.IsOpen = false;
            }
            UpdateChevron();
        }
        else if (change.Property == AutomationProperties.NameProperty)
        {
            AutomationProperties.SetName(triggerButton, change.GetNewValue<string?>() ?? "");
        }
    }

    bool HasItems() => ItemsSource is not null
        ? ItemsSource.Cast<object?>().Any()
        : Items is { Count: > 0 };

    void OnItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncSelectionFromIndexOrItem();
        RebuildRowsFromItemsSource();
        UpdateTriggerDisplay();
    }

    void SyncSelectionFromIndexOrItem()
    {
        if (ItemsSource is null || syncingSelection) return;
        syncingSelection = true;
        try
        {
            if (SelectedItem is not null)
                SelectedIndex = IndexOfItem(SelectedItem);
            else if (SelectedIndex >= 0)
                SelectedItem = ItemAt(SelectedIndex);
        }
        finally
        {
            syncingSelection = false;
        }
    }

    int IndexOfItem(object? target)
    {
        if (ItemsSource is null || target is null) return -1;
        var idx = 0;
        foreach (var item in ItemsSource)
        {
            if (Equals(item, target)) return idx;
            idx++;
        }
        return -1;
    }

    object? ItemAt(int index)
    {
        if (ItemsSource is null || index < 0) return null;
        var idx = 0;
        foreach (var item in ItemsSource)
        {
            if (idx == index) return item;
            idx++;
        }
        return null;
    }

    void RebuildRowsFromItemsSource()
    {
        if (ItemsSource is null) return;
        var template = ItemTemplate;
        var selected = SelectedItem;
        var rows = new List<PickerRow>();
        foreach (var item in ItemsSource)
        {
            if (item is null) continue;
            var label = ExtractLabel(item, template);
            rows.Add(new PickerRow(
                Id: label,
                Label: label,
                IsSelected: Equals(item, selected),
                Value: item));
        }
        list.Items = rows;
    }

    static string ExtractLabel(object? item, IDataTemplate? template)
    {
        if (item is null) return "";
        if (template is not null && template.Match(item))
        {
            if (template.Build(item) is TextBlock tb)
            {
                tb.DataContext = item;
                return tb.Text ?? "";
            }
        }
        return item.ToString() ?? "";
    }

    void SetOpenState(bool value)
    {
        if (IsDropDownOpen == value) return;
        syncingOpenState = true;
        try { IsDropDownOpen = value; }
        finally { syncingOpenState = false; }
        UpdateChevron();
    }

    void UpdateChevron() => chevronIcon.Kind = IsDropDownOpen ? MaterialIconKind.MenuUp : MaterialIconKind.MenuDown;

    void UpdateTriggerDisplay()
    {
        var label = ItemsSource is not null
            ? ExtractLabel(SelectedItem, ItemTemplate)
            : Label;
        var isPlaceholder = string.IsNullOrWhiteSpace(label);
        if (isPlaceholder) label = PlaceholderText;
        displayLabel.Text = label ?? "";
        displayLabel.Classes.Set("placeholder", isPlaceholder);
        displayStarIcon.IsVisible = IsStarred;
    }

    void OnPopupOpened(object? sender, EventArgs e)
    {
        var triggerWidth = triggerButton.Bounds.Width;
        popupFrame.MinWidth = ShowSearch ? System.Math.Max(220, triggerWidth) : triggerWidth;
        SetOpenState(true);
        list.FocusSearch();
    }

    void OnPopupClosed(object? sender, EventArgs e)
    {
        SetOpenState(false);
        DropDownClosed?.Invoke(this, EventArgs.Empty);
    }

    void OnTriggerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Enter or Key.Space && !IsDropDownOpen && HasItems())
        {
            IsDropDownOpen = true;
            e.Handled = true;
        }
    }

    void CloseAndFocusTrigger()
    {
        triggerButton.Focus();
        IsDropDownOpen = false;
    }
}
