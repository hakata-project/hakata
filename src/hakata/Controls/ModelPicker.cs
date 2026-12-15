using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Material.Icons;

namespace Hakata.Controls;

/// <summary>
/// Searchable model/voice picker built on <see cref="AutoCompleteBox"/>: adds a clear button and a
/// dropdown chevron, virtualizes large catalogs, and shows the full item list when opened on demand
/// instead of filtering down to the already-selected id.
/// </summary>
public class ModelPicker : AutoCompleteBox
{
    public static readonly StyledProperty<bool> ShowClearButtonProperty =
        AvaloniaProperty.Register<ModelPicker, bool>(nameof(ShowClearButton), true);

    public static readonly StyledProperty<string> EmptyHintProperty =
        AvaloniaProperty.Register<ModelPicker, string>(
            nameof(EmptyHint),
            "No models loaded yet. Click Reload above or type a model ID.");

    const double MaxDropDownWidth = 560;

    readonly IconButton clearButton;
    readonly IconButton dropButton;
    INotifyCollectionChanged? watchedItems;
    string? lastDropTip;
    double? cachedDropWidth;

    protected override Type StyleKeyOverride => typeof(AutoCompleteBox);

    public bool ShowClearButton
    {
        get => GetValue(ShowClearButtonProperty);
        set => SetValue(ShowClearButtonProperty, value);
    }

    public string EmptyHint
    {
        get => GetValue(EmptyHintProperty);
        set => SetValue(EmptyHintProperty, value);
    }

    public ModelPicker()
    {
        Classes.Add("virtualized");
        MinimumPrefixLength = 0;
        MaxDropDownHeight = 300;
        ItemFilter = FuzzyMatch.Predicate;

        clearButton = new IconButton
        {
            Classes = { "pickerAction" },
            Focusable = false,
            Icon = MaterialIconKind.Close,
            IconSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(clearButton, "Clear (use default)");
        AutomationProperties.SetName(clearButton, "Clear");
        clearButton.Click += OnClearClick;

        dropButton = new IconButton
        {
            Classes = { "pickerAction" },
            Focusable = false,
            Icon = MaterialIconKind.MenuDown,
            IconSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(dropButton, "Browse models");
        dropButton.Click += OnDropClick;

        InnerRightContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
            Children = { clearButton, dropButton },
        };

        DropDownOpening += OnDropDownOpening;
        DropDownOpened += OnDropDownOpened;
        UpdateButtons();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (watchedItems is not null)
        {
            watchedItems.CollectionChanged -= OnItemsChanged;
            watchedItems.CollectionChanged += OnItemsChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (watchedItems is not null) watchedItems.CollectionChanged -= OnItemsChanged;
            watchedItems = change.NewValue as INotifyCollectionChanged;
            if (watchedItems is not null) watchedItems.CollectionChanged += OnItemsChanged;
            cachedDropWidth = null;
        }
        if (change.Property == FontSizeProperty ||
            change.Property == FontFamilyProperty ||
            change.Property == FontWeightProperty)
        {
            cachedDropWidth = null;
        }
        if (change.Property == TextProperty ||
            change.Property == ShowClearButtonProperty ||
            change.Property == ItemsSourceProperty ||
            change.Property == IsEnabledProperty ||
            change.Property == IsDropDownOpenProperty)
        {
            UpdateButtons();
        }
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        cachedDropWidth = null;
        UpdateButtons();
    }

    /// <summary>Opens the dropdown showing every available item without filtering by the current text.</summary>
    internal void OpenAll()
    {
        if (IsDropDownOpen || !HasItems()) return;
        FuzzyMatch.ShowAll = true;
        try
        {
            IsDropDownOpen = true;
        }
        finally
        {
            FuzzyMatch.ShowAll = false;
        }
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
        Focus();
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
            var flyout = new Flyout
            {
                Content = new TextBlock
                {
                    Text = EmptyHint,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 280,
                    FontSize = 12,
                },
            };
            flyout.ShowAt(dropButton);
            return;
        }
        if (this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } tb)
        {
            tb.Focus();
            tb.SelectAll();
        }
        else
        {
            Focus();
        }
        OpenAll();
    }

    void OnDropDownOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!HasItems())
        {
            e.Cancel = true;
            return;
        }
        SyncDropDownWidth();
    }

    void OnDropDownOpened(object? sender, EventArgs e) => SyncDropDownWidth();

    void SyncDropDownWidth()
    {
        var popup = this.GetVisualDescendants().OfType<Popup>().FirstOrDefault();
        var list = popup?.Child is null ? null : popup.Child.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
        if (list is null) return;
        var width = cachedDropWidth ??= MeasureLongestWidth();
        // Lock Width as well as MinWidth so realizing wider items while scrolling never resizes the popup.
        var min = Math.Min(Bounds.Width, MaxDropDownWidth);
        var clamped = Math.Clamp(width, min, MaxDropDownWidth);
        list.Width = clamped;
        list.MinWidth = clamped;
        list.MaxWidth = MaxDropDownWidth;
    }

    double MeasureLongestWidth()
    {
        if (ItemsSource is not IEnumerable items) return 0;
        const int maxCandidates = 16;
        var candidates = new List<(string Text, double Score)>(maxCandidates + 1);
        string? longestByChars = null;
        foreach (var item in items)
        {
            var text = item?.ToString();
            if (string.IsNullOrEmpty(text)) continue;
            if (longestByChars is null || text.Length > longestByChars.Length)
                longestByChars = text;
            var score = EstimateWidthScore(text);
            if (candidates.Count < maxCandidates || score > candidates[^1].Score)
            {
                InsertTopCandidate(candidates, text, score, maxCandidates);
            }
        }
        if (longestByChars is null) return 0;
        if (!candidates.Any(c => string.Equals(c.Text, longestByChars, StringComparison.Ordinal)))
            candidates.Add((longestByChars, 0));

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var brush = Foreground ?? Brushes.Black;
        double widest = 0;
        foreach (var (text, _) in candidates)
        {
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                FontSize,
                brush);
            if (formatted.Width > widest) widest = formatted.Width;
        }
        return Math.Ceiling(widest) + 52;
    }

    static void InsertTopCandidate(List<(string Text, double Score)> candidates, string text, double score, int limit)
    {
        var idx = candidates.FindIndex(c => score > c.Score);
        if (idx < 0) candidates.Add((text, score));
        else candidates.Insert(idx, (text, score));
        if (candidates.Count > limit) candidates.RemoveAt(limit);
    }

    static double EstimateWidthScore(string text)
    {
        double score = 0;
        foreach (var ch in text)
        {
            score += ch switch
            {
                'i' or 'l' or 'I' or '1' or '|' or '.' or ',' or ':' or ';' or '\'' or '-' or '/' => 0.55,
                'w' or 'm' or 'W' or 'M' or '@' or '%' or '#' => 1.45,
                >= 'A' and <= 'Z' => 1.2,
                _ => 1.0,
            };
        }
        return score;
    }

    void UpdateButtons()
    {
        clearButton.IsVisible = ShowClearButton && IsEnabled && !string.IsNullOrEmpty(Text);
        var hasItems = HasItems();
        if (!hasItems && IsDropDownOpen) IsDropDownOpen = false;
        dropButton.Opacity = hasItems ? 0.8 : 0.4;
        dropButton.Icon = IsDropDownOpen ? MaterialIconKind.MenuUp : MaterialIconKind.MenuDown;
        var tip = hasItems
            ? "Browse available models"
            : "No models loaded yet — click Reload or type a model ID";
        if (tip != lastDropTip)
        {
            lastDropTip = tip;
            ToolTip.SetTip(dropButton, tip);
        }
    }
}
