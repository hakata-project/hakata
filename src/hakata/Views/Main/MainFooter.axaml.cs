using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class MainFooter : UserControl
{
    TranslateViewModel? attachedVm;
    bool statusInBanner;

    public event EventHandler? NewRequested;
    public event EventHandler<int?>? StatusLinkRequested;

    public MainFooter()
    {
        InitializeComponent();
        Status.AddHandler(PointerReleasedEvent, OnStatusReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) => AttachVm();
        SizeChanged += (_, _) => UpdateStatusPlacement();
        DetachedFromVisualTree += (_, _) => DetachVm();
    }

    void AttachVm()
    {
        DetachVm();
        if (DataContext is TranslateViewModel vm)
        {
            attachedVm = vm;
            vm.PropertyChanged += OnVmPropertyChanged;
        }
        UpdateStatusPlacement();
    }

    void DetachVm()
    {
        if (attachedVm is null) return;
        attachedVm.PropertyChanged -= OnVmPropertyChanged;
        attachedVm = null;
    }

    void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TranslateViewModel.ShowStatusError) or nameof(TranslateViewModel.StatusDisplay))
            UpdateStatusPlacement();
    }

    void UpdateStatusPlacement()
    {
        var hasStatus = !string.IsNullOrEmpty(attachedVm?.StatusDisplay);
        var narrow = Bounds.Width > 0 && Bounds.Width < 620;
        var shouldPromote = hasStatus && (attachedVm?.ShowStatusError == true || narrow);

        StatusBannerHost.IsVisible = shouldPromote;
        if (shouldPromote == statusInBanner) return;
        statusInBanner = shouldPromote;

        if (shouldPromote)
        {
            MetaAndStatusGrid.Children.Remove(StatusContainer);
            Grid.SetColumn(StatusContainer, 0);
            Status.TextWrapping = TextWrapping.Wrap;
            Status.TextTrimming = TextTrimming.None;
            StatusBannerHost.Children.Add(StatusContainer);
        }
        else
        {
            StatusBannerHost.Children.Remove(StatusContainer);
            Grid.SetColumn(StatusContainer, 1);
            Status.TextWrapping = TextWrapping.NoWrap;
            Status.TextTrimming = TextTrimming.CharacterEllipsis;
            MetaAndStatusGrid.Children.Add(StatusContainer);
        }
    }

    void OnNew(object? sender, RoutedEventArgs e) => NewRequested?.Invoke(this, EventArgs.Empty);

    void OnStatusSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        StatusLinkRequested?.Invoke(this, vm.StatusSettingsTab);
    }

    void OnStatusReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (Status.SelectionStart != Status.SelectionEnd) return;
        if (DataContext is not TranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        e.Handled = true;
        StatusLinkRequested?.Invoke(this, vm.StatusSettingsTab);
    }
}
