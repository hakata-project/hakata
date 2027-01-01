using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class HistorySidebar : UserControl
{
    HistoryViewModel? attachedHistory;
    HistoryRow? pendingLeftReclickRow;
    HistoryRow? pendingFocusAfterMenuClose;
    bool rightClickedEmptySpace;

    public HistorySidebar()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        HistoryList.AddHandler(PointerPressedEvent, OnHistoryListPointerPressed, RoutingStrategies.Tunnel);
        HistoryList.AddHandler(PointerReleasedEvent, OnHistoryListPointerReleased, RoutingStrategies.Tunnel);
        HistoryList.AddHandler(PointerCaptureLostEvent, (_, _) => pendingLeftReclickRow = null, RoutingStrategies.Tunnel);
        HistoryList.AddHandler(KeyDownEvent, OnHistoryListKeyDown, RoutingStrategies.Tunnel);
        if (HistoryList.ContextMenu is { } menu)
        {
            menu.Opening += OnContextMenuOpening;
            menu.Closed += OnContextMenuClosed;
        }
    }

    public void CloseContextMenu() => HistoryList.ContextMenu?.Close();

    void OnHistoryListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        pendingLeftReclickRow = null;
        var point = e.GetCurrentPoint(HistoryList);
        var sourceVisual = e.Source as Visual;
        var item = sourceVisual?.FindAncestorOfType<ListBoxItem>(includeSelf: true);

        if (point.Properties.IsRightButtonPressed)
        {
            if (item?.DataContext is HistoryRow row)
            {
                rightClickedEmptySpace = false;
                var selected = HistoryList.SelectedItems;
                if (selected is null || !selected.Contains(row))
                {
                    if (selected is { Count: > 0 })
                        selected.Clear();
                    if (DataContext is TranslateViewModel vm)
                        vm.History.SelectWithoutRestore(row);
                    if (!ReferenceEquals(HistoryList.SelectedItem, row))
                        HistoryList.SelectedItem = row;
                }
            }
            else
            {
                rightClickedEmptySpace = true;
            }
            return;
        }

        if (point.Properties.IsLeftButtonPressed &&
            e.KeyModifiers == KeyModifiers.None &&
            sourceVisual?.FindAncestorOfType<Button>(includeSelf: true) is null &&
            item?.DataContext is HistoryRow pressedRow &&
            DataContext is TranslateViewModel activeVm &&
            ReferenceEquals(activeVm.History.SelectedRow, pressedRow) &&
            activeVm.History.SelectedRows.Count <= 1 &&
            (HistoryList.SelectedItems?.Count ?? 0) <= 1)
        {
            pendingLeftReclickRow = pressedRow;
        }
    }

    void OnHistoryListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var row = pendingLeftReclickRow;
        pendingLeftReclickRow = null;
        if (row is null || e.KeyModifiers != KeyModifiers.None) return;
        var kind = e.GetCurrentPoint(HistoryList).Properties.PointerUpdateKind;
        if (e.InitialPressMouseButton != MouseButton.Left &&
            !(e.InitialPressMouseButton == MouseButton.None && kind == PointerUpdateKind.LeftButtonReleased))
            return;
        var sourceVisual = e.Source as Visual;
        if (sourceVisual?.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        var item = sourceVisual?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is HistoryRow releasedRow &&
            ReferenceEquals(releasedRow, row) &&
            DataContext is TranslateViewModel vm)
        {
            vm.History.RestoreEntry(row.Entry);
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
        if (pendingFocusAfterMenuClose is { } pendingRow)
        {
            pendingFocusAfterMenuClose = null;
            FocusRow(pendingRow);
        }
    }

    void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (attachedHistory is not null)
        {
            attachedHistory.SelectionCleared -= OnSelectionCleared;
            attachedHistory.RowFocusRequested -= OnRowFocusRequested;
            attachedHistory = null;
        }
        if (DataContext is TranslateViewModel vm)
        {
            attachedHistory = vm.History;
            attachedHistory.SelectionCleared += OnSelectionCleared;
            attachedHistory.RowFocusRequested += OnRowFocusRequested;
        }
    }

    void OnSelectionCleared()
    {
        if (HistoryList.SelectedItems is { Count: > 0 } items)
            items.Clear();
        HistoryList.SelectedItem = null;
    }

    void OnRowFocusRequested(HistoryRow headRow)
    {
        if (DataContext is TranslateViewModel vm &&
            (!ReferenceEquals(HistoryList.SelectedItem, headRow) || HistoryList.SelectedItems is { Count: > 1 }))
        {
            if (HistoryList.SelectedItems is { Count: > 0 } selected)
                selected.Clear();
            vm.History.SelectWithoutRestore(headRow);
            if (!ReferenceEquals(HistoryList.SelectedItem, headRow))
                HistoryList.SelectedItem = headRow;
        }
        FocusRow(headRow);
    }

    void FocusRow(HistoryRow row)
    {
        if (HistoryList.ContextMenu is { IsOpen: true })
            pendingFocusAfterMenuClose = row;

        void ApplyFocus()
        {
            if (DataContext is not TranslateViewModel vm || !vm.History.Rows.Contains(row))
                return;
            if (!ReferenceEquals(HistoryList.SelectedItem, row))
                return;
            HistoryList.ScrollIntoView(row);
            HistoryList.UpdateLayout();
            var container = HistoryList.ContainerFromItem(row) as Control;
            if (container is not null && container.Focusable)
                container.Focus();
            else
                HistoryList.Focus();
        }

        ApplyFocus();
        Dispatcher.UIThread.Post(ApplyFocus, DispatcherPriority.Input);
    }

    void OnHistorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            vm.History.SetRowSelection(HistoryList.SelectedItems?.OfType<HistoryRow>() ?? []);
    }

    void OnSidebarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Source is Visual v && v.FindAncestorOfType<TextBox>(includeSelf: true) is not null &&
            DataContext is TranslateViewModel searchVm && searchVm.History.HasSearchText)
            return;
        if (DataContext is TranslateViewModel vm && vm.History.Disarm())
            e.Handled = true;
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
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Source is Visual src && src.FindAncestorOfType<TextBox>(includeSelf: true) is not null) return;
        if (DataContext is not TranslateViewModel vm) return;

        if (e.Key == Key.Right && vm.History.SelectedRow is { } expandRow && vm.History.ExpandGroup(expandRow))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Left && vm.History.SelectedRow is { } collapseRow &&
            collapseRow.HasVersions && (collapseRow.IsChild || collapseRow.IsExpanded))
        {
            var headRow = vm.History.CollapseGroup(collapseRow);
            if (headRow is not null)
            {
                if (HistoryList.SelectedItems is { Count: > 0 } selected)
                    selected.Clear();
                vm.History.SelectWithoutRestore(headRow);
                if (!ReferenceEquals(HistoryList.SelectedItem, headRow))
                    HistoryList.SelectedItem = headRow;
                FocusRow(headRow);
            }
            e.Handled = true;
            return;
        }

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
