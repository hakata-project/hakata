using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Hakata.Models;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class HistorySidebar : UserControl
{
    HistoryViewModel? attachedHistory;

    public HistorySidebar()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    public void CloseContextMenu() => HistoryList.ContextMenu?.Close();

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
