using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

/// <summary>The update window: the found release's notes and what can be done with it.</summary>
public partial class UpdaterWindow : Window
{
    UpdateViewModel? attachedVm;

    /// <summary>XAML loader entry point; the app goes through <see cref="ShowFor"/>.</summary>
    public UpdaterWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Notes.LinkFailed += () =>
        {
            if (attachedVm is not null) attachedVm.Status = Loc.T("VM_Update_OpenLinkFailed");
        };
        Loc.SubscribeWeak(this, static w => w.OnLanguageChanged());
        Closed += (_, _) =>
        {
            if (attachedVm is not null)
            {
                attachedVm.PropertyChanged -= OnViewModelPropertyChanged;
                attachedVm.CloseRequested -= Close;
                attachedVm.ExitRequested -= ExitForUpdate;
                attachedVm.ConfirmBeforeRestart = null;
            }
            (attachedVm ?? DataContext as UpdateViewModel)?.Dispose();
        };
    }

    void OnLanguageChanged()
    {
        if (attachedVm is not null)
            Notes.Show(attachedVm.Notes);
    }

    internal UpdaterWindow(UpdateViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    void Attach()
    {
        if (attachedVm is not null)
        {
            attachedVm.PropertyChanged -= OnViewModelPropertyChanged;
            attachedVm.CloseRequested -= Close;
            attachedVm.ExitRequested -= ExitForUpdate;
            attachedVm.ConfirmBeforeRestart = null;
        }
        if (DataContext is not UpdateViewModel vm)
        {
            attachedVm = null;
            return;
        }
        attachedVm = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.CloseRequested += Close;
        vm.ConfirmBeforeRestart = ConfirmDiscardBeforeRestartAsync;
        // Update.exe is armed and waits for this process: leave the app so it can apply the package
        vm.ExitRequested += ExitForUpdate;
        UpdateStateStyle(vm);
        Notes.Show(vm.Notes);
    }

    async System.Threading.Tasks.Task<bool> ConfirmDiscardBeforeRestartAsync()
    {
        if (Owner is SettingsWindow { HasUnsavedChanges: true })
        {
            return await ConfirmWindow.AskAsync(this,
                Loc.T("Settings_Discard_Title"),
                Loc.T("Settings_Discard_Message"),
                Loc.T("Updater_RestartNow"),
                isDanger: true);
        }
        return true;
    }

    void ExitForUpdate()
    {
        if (Application.Current is App app) app.IsUpdating = true;
        Close();
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.Shutdown();
    }

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.State) && sender is UpdateViewModel vm)
            UpdateStateStyle(vm);
    }

    void UpdateStateStyle(UpdateViewModel vm)
    {
        var isError = vm.State is UpdateViewState.DownloadFailed or UpdateViewState.RestartFailed or UpdateViewState.DiscardFailed;
        StateTextBlock.Classes.Set("error", isError);
    }

    void CloseButton_OnClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Opens the window for a found release; modal when there is an owner, otherwise standalone.
    /// <paramref name="ignore"/> records the release the user chose to ignore; <paramref name="rollback"/> opens it
    /// for going back to an older stable release.</summary>
    internal static void ShowFor(Window? owner, UpdateResponse update, AppMetadata metadata, Action<string>? ignore = null,
        AppSettings? settings = null, bool rollback = false)
    {
        if (owner is not null)
        {
            if (!owner.IsVisible)
                return;
            if (owner.OwnedWindows.OfType<UpdaterWindow>().FirstOrDefault(w => w.IsVisible) is { } existing)
            {
                existing.Activate();
                return;
            }
        }
        var window = new UpdaterWindow(new UpdateViewModel(update, metadata, ignore: ignore, settings: settings, rollback: rollback));
        if (owner is null)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
            window.Show();
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowInTaskbar = false;
            _ = SafeUi.Guard(() => window.ShowDialog(owner));
        }
    }
}
