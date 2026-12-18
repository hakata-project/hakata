using System;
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
using Hakata.Models;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Hakata.Controls;

/// <summary>
/// Selector button with a searchable popup: clicking opens the full language list with a focused
/// search box at the top, favorite stars directly on each row, and Escape-to-cancel that leaves
/// the active language intact.
/// </summary>
public class LanguagePicker : UserControl
{
    sealed record LangRow(LangItem Item, bool IsSelected, bool CanFavorite);

    public static readonly StyledProperty<IReadOnlyList<LangItem>?> ItemsSourceProperty =
        AvaloniaProperty.Register<LanguagePicker, IReadOnlyList<LangItem>?>(nameof(ItemsSource));

    public static readonly StyledProperty<LangItem?> SelectedItemProperty =
        AvaloniaProperty.Register<LanguagePicker, LangItem?>(
            nameof(SelectedItem),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> FallbackTextProperty =
        AvaloniaProperty.Register<LanguagePicker, string?>(nameof(FallbackText));

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<LanguagePicker, string?>(nameof(PlaceholderText));

    public static readonly StyledProperty<ICommand?> ToggleFavoriteCommandProperty =
        AvaloniaProperty.Register<LanguagePicker, ICommand?>(nameof(ToggleFavoriteCommand));

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<LanguagePicker, bool>(
            nameof(IsDropDownOpen),
            defaultBindingMode: BindingMode.TwoWay);

    readonly Button triggerButton;
    readonly TextBlock displayLabel;
    readonly MaterialIcon displayStarIcon;
    readonly MaterialIcon chevronIcon;
    readonly Popup popup;
    readonly Border popupFrame;
    readonly TextBox searchBox;
    readonly IconButton clearSearchButton;
    readonly ListBox listBox;
    readonly TextBlock emptyLabel;
    INotifyCollectionChanged? watchedItems;
    bool syncingOpenState;
    string lastQuery = "";

    public event EventHandler? DropDownClosed;

    public IReadOnlyList<LangItem>? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public LangItem? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public string? FallbackText
    {
        get => GetValue(FallbackTextProperty);
        set => SetValue(FallbackTextProperty, value);
    }

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public ICommand? ToggleFavoriteCommand
    {
        get => GetValue(ToggleFavoriteCommandProperty);
        set => SetValue(ToggleFavoriteCommandProperty, value);
    }

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    static LanguagePicker()
    {
        VerticalAlignmentProperty.OverrideDefaultValue<LanguagePicker>(VerticalAlignment.Center);
        MinHeightProperty.OverrideDefaultValue<LanguagePicker>(32);
        FontSizeProperty.OverrideDefaultValue<LanguagePicker>(13);
        PaddingProperty.OverrideDefaultValue<LanguagePicker>(new Thickness(10, 4));
    }

    public LanguagePicker()
    {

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

        var searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Magnify,
            IconSize = 14,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            [!MaterialIcon.ForegroundProperty] = this.GetResourceObservable("TextMuted").ToBinding(),
        };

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
            ItemTemplate = new FuncDataTemplate<LangRow>((row, _) => BuildRow(row)),
        };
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

        var popupBody = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 6,
        };
        Grid.SetRow(searchBox, 0);
        Grid.SetRow(listHost, 1);
        popupBody.Children.Add(searchBox);
        popupBody.Children.Add(listHost);

        popupFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            MinWidth = 250,
            MaxWidth = 360,
            Child = popupBody,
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

        SyncLocalizedLabels();
        UpdateTriggerDisplay();
    }

    Control BuildRow(LangRow? row)
    {
        var item = row?.Item;
        var nameBlock = new TextBlock
        {
            Text = item?.DisplayName ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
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

        var starBtn = new IconButton
        {
            Icon = item?.IsFavorite == true ? MaterialIconKind.Star : MaterialIconKind.StarOutline,
            IconSize = 14,
            Padding = new Thickness(4, 0),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            IsVisible = row?.CanFavorite == true,
        };
        starBtn.Classes.Add("quiet");
        starBtn.Classes.Add(item?.IsFavorite == true ? "starred" : "rowAction");
        ToolTip.SetTip(starBtn, item?.IsFavorite == true
            ? Loc.T("Controls_LanguagePicker_RemoveFavoriteTip")
            : Loc.T("Controls_LanguagePicker_AddFavoriteTip"));
        AutomationProperties.SetName(starBtn, item?.IsFavorite == true
            ? Loc.T("Controls_LanguagePicker_RemoveFavoriteName", item.DisplayName)
            : Loc.T("Controls_LanguagePicker_AddFavoriteName", item?.DisplayName ?? ""));
        if (item is not null)
        {
            var iso = item.Iso;
            starBtn.Click += (_, e) =>
            {
                e.Handled = true;
                ToggleFavoriteCommand?.Execute(iso);
            };
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
        };
        Grid.SetColumn(nameBlock, 0);
        Grid.SetColumn(checkIcon, 1);
        Grid.SetColumn(starBtn, 2);
        grid.Children.Add(nameBlock);
        grid.Children.Add(checkIcon);
        grid.Children.Add(starBtn);
        return grid;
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
        OnLanguageChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsCollectionChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnLanguageChanged()
    {
        SyncLocalizedLabels();
        UpdateTriggerDisplay();
        if (IsDropDownOpen) RefreshFilteredRows();
    }

    void SyncLocalizedLabels()
    {
        ToolTip.SetTip(clearSearchButton, Loc.T("Controls_Picker_ClearSearchTip"));
        AutomationProperties.SetName(clearSearchButton, Loc.T("Controls_Picker_ClearSearchName"));
        searchBox.PlaceholderText = Loc.T("Controls_LanguagePicker_SearchPlaceholder");
        AutomationProperties.SetName(searchBox, Loc.T("Controls_LanguagePicker_SearchName"));
        emptyLabel.Text = Loc.T("Controls_LanguagePicker_NoMatches");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsCollectionChanged;
            watchedItems = change.NewValue as INotifyCollectionChanged;
            if (watchedItems is not null) watchedItems.CollectionChanged += OnItemsCollectionChanged;
            UpdateTriggerDisplay();
            if (IsDropDownOpen) RefreshFilteredRows();
        }
        else if (change.Property == SelectedItemProperty ||
                 change.Property == FallbackTextProperty ||
                 change.Property == PlaceholderTextProperty)
        {
            UpdateTriggerDisplay();
            if (IsDropDownOpen) RefreshFilteredRows();
        }
        else if (change.Property == IsDropDownOpenProperty && !syncingOpenState)
        {
            var open = change.GetNewValue<bool>();
            if (open && HasItems())
            {
                popupFrame.MinWidth = Math.Max(Bounds.Width, 250);
                RefreshFilteredRows(resetSearch: true);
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

    void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateTriggerDisplay();
        if (IsDropDownOpen) RefreshFilteredRows();
    }

    bool HasItems() => ItemsSource is { Count: > 0 };

    void SetOpenState(bool value)
    {
        if (IsDropDownOpen == value) return;
        syncingOpenState = true;
        try { IsDropDownOpen = value; }
        finally { syncingOpenState = false; }
        UpdateChevron();
    }

    void UpdateChevron()
    {
        chevronIcon.Kind = IsDropDownOpen ? MaterialIconKind.MenuUp : MaterialIconKind.MenuDown;
    }

    void UpdateTriggerDisplay()
    {
        var label = SelectedItem?.DisplayName;
        if (string.IsNullOrWhiteSpace(label)) label = FallbackText;
        var isPlaceholder = string.IsNullOrWhiteSpace(label);
        if (isPlaceholder) label = PlaceholderText ?? "";
        displayLabel.Text = label!;
        displayLabel.Classes.Set("placeholder", isPlaceholder);

        var isFav = SelectedItem?.IsFavorite == true;
        if (!isFav && SelectedItem is null && !string.IsNullOrWhiteSpace(FallbackText) && ItemsSource is { } items)
        {
            var match = items.FirstOrDefault(l =>
                string.Equals(l.DisplayName, FallbackText, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Name, FallbackText, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Iso, FallbackText, StringComparison.OrdinalIgnoreCase));
            isFav = match?.IsFavorite == true;
        }
        displayStarIcon.IsVisible = isFav;
    }

    void OnPopupOpened(object? sender, EventArgs e)
    {
        SetOpenState(true);
        SelectAndScrollSelectedRow();
        searchBox.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsDropDownOpen) return;
            if (string.IsNullOrEmpty(searchBox.Text))
                SelectAndScrollSelectedRow();
            searchBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    void SelectAndScrollSelectedRow()
    {
        if (listBox.ItemsSource is not IReadOnlyList<LangRow> rows || rows.Count == 0) return;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelected)
            {
                listBox.SelectedIndex = i;
                listBox.ScrollIntoView(rows[i]);
                return;
            }
        }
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

    void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        searchBox.Text = "";
        searchBox.Focus();
    }

    void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        clearSearchButton.IsVisible = !string.IsNullOrEmpty(searchBox.Text);
        if (IsDropDownOpen) RefreshFilteredRows();
    }

    void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Tab)
        {
            CloseAndFocusTrigger();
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
        if (IsFavoriteShortcut(e))
        {
            if (ToggleHighlightedFavorite())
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
            CloseAndFocusTrigger();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (listBox.SelectedItem is LangRow row)
                CommitSelection(row.Item);
            e.Handled = true;
        }
        else if (IsFavoriteShortcut(e) && ToggleHighlightedFavorite())
        {
            e.Handled = true;
        }
    }

    static bool IsFavoriteShortcut(KeyEventArgs e) =>
        (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) ||
        (e.Key == Key.D && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
        e.Key == Key.F2;

    static bool IsClearSearchShortcut(KeyEventArgs e) =>
        (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
        (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Alt));

    bool ToggleHighlightedFavorite()
    {
        var target = listBox.SelectedItem as LangRow
            ?? (listBox.ItemsSource is IReadOnlyList<LangRow> rows && rows.Count > 0 ? rows[0] : null);
        if (target is not { CanFavorite: true }) return false;
        ToggleFavoriteCommand?.Execute(target.Item.Iso);
        return true;
    }

    void OnListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (e.Source is not Visual v) return;
        if (v.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (v.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;
        if (v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is LangRow row)
        {
            CommitSelection(row.Item);
            e.Handled = true;
        }
    }

    void MoveHighlight(int delta)
    {
        if (listBox.ItemsSource is not IReadOnlyList<LangRow> rows || rows.Count == 0) return;
        var next = listBox.SelectedIndex < 0
            ? (delta > 0 ? 0 : rows.Count - 1)
            : Math.Clamp(listBox.SelectedIndex + delta, 0, rows.Count - 1);
        listBox.SelectedIndex = next;
        listBox.ScrollIntoView(rows[next]);
    }

    bool CommitHighlightedOrFirst()
    {
        if (listBox.SelectedItem is LangRow selected)
        {
            CommitSelection(selected.Item);
            return true;
        }
        if (listBox.ItemsSource is IReadOnlyList<LangRow> rows && rows.Count > 0)
        {
            CommitSelection(rows[0].Item);
            return true;
        }
        return false;
    }

    void CommitSelection(LangItem item)
    {
        SelectedItem = item;
        CloseAndFocusTrigger();
    }

    void CloseAndFocusTrigger()
    {
        triggerButton.Focus();
        IsDropDownOpen = false;
    }

    void RefreshFilteredRows(bool resetSearch = false)
    {
        if (resetSearch)
        {
            searchBox.Text = "";
            clearSearchButton.IsVisible = false;
        }

        var query = searchBox.Text?.Trim() ?? "";
        var sameQuery = !resetSearch && string.Equals(query, lastQuery, StringComparison.Ordinal);
        var prevIso = sameQuery ? (listBox.SelectedItem as LangRow)?.Item.Iso : null;
        lastQuery = query;

        var source = ItemsSource ?? [];
        var selectedIso = SelectedItem?.Iso;
        List<LangRow>? exactIso = null;
        var rows = new List<LangRow>(query.Length == 0 ? source.Count : 32);

        foreach (var item in source)
        {
            if (query.Length > 0 && !MatchesQuery(query, item)) continue;
            var isSelected = selectedIso is not null &&
                             string.Equals(item.Iso, selectedIso, StringComparison.OrdinalIgnoreCase);
            var row = new LangRow(item, isSelected, Languages.IsKnown(item.Iso));
            if (query.Length > 0 && string.Equals(item.Iso, query, StringComparison.OrdinalIgnoreCase))
                (exactIso ??= []).Add(row);
            else
                rows.Add(row);
        }

        if (exactIso is { Count: > 0 })
            rows.InsertRange(0, exactIso);

        listBox.ItemsSource = rows;
        listBox.Padding = rows.Count <= 8 ? new Thickness(0) : new Thickness(0, 0, 10, 0);
        emptyLabel.IsVisible = rows.Count == 0;

        if (prevIso is not null)
        {
            var idx = rows.FindIndex(r => string.Equals(r.Item.Iso, prevIso, StringComparison.OrdinalIgnoreCase));
            listBox.SelectedIndex = idx >= 0 ? idx : (query.Length > 0 && rows.Count > 0 ? 0 : -1);
            if (idx >= 0) listBox.ScrollIntoView(rows[idx]);
        }
        else if (query.Length > 0 && rows.Count > 0)
            listBox.SelectedIndex = 0;
        else
            listBox.SelectedIndex = -1;
    }

    static bool MatchesQuery(string query, LangItem item) =>
        FuzzyMatch.Matches(query, item.DisplayName) ||
        FuzzyMatch.Matches(query, item.Name) ||
        string.Equals(item.Iso, query, StringComparison.OrdinalIgnoreCase);
}
