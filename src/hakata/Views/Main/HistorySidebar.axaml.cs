using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hakata.Models;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class HistorySidebar : UserControl
{
    HistoryViewModel? attachedHistory;
    bool rightClickedEmptySpace;

    public HistorySidebar()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        HistoryList.AddHandler(PointerPressedEvent, OnHistoryListPointerPressed, RoutingStrategies.Tunnel);
        if (HistoryList.ContextMenu is { } menu)
        {
            menu.Opening += OnContextMenuOpening;
            menu.Closed += OnContextMenuClosed;
        }
    }

    public void CloseContextMenu() => HistoryList.ContextMenu?.Close();

    void OnHistoryListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(HistoryList).Properties.IsRightButtonPressed) return;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is HistoryEntry entry)
        {
            rightClickedEmptySpace = false;
            var selected = HistoryList.SelectedItems;
            if (selected is null || !selected.Contains(entry))
            {
                if (selected is { Count: > 0 })
                    selected.Clear();
                HistoryList.SelectedItem = entry;
            }
        }
        else
        {
            rightClickedEmptySpace = true;
        }
    }

    void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        var empty = rightClickedEmptySpace;
        rightClickedEmptySpace = false;
        if (DataContext is not TranslateViewModel vm || vm.History.IsEmpty || empty ||
            (HistoryList.SelectedItems?.Count ?? 0) == 0)
        {
            e.Cancel = true;
            return;
        }
        vm.History.IsContextMenuOpen = true;
    }

    void OnContextMenuClosed(object? sender, RoutedEventArgs e)
    {
        rightClickedEmptySpace = false;
        if (DataContext is TranslateViewModel vm)
        {
            vm.History.IsContextMenuOpen = false;
            if (vm.History.DeleteArmed)
                vm.History.Disarm();
        }
    }

    void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (attachedHistory is not null)
        {
            attachedHistory.SelectionCleared -= OnSelectionCleared;
            attachedHistory = null;
        }
        if (DataContext is TranslateViewModel vm)
        {
            attachedHistory = vm.History;
            attachedHistory.SelectionCleared += OnSelectionCleared;
        }
    }

    void OnSelectionCleared()
    {
        if (HistoryList.SelectedItems is { Count: > 0 } items)
            items.Clear();
        HistoryList.SelectedItem = null;
    }

    void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            vm.History.SetSelection(HistoryList.SelectedItems?.OfType<HistoryEntry>() ?? []);
    }

    void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        if (DataContext is TranslateViewModel vm && vm.History.HasSearchText)
        {
            vm.History.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    void OnHistoryListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Source is TextBox) return;
        if (DataContext is not TranslateViewModel vm) return;

        if (e.Key == Key.Delete && (vm.History.Selection.Count > 0 || vm.History.SelectedEntry is not null))
        {
            vm.History.DeleteSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.History.Disarm())
            {
                e.Handled = true;
                return;
            }
            if (vm.History.Selection.Count > 0 || vm.History.SelectedEntry is not null)
            {
                vm.History.ClearSelectionCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
