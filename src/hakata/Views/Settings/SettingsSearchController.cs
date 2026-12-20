using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

/// <summary>
/// Owns the settings rail search template parts, query filtering, keyboard navigation,
/// ancestor disclosure expansion, and temporary match highlight.
/// </summary>
internal sealed class SettingsSearchController : IDisposable
{
    readonly TabControl tabs;
    TextBox? searchBox;
    IconButton? clearSearchButton;
    ItemsPresenter? navItemsPresenter;
    ListBox? searchResultsList;
    TextBlock? noResultsLabel;
    List<SettingsSearchEntry>? searchIndex;
    Control? highlightedTarget;
    DispatcherTimer? highlightTimer;
    bool disposed;

    public SettingsSearchController(TabControl tabs)
    {
        this.tabs = tabs;
        tabs.TemplateApplied += OnTabsTemplateApplied;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public void Focus()
    {
        if (disposed) return;
        if (searchBox is null) tabs.ApplyTemplate();
        if (searchBox is null) return;
        searchBox.Focus();
        searchBox.SelectAll();
    }

    public bool ClearIfActive()
    {
        if (searchBox is not { Text.Length: > 0 })
            return false;
        searchBox.Text = string.Empty;
        return true;
    }

    public bool HandleNavigationKeyDown(KeyEventArgs e)
    {
        if (searchBox?.IsKeyboardFocusWithin != true && searchResultsList?.IsKeyboardFocusWithin != true)
            return false;

        if (e.Key == Key.Down && searchResultsList is { IsVisible: true, ItemCount: > 0 })
        {
            e.Handled = true;
            searchResultsList.SelectedIndex = Math.Min(searchResultsList.SelectedIndex + 1, searchResultsList.ItemCount - 1);
            if (searchResultsList.SelectedItem is { } downItem)
                searchResultsList.ScrollIntoView(downItem);
            return true;
        }

        if (e.Key == Key.Up && searchResultsList is { IsVisible: true, ItemCount: > 0 })
        {
            e.Handled = true;
            searchResultsList.SelectedIndex = Math.Max(searchResultsList.SelectedIndex - 1, 0);
            if (searchResultsList.SelectedItem is { } upItem)
                searchResultsList.ScrollIntoView(upItem);
            return true;
        }

        if (e.Key == Key.Enter && (searchResultsList is { IsVisible: true } || noResultsLabel is { IsVisible: true }))
        {
            e.Handled = true;
            if (searchResultsList is { IsVisible: true })
            {
                var match = searchResultsList.SelectedItem as SettingsSearchEntry
                            ?? (searchResultsList.ItemCount > 0 ? searchResultsList.Items[0] as SettingsSearchEntry : null);
                if (match is not null)
                    JumpTo(match);
            }
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        tabs.TemplateApplied -= OnTabsTemplateApplied;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        DetachTemplateParts();
        ClearHighlight();
    }

    void OnTabsTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        DetachTemplateParts();

        searchBox = e.NameScope.Find<TextBox>("PART_SearchBox");
        clearSearchButton = e.NameScope.Find<IconButton>("PART_ClearSearch");
        navItemsPresenter = e.NameScope.Find<ItemsPresenter>("PART_ItemsPresenter");
        searchResultsList = e.NameScope.Find<ListBox>("PART_SearchResults");
        noResultsLabel = e.NameScope.Find<TextBlock>("PART_NoResults");

        if (searchBox is not null) searchBox.TextChanged += OnSearchTextChanged;
        if (clearSearchButton is not null) clearSearchButton.Click += OnClearSearchClick;
        if (searchResultsList is not null) searchResultsList.Tapped += OnSearchResultTapped;

        UpdateSearchResults();
    }

    void DetachTemplateParts()
    {
        if (searchBox is not null) searchBox.TextChanged -= OnSearchTextChanged;
        if (clearSearchButton is not null) clearSearchButton.Click -= OnClearSearchClick;
        if (searchResultsList is not null) searchResultsList.Tapped -= OnSearchResultTapped;
    }

    void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ClearIfActive();
        searchBox?.Focus();
    }

    void OnLanguageChanged()
    {
        searchIndex = null;
        if (!string.IsNullOrWhiteSpace(searchBox?.Text))
            UpdateSearchResults();
    }

    void OnSearchTextChanged(object? sender, TextChangedEventArgs e) => UpdateSearchResults();

    void OnSearchResultTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v &&
            v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is SettingsSearchEntry entry)
            JumpTo(entry);
    }

    void UpdateSearchResults()
    {
        if (searchBox is null || navItemsPresenter is null || searchResultsList is null || noResultsLabel is null)
            return;

        var query = searchBox.Text;
        if (clearSearchButton is not null)
            clearSearchButton.IsVisible = !string.IsNullOrEmpty(query);

        if (string.IsNullOrWhiteSpace(query))
        {
            navItemsPresenter.IsVisible = true;
            searchResultsList.IsVisible = false;
            noResultsLabel.IsVisible = false;
            searchResultsList.ItemsSource = null;
            return;
        }

        searchIndex ??= SettingsSearchIndex.Build(tabs);
        var matches = SettingsSearchIndex.Search(searchIndex, query);
        navItemsPresenter.IsVisible = false;
        searchResultsList.ItemsSource = matches;
        searchResultsList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        searchResultsList.IsVisible = matches.Count > 0;
        noResultsLabel.IsVisible = matches.Count == 0;
    }

    void JumpTo(SettingsSearchEntry entry)
    {
        tabs.SelectedIndex = entry.TabIndex;
        ExpandCollapsedAncestors(entry.Target);
        if (entry.Target.Name == "ProviderList" &&
            tabs.DataContext is SettingsViewModel vm &&
            vm.Providers.Rows.Count > 0 &&
            vm.Providers.Rows.All(r => !r.IsExpanded))
        {
            vm.Providers.Rows[0].IsExpanded = true;
        }
        ClearHighlight();

        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            var target = ResolveVisibleHighlightTarget(entry.Target);
            target.BringIntoView();
            ApplyHighlight(target);
            FocusFirstControl(target);
        }, DispatcherPriority.Loaded);
    }

    static void FocusFirstControl(Control target)
    {
        if (IsInteractiveFocusTarget(target))
        {
            target.Focus();
            return;
        }
        foreach (var child in target.GetVisualDescendants().OfType<Control>())
        {
            if (IsInteractiveFocusTarget(child))
            {
                child.Focus();
                return;
            }
        }
    }

    static bool IsInteractiveFocusTarget(Control c) =>
        c.IsEffectivelyVisible && c.IsEffectivelyEnabled && c.Focusable &&
        c is not HelpDot &&
        c is TextBox or ToggleSwitch or SearchablePicker or ComboBox or NumericUpDown or Button;

    static Control ResolveVisibleHighlightTarget(Control target)
    {
        if (target.IsEffectivelyVisible)
            return target;
        for (Control? cur = target.Parent as Control; cur is not null; cur = cur.Parent as Control)
        {
            if (cur is SettingsSection && cur.IsEffectivelyVisible)
                return cur;
        }
        for (Control? cur = target.Parent as Control; cur is not null; cur = cur.Parent as Control)
        {
            if (cur.IsEffectivelyVisible)
                return cur;
        }
        return target;
    }

    static void ExpandCollapsedAncestors(Control target)
    {
        for (Control? cur = target; cur is not null; cur = cur.Parent as Control)
        {
            if (cur.IsVisible || cur.Parent is not Panel parentPanel) continue;
            foreach (var sibling in parentPanel.Children)
            {
                if (ReferenceEquals(sibling, cur)) continue;
                if (sibling is DisclosureToggle { IsChecked: false } directToggle)
                    directToggle.IsChecked = true;
                foreach (var descendant in sibling.GetLogicalDescendants())
                {
                    if (descendant is DisclosureToggle { IsChecked: false } toggle)
                        toggle.IsChecked = true;
                }
            }
        }
    }

    void ApplyHighlight(Control target)
    {
        ClearHighlight();
        highlightedTarget = target;
        target.Classes.Add("searchMatch");
        highlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        highlightTimer.Tick += (_, _) => ClearHighlight();
        highlightTimer.Start();
    }

    void ClearHighlight()
    {
        highlightTimer?.Stop();
        highlightTimer = null;
        if (highlightedTarget is not null)
        {
            highlightedTarget.Classes.Remove("searchMatch");
            highlightedTarget = null;
        }
    }
}
