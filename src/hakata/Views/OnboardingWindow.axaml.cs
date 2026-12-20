using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class OnboardingWindow : Window
{
    readonly OnboardingViewModel viewModel;
    bool closeConfirmed;
    bool confirmingDiscard;
    bool systemOrTransitionClose;
    bool transitionClose;

    public OnboardingWindow() : this(new OnboardingViewModel(new SettingsService(new AppSettings()))) { }

    public OnboardingWindow(OnboardingViewModel viewModel)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;

        void OnCloseRequested(object? sender, EventArgs e)
        {
            closeConfirmed = true;
            Close();
        }
        void OnWindowActivated(object? sender, EventArgs e)
        {
            if (viewModel.IsMacOs)
                viewModel.RefreshPermissionsCommand.Execute(null);
        }
        viewModel.CloseRequested += OnCloseRequested;
        Activated += OnWindowActivated;
        Closing += (_, e) =>
        {
            var isTransition = Avalonia.Application.Current is App { IsTransitioning: true };
            var isSystem = e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;
            if (isTransition || isSystem)
            {
                systemOrTransitionClose = true;
                if (isTransition)
                {
                    transitionClose = true;
                    viewModel.SuppressRollbackOnDispose();
                }
                return;
            }
            if (closeConfirmed || !viewModel.HasUnsavedProgress) return;
            e.Cancel = true;
            _ = SafeUi.Guard(ConfirmDiscardAsync);
        };
        Closed += (_, _) =>
        {
            viewModel.CloseRequested -= OnCloseRequested;
            Activated -= OnWindowActivated;
            var isTransition = transitionClose || Avalonia.Application.Current is App { IsTransitioning: true };
            if (isTransition)
                viewModel.SuppressRollbackOnDispose();
            var skipPersist = systemOrTransitionClose || isTransition;
            viewModel.MarkDismissed(persistFirstRun: !skipPersist);
            viewModel.Dispose();
        };

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        PickerUi.EnableOnDemand(this);
    }

    async Task ConfirmDiscardAsync()
    {
        if (confirmingDiscard) return;
        confirmingDiscard = true;
        try
        {
            var discard = await ConfirmWindow.AskAsync(this,
                Loc.T("Settings_Discard_Title"),
                Loc.T("Settings_Discard_Message"),
                Loc.T("Settings_Discard_Confirm"),
                isDanger: true);
            if (discard)
            {
                closeConfirmed = true;
                Close();
            }
        }
        finally
        {
            confirmingDiscard = false;
        }
    }

    void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        if (viewModel.IsAdvancing) return;
        if (sender is Control { DataContext: OnboardingViewModel.ProviderPreset preset })
        {
            viewModel.SelectPresetCommand.Execute(preset);
            if (string.Equals(preset.Id, "custom", StringComparison.Ordinal))
                ProviderNameBox.Focus();
            else if (!preset.IsLocal)
                ApiKeyBox.Focus();
        }
    }

    void OnEditAddedProviderClick(object? sender, RoutedEventArgs e)
    {
        if (viewModel.IsAdvancing) return;
        if (sender is Control { DataContext: OnboardingViewModel.AddedProviderItem item })
            viewModel.EditAddedProviderCommand.Execute(item);
    }

    void OnRemoveAddedProviderClick(object? sender, RoutedEventArgs e)
    {
        if (viewModel.IsAdvancing) return;
        if (sender is Control { DataContext: OnboardingViewModel.AddedProviderItem item })
            viewModel.RemoveAddedProviderCommand.Execute(item);
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (CloseOpenPopups())
                return;
            if (viewModel.IsAdvancing)
                return;
            Close();
        }
    }

    bool CloseOpenPopups()
    {
        var closedAny = false;
        foreach (var visual in this.GetVisualDescendants())
        {
            switch (visual)
            {
                case IDropDownControl { IsDropDownOpen: true } dd:
                    dd.IsDropDownOpen = false;
                    closedAny = true;
                    break;
                case ComboBox { IsDropDownOpen: true } cb:
                    cb.IsDropDownOpen = false;
                    closedAny = true;
                    break;
            }
            if (visual is Control c && FlyoutBase.GetAttachedFlyout(c) is { IsOpen: true } flyout)
            {
                flyout.Hide();
                closedAny = true;
            }
        }
        if (!closedAny)
        {
            foreach (var popup in this.GetVisualDescendants().OfType<Popup>())
            {
                if (popup.IsOpen)
                {
                    popup.IsOpen = false;
                    closedAny = true;
                }
            }
        }
        return closedAny;
    }
}
