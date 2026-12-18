using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class OnboardingWindow : Window
{
    readonly OnboardingViewModel viewModel;

    public OnboardingWindow() : this(new OnboardingViewModel(new SettingsService(new AppSettings()))) { }

    public OnboardingWindow(OnboardingViewModel viewModel)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;

        void OnCloseRequested(object? sender, EventArgs e) => Close();
        viewModel.CloseRequested += OnCloseRequested;
        Closed += (_, _) =>
        {
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.MarkDismissed();
            viewModel.Dispose();
        };

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        PickerUi.EnableOnDemand(this);
    }

    void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: OnboardingViewModel.ProviderPreset preset })
        {
            viewModel.SelectPresetCommand.Execute(preset);
            if (!preset.IsLocal)
                ApiKeyBox.Focus();
        }
    }

    void OnEditAddedProviderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: OnboardingViewModel.AddedProviderItem item })
            viewModel.EditAddedProviderCommand.Execute(item);
    }

    void OnRemoveAddedProviderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: OnboardingViewModel.AddedProviderItem item })
            viewModel.RemoveAddedProviderCommand.Execute(item);
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}
