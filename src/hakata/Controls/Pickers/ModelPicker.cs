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
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Material.Icons;

namespace Hakata.Controls;

/// <summary>
/// Editable model/voice picker: a text field for custom IDs paired with a <see cref="PickerList"/>
/// searchable popup, clear button, and dropdown chevron.
/// </summary>
public class ModelPicker : UserControl, IDropDownControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ModelPicker, string?>(
            nameof(Text),
            "",
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<ModelPicker, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<ModelPicker, string?>(nameof(PlaceholderText));

    public static readonly StyledProperty<bool> ShowClearButtonProperty =
        AvaloniaProperty.Register<ModelPicker, bool>(nameof(ShowClearButton), true);

    public static readonly StyledProperty<string?> EmptyHintProperty =
        AvaloniaProperty.Register<ModelPicker, string?>(nameof(EmptyHint));

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<ModelPicker, bool>(
            nameof(IsDropDownOpen),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<string>?> FavoriteModelsProperty =
        AvaloniaProperty.Register<ModelPicker, IReadOnlyList<string>?>(nameof(FavoriteModels));

    public static readonly StyledProperty<ICommand?> ToggleFavoriteCommandProperty =
        AvaloniaProperty.Register<ModelPicker, ICommand?>(nameof(ToggleFavoriteCommand));

    const double MaxDropDownWidth = 560;

    readonly TextBox inputBox;
    readonly IconButton clearButton;
    readonly IconButton dropButton;
    readonly Popup popup;
    readonly Border popupFrame;
    readonly PickerList list;
    INotifyCollectionChanged? watchedItems;
    string? lastDropTip;
    double? cachedDropWidth;
    bool syncingOpenState;
    bool syncingText;

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public bool ShowClearButton
    {
        get => GetValue(ShowClearButtonProperty);
        set => SetValue(ShowClearButtonProperty, value);
    }

    public string? EmptyHint
    {
        get => GetValue(EmptyHintProperty);
        set => SetValue(EmptyHintProperty, value);
    }

    string EffectiveEmptyHint => EmptyHint ?? Loc.T("Controls_ModelPicker_EmptyHint");

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    public IReadOnlyList<string>? FavoriteModels
    {
        get => GetValue(FavoriteModelsProperty);
        set => SetValue(FavoriteModelsProperty, value);
    }

    public ICommand? ToggleFavoriteCommand
    {
        get => GetValue(ToggleFavoriteCommandProperty);
        set => SetValue(ToggleFavoriteCommandProperty, value);
    }

    public ModelPicker()
    {
        VerticalAlignment = VerticalAlignment.Center;

        clearButton = new IconButton
        {
            Classes = { "pickerAction" },
            Icon = MaterialIconKind.Close,
            IconSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        clearButton.Click += OnClearClick;

        dropButton = new IconButton
        {
            Classes = { "pickerAction" },
            Icon = MaterialIconKind.MenuDown,
            IconSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dropButton.Click += OnDropClick;

        inputBox = new TextBox
        {
            InnerRightContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
                Children = { clearButton, dropButton },
            },
        };
        inputBox.TextChanged += OnInputTextChanged;
        inputBox.KeyDown += OnInputKeyDown;

        list = new PickerList();
        list.RowCommitted += (_, row) =>
        {
            Text = row.Id;
            CloseAndFocusInput();
        };
        list.RowActionInvoked += (_, row) => ToggleFavoriteCommand?.Execute(row.Id);
        list.CancelRequested += (_, _) => CloseAndFocusInput();

        popupFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            MinWidth = 250,
            MaxWidth = MaxDropDownWidth,
            Child = list,
            [!Border.BackgroundProperty] = this.GetResourceObservable("PageBg").ToBinding(),
            [!Border.BorderBrushProperty] = this.GetResourceObservable("Line").ToBinding(),
        };

        popup = new Popup
        {
            PlacementTarget = inputBox,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Child = popupFrame,
        };
        popup.Opened += OnPopupOpened;
        popup.Closed += OnPopupClosed;

        var root = new Panel();
        root.Children.Add(inputBox);
        root.Children.Add(popup);
        Content = root;

        SyncLocalizedLabels();
        UpdateButtons();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        if (watchedItems is not null)
        {
            watchedItems.CollectionChanged -= OnItemsChanged;
            watchedItems.CollectionChanged += OnItemsChanged;
        }
        cachedDropWidth = null;
        OnLanguageChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnLanguageChanged()
    {
        SyncLocalizedLabels();
        UpdateButtons();
        if (IsDropDownOpen) SyncPopupItems();
    }

    void SyncLocalizedLabels()
    {
        ToolTip.SetTip(clearButton, Loc.T("Controls_ModelPicker_ClearTip"));
        AutomationProperties.SetName(clearButton, Loc.T("Controls_ModelPicker_ClearName"));
        AutomationProperties.SetName(dropButton, Loc.T("Controls_ModelPicker_BrowseName"));
        list.SearchAutomationName = Loc.T("Controls_ModelPicker_SearchName");
        list.RefreshLocalizedLabels();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            if (!syncingText)
            {
                syncingText = true;
                try
                {
                    inputBox.Text = change.GetNewValue<string?>() ?? "";
                }
                finally
                {
                    syncingText = false;
                }
            }
            UpdateButtons();
        }
        else if (change.Property == PlaceholderTextProperty)
        {
            inputBox.PlaceholderText = change.GetNewValue<string?>();
        }
        else if (change.Property == AutomationProperties.NameProperty)
        {
            AutomationProperties.SetName(inputBox, change.GetNewValue<string?>() ?? "");
        }
        else if (change.Property == ItemsSourceProperty)
        {
            if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsChanged;
            watchedItems = change.NewValue as INotifyCollectionChanged;
            if (watchedItems is not null) watchedItems.CollectionChanged += OnItemsChanged;
            cachedDropWidth = null;
            if (IsDropDownOpen) SyncPopupItems();
            UpdateButtons();
        }
        else if (change.Property == FontSizeProperty ||
                 change.Property == FontFamilyProperty ||
                 change.Property == FontWeightProperty)
        {
            cachedDropWidth = null;
        }
        else if (change.Property == ShowClearButtonProperty ||
                 change.Property == IsEnabledProperty ||
                 change.Property == EmptyHintProperty)
        {
            UpdateButtons();
        }
        else if (change.Property == FavoriteModelsProperty ||
                 change.Property == ToggleFavoriteCommandProperty)
        {
            if (IsDropDownOpen) SyncPopupItems();
        }
        else if (change.Property == IsDropDownOpenProperty)
        {
            if (!syncingOpenState)
            {
                var open = change.GetNewValue<bool>();
                if (open && !HasItems())
                {
                    SetDropDownOpenSilent(false);
                }
                else
                {
                    if (open) SyncPopupItems();
                    popup.IsOpen = open;
                }
            }
            UpdateButtons();
        }
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        cachedDropWidth = null;
        if (IsDropDownOpen) SyncPopupItems();
        UpdateButtons();
    }

    void OnInputTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (syncingText) return;
        syncingText = true;
        try
        {
            Text = inputBox.Text ?? "";
        }
        finally
        {
            syncingText = false;
        }
    }

    void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F4 || (e.Key == Key.Down && e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
        {
            if (HasItems()) OpenAll();
            else ShowEmptyHint();
            e.Handled = true;
        }
    }

    /// <summary>Opens the searchable popup showing every available item.</summary>
    internal void OpenAll()
    {
        if (IsDropDownOpen || !HasItems()) return;
        IsDropDownOpen = true;
    }

    bool HasItems() => ItemsSource switch
    {
        ICollection col => col.Count > 0,
        IEnumerable items => items.Cast<object?>().Any(),
        _ => false,
    };

    void OnClearClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        IsDropDownOpen = false;
        Text = "";
        inputBox.Focus();
    }

    void OnDropClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsDropDownOpen)
        {
            IsDropDownOpen = false;
            return;
        }
        if (!HasItems())
        {
            ShowEmptyHint();
            return;
        }
        OpenAll();
    }

    void ShowEmptyHint()
    {
        var hint = EffectiveEmptyHint;
        var hintBlock = new TextBlock
        {
            Text = hint,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280,
            FontSize = 12,
            Focusable = true,
        };
        AutomationProperties.SetName(hintBlock, hint);
        var flyout = new Flyout
        {
            Content = hintBlock,
        };
        FlyoutBase.SetAttachedFlyout(dropButton, flyout);
        flyout.Opened += (_, _) => hintBlock.Focus();
        flyout.ShowAt(dropButton);
    }

    void OnPopupOpened(object? sender, EventArgs e)
    {
        SetDropDownOpenSilent(true);
        SyncDropDownWidth();
        list.ResetSearch();
        list.FocusSearch();
    }

    void OnPopupClosed(object? sender, EventArgs e) => SetDropDownOpenSilent(false);

    void CloseAndFocusInput()
    {
        IsDropDownOpen = false;
        Dispatcher.UIThread.Post(() =>
        {
            inputBox.Focus();
            inputBox.CaretIndex = inputBox.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    void SetDropDownOpenSilent(bool open)
    {
        if (IsDropDownOpen == open) return;
        syncingOpenState = true;
        try
        {
            IsDropDownOpen = open;
        }
        finally
        {
            syncingOpenState = false;
        }
        UpdateButtons();
    }

    void SyncPopupItems()
    {
        var current = Text?.Trim() ?? "";
        var favs = FavoriteModels is { Count: > 0 } favList
            ? new HashSet<string>(favList, StringComparer.OrdinalIgnoreCase)
            : null;
        var canStar = ToggleFavoriteCommand is not null;

        var favRows = new List<PickerRow>();
        var otherRows = new List<PickerRow>();
        if (ItemsSource is IEnumerable items)
        {
            foreach (var item in items)
            {
                var id = item?.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                var isFav = favs?.Contains(id) == true;
                var row = new PickerRow(
                    Id: id,
                    Label: id,
                    IsSelected: string.Equals(id, current, StringComparison.OrdinalIgnoreCase),
                    IsStarred: isFav,
                    HasRowAction: canStar,
                    RowActionIcon: isFav ? MaterialIconKind.Star : MaterialIconKind.StarOutline,
                    RowActionTip: isFav ? Loc.T("Controls_ModelPicker_RemoveFavoriteTip") : Loc.T("Controls_ModelPicker_AddFavoriteTip"),
                    RowActionName: isFav ? Loc.T("Controls_ModelPicker_UnstarName", id) : Loc.T("Controls_ModelPicker_StarName", id));
                if (isFav) favRows.Add(row);
                else otherRows.Add(row);
            }
        }
        favRows.AddRange(otherRows);
        list.Items = favRows;
        SyncDropDownWidth();
    }

    void SyncDropDownWidth()
    {
        // Account for popupFrame's 1px border + 6px padding on each side so PickerList never clips on the right.
        const double FrameChromeWidth = 14;
        var maxInner = MaxDropDownWidth - FrameChromeWidth;
        var width = cachedDropWidth ??= PickerWidthMeasurer.MeasureLongestWidth(
            ItemsSource,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            Foreground);
        var min = Math.Max(250, Math.Min(Bounds.Width - FrameChromeWidth, maxInner));
        var clamped = Math.Clamp(width, min, maxInner);
        list.Width = clamped;
        list.MinWidth = clamped;
        list.MaxWidth = maxInner;
    }

    void UpdateButtons()
    {
        clearButton.IsVisible = ShowClearButton && IsEnabled && !string.IsNullOrEmpty(Text);
        var hasItems = HasItems();
        if (!hasItems && IsDropDownOpen) IsDropDownOpen = false;
        dropButton.Opacity = IsEnabled && hasItems ? 0.8 : 0.4;
        AutomationProperties.SetHelpText(dropButton, hasItems ? null : EffectiveEmptyHint);
        dropButton.Icon = IsDropDownOpen ? MaterialIconKind.MenuUp : MaterialIconKind.MenuDown;
        var tip = hasItems
            ? Loc.T("Controls_ModelPicker_BrowseTip")
            : Loc.T("Controls_ModelPicker_NoModelsTip");
        if (tip != lastDropTip)
        {
            lastDropTip = tip;
            ToolTip.SetTip(dropButton, tip);
        }
    }
}
