using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Hakata.Infrastructure;
using Hakata.Models;
using Material.Icons;

namespace Hakata.Controls;

/// <summary>
/// Selector button with a searchable popup: clicking opens the full language list with a focused
/// search box at the top, favorite stars directly on each row, and Escape-to-cancel that leaves
/// the active language intact.
/// </summary>
public class LanguagePicker : UserControl, IDropDownControl
{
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

    readonly SearchablePicker picker;
    INotifyCollectionChanged? watchedItems;
    bool syncingOpenState;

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
        HorizontalContentAlignmentProperty.OverrideDefaultValue<LanguagePicker>(HorizontalAlignment.Stretch);
        VerticalContentAlignmentProperty.OverrideDefaultValue<LanguagePicker>(VerticalAlignment.Stretch);
        MinHeightProperty.OverrideDefaultValue<LanguagePicker>(32);
        FontSizeProperty.OverrideDefaultValue<LanguagePicker>(13);
        PaddingProperty.OverrideDefaultValue<LanguagePicker>(new Thickness(10, 4));
    }

    public LanguagePicker()
    {
        picker = new SearchablePicker
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            [!FontSizeProperty] = this.GetObservable(FontSizeProperty).ToBinding(),
            [!MinHeightProperty] = this.GetObservable(MinHeightProperty).ToBinding(),
            [!PaddingProperty] = this.GetObservable(PaddingProperty).ToBinding(),
            [!SearchablePicker.PlaceholderTextProperty] = this.GetObservable(PlaceholderTextProperty).ToBinding(),
            [!SearchablePicker.RowActionCommandProperty] = this.GetObservable(ToggleFavoriteCommandProperty).ToBinding(),
        };
        picker.RowCommitted += OnPickerRowCommitted;
        picker.DropDownClosed += OnPickerDropDownClosed;
        picker.PropertyChanged += OnInnerPickerPropertyChanged;

        Content = picker;
        SyncLocalizedLabels();
        UpdateTriggerDisplay();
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
        RebuildRows();
    }

    void SyncLocalizedLabels()
    {
        picker.SearchPlaceholder = Loc.T("Controls_LanguagePicker_SearchPlaceholder");
        picker.SearchAutomationName = Loc.T("Controls_LanguagePicker_SearchName");
        picker.EmptyText = Loc.T("Controls_LanguagePicker_NoMatches");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsCollectionChanged;
            watchedItems = change.NewValue as INotifyCollectionChanged;
            if (watchedItems is not null) watchedItems.CollectionChanged += OnItemsCollectionChanged;
            RebuildRows();
            UpdateTriggerDisplay();
        }
        else if (change.Property == SelectedItemProperty ||
                 change.Property == FallbackTextProperty ||
                 change.Property == PlaceholderTextProperty)
        {
            if (change.Property == SelectedItemProperty)
                RebuildRows();
            UpdateTriggerDisplay();
        }
        else if (change.Property == IsDropDownOpenProperty && !syncingOpenState)
        {
            syncingOpenState = true;
            try
            {
                picker.IsDropDownOpen = change.GetNewValue<bool>();
            }
            finally
            {
                syncingOpenState = false;
            }
            if (IsDropDownOpen != picker.IsDropDownOpen)
                SetOpenState(picker.IsDropDownOpen);
        }
        else if (change.Property == AutomationProperties.NameProperty)
        {
            AutomationProperties.SetName(picker, change.GetNewValue<string?>() ?? "");
        }
    }

    void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildRows();
        UpdateTriggerDisplay();
    }

    void OnInnerPickerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == SearchablePicker.IsDropDownOpenProperty && !syncingOpenState)
            SetOpenState(e.GetNewValue<bool>());
    }

    void OnPickerRowCommitted(object? sender, PickerRow row)
    {
        if (row.Value is LangItem item)
            SelectedItem = item;
    }

    void OnPickerDropDownClosed(object? sender, EventArgs e) =>
        DropDownClosed?.Invoke(this, EventArgs.Empty);

    void SetOpenState(bool value)
    {
        if (IsDropDownOpen == value) return;
        syncingOpenState = true;
        try { IsDropDownOpen = value; }
        finally { syncingOpenState = false; }
    }

    void UpdateTriggerDisplay()
    {
        var label = SelectedItem?.DisplayName;
        if (string.IsNullOrWhiteSpace(label)) label = FallbackText;
        picker.Label = label;

        var isFav = SelectedItem?.IsFavorite == true;
        if (!isFav && SelectedItem is null && !string.IsNullOrWhiteSpace(FallbackText) && ItemsSource is { } items)
        {
            var match = items.FirstOrDefault(l =>
                string.Equals(l.DisplayName, FallbackText, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Name, FallbackText, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Iso, FallbackText, StringComparison.OrdinalIgnoreCase));
            isFav = match?.IsFavorite == true;
        }
        picker.IsStarred = isFav;
    }

    void RebuildRows()
    {
        var source = ItemsSource;
        if (source is null || source.Count == 0)
        {
            picker.Items = null;
            return;
        }

        var selectedIso = SelectedItem?.Iso;
        var rows = new List<PickerRow>(source.Count);
        foreach (var item in source)
        {
            var isSelected = selectedIso is not null &&
                             string.Equals(item.Iso, selectedIso, StringComparison.OrdinalIgnoreCase);
            var displayName = item.DisplayName;
            var isKnown = Languages.IsKnown(item.Iso);
            rows.Add(new PickerRow(
                Id: item.Iso,
                Label: displayName,
                IsSelected: isSelected,
                IsStarred: item.IsFavorite,
                HasRowAction: isKnown,
                RowActionIcon: item.IsFavorite ? MaterialIconKind.Star : MaterialIconKind.StarOutline,
                RowActionTip: item.IsFavorite
                    ? Loc.T("Controls_LanguagePicker_RemoveFavoriteTip")
                    : Loc.T("Controls_LanguagePicker_AddFavoriteTip"),
                RowActionName: item.IsFavorite
                    ? Loc.T("Controls_LanguagePicker_RemoveFavoriteName", displayName)
                    : Loc.T("Controls_LanguagePicker_AddFavoriteName", displayName),
                Value: item,
                SearchAliases: string.Equals(item.Name, displayName, StringComparison.Ordinal) ? null : item.Name));
        }
        picker.Items = rows;
    }
}
