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
using Avalonia.Layout;
using Avalonia.Media;
using Hakata.Infrastructure;
using Hakata.Models;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Hakata.Controls;

/// <summary>
/// Generic picker: a trigger button showing the caller-computed label (plus optional star) that
/// opens a <see cref="PickerList"/> popup. Callers supply already-built <see cref="PickerRow"/>s
/// and react to <see cref="RowCommitted"/>; <see cref="RowActionCommand"/> receives a row's id.
/// </summary>
public class SearchablePicker : UserControl, IDropDownControl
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
    bool restoreTriggerFocusOnClose;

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
            MaxWidth = 420,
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
                SyncPopupWidth();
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
            if (item is LangItem lang)
            {
                rows.Add(new PickerRow(
                    Id: lang.Iso,
                    Label: label,
                    IsSelected: Equals(item, selected),
                    Value: item,
                    SearchAliases: string.Equals(lang.Name, label, StringComparison.OrdinalIgnoreCase) ? null : lang.Name));
            }
            else
            {
                rows.Add(new PickerRow(
                    Id: label,
                    Label: label,
                    IsSelected: Equals(item, selected),
                    Value: item));
            }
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
                if (!string.IsNullOrWhiteSpace(tb.Text))
                    return tb.Text;
            }
        }
        var text = item.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(text) && item is LangItem lang)
            return lang.Iso;
        return text;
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

    void SyncPopupWidth()
    {
        var triggerWidth = triggerButton.Bounds.Width > 0 ? triggerButton.Bounds.Width : Bounds.Width;
        popupFrame.MinWidth = ShowSearch ? Math.Max(220, triggerWidth) : triggerWidth;
        popupFrame.MaxWidth = Math.Max(420, triggerWidth);
    }

    void OnPopupOpened(object? sender, EventArgs e)
    {
        SyncPopupWidth();
        SetOpenState(true);
        list.FocusSearch();
    }

    void OnPopupClosed(object? sender, EventArgs e)
    {
        SetOpenState(false);
        if (restoreTriggerFocusOnClose)
        {
            restoreTriggerFocusOnClose = false;
            triggerButton.Focus();
        }
        DropDownClosed?.Invoke(this, EventArgs.Empty);
    }

    void OnTriggerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Enter or Key.Space &&
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0 &&
            !IsDropDownOpen && HasItems())
        {
            IsDropDownOpen = true;
            e.Handled = true;
        }
    }

    void CloseAndFocusTrigger()
    {
        restoreTriggerFocusOnClose = true;
        IsDropDownOpen = false;
        if (restoreTriggerFocusOnClose)
        {
            restoreTriggerFocusOnClose = false;
            triggerButton.Focus();
        }
    }
}
