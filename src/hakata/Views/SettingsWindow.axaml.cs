using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel viewModel;
    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this window's
    // key-file operations belong to the profile it was opened for
    readonly string dir = AppSettings.Dir;
    // set when the close comes from the Save/Cancel buttons (CloseRequested) or from an answered
    // discard prompt, so the Closing handler below never re-asks for those
    bool closeConfirmed;
    bool confirmingDiscard;
    bool skipInitialActivate;

    public SettingsWindow() : this(new SettingsViewModel(new SettingsService(new AppSettings())), new History()) { }

    public SettingsWindow(SettingsViewModel viewModel, History history, SettingsService? settingsService = null)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => { closeConfirmed = true; Close(); };
        // closing via the window chrome with unsaved edits asks first; a profile hot-swap or update
        // restart closes this window as part of the transition and must not block on a prompt
        Closing += (_, e) =>
        {
            if (closeConfirmed || !viewModel.IsDirty) return;
            if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
            if (Application.Current is App { IsSwitching: true } or App { IsUpdating: true } or App { IsExiting: true }) return;
            e.Cancel = true;
            _ = SafeUi.Guard(ConfirmDiscardAsync);
        };
        // closing abandons the view model; its pending probe must not keep running past the dialog
        Closed += (_, _) => viewModel.Dispose();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

        // a click or Down opens any picker, including the provider rows a template builds; tabbing
        // through the form must not open a drop-down at every step
        PickerUi.EnableOnDemand(this);

        // wire child pages to their respective view models and window context
        PresetsPageView.Initialize(viewModel, this);
        GlossaryPageView.Initialize(viewModel, this);
        ProfilesPageView.Initialize(history, settingsService ?? viewModel.Service, this);
        ProfilesPageView.DataContext = viewModel.Profiles;
        PresetsPageView.DataContext = viewModel.Presets;
        GlossaryPageView.DataContext = viewModel.Glossary;
        AboutPageView.DataContext = viewModel.About;

        // a release found on the About page opens the update window, owned by this dialog
        viewModel.About.UpdateFound += u =>
        {
            // both surfaces: the window over this dialog and the main window's header cog, which otherwise stays a plain cog until restart
            if (Owner is MainWindow main) main.ViewModel.Chrome.ShowUpdate(u.Tag);
            UpdaterWindow.ShowFor(this, u, new AppMetadata(), viewModel.IgnoreUpdate);
        };
        // first run is "Set up your provider": what the build is can wait until a provider is on file
        AboutTab.IsVisible = !viewModel.IsFirstRun;
        // profiles can change while the dialog is closed (another instance, the picker): reload on
        // open and on subsequent activations off the UI thread; skip the initial Activated that
        // immediately follows Opened so the first open doesn't probe twice
        Opened += (_, _) =>
        {
            skipInitialActivate = true;
            _ = SafeUi.Guard(OnOpenedAsync);
        };
        Activated += (_, _) =>
        {
            if (skipInitialActivate) { skipInitialActivate = false; return; }
            _ = SafeUi.Guard(viewModel.Profiles.RefreshAsync);
        };

        // first run: the empty provider row is there to be typed into, so put the caret in it
        if (viewModel.IsFirstRun) Opened += (_, _) => ProvidersPageView.FirstProviderField()?.Focus();
    }

    /// <summary>Loads profiles off the UI thread and hydrates uncached provider catalogs after open.</summary>
    async Task OnOpenedAsync()
    {
        if (viewModel.Providers.NeedsCatalogLoad)
            viewModel.Providers.RefreshModelsCommand.Execute(null);
        await viewModel.Profiles.RefreshAsync();
    }

    /// <summary>The X was clicked with unsaved edits: offer to discard them, then close for real.</summary>
    async Task ConfirmDiscardAsync()
    {
        if (confirmingDiscard) return;
        confirmingDiscard = true;
        try
        {
            var discard = await ConfirmWindow.AskAsync(this, "Discard changes?",
                "Settings were edited but not saved. Close without saving?", "Discard");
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

    /// <summary>Esc cancels; Enter saves except inside a picker, a button, or a multi-line text box.</summary>
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            viewModel.CancelCommand.Execute(null);
            return;
        }

        if (e.Key != Key.Enter) return;
        if (FocusManager?.GetFocusedElement() is Visual focused)
        {
            if (focused.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<Button>(includeSelf: true) is not null)
                return;
            if (focused.FindAncestorOfType<TextBox>(includeSelf: true) is { } box)
            {
                if (box.AcceptsReturn) return;
                if (ReferenceEquals(box, ProfilesPageView.NewProfileBox))
                {
                    e.Handled = true;
                    if (viewModel.Profiles.CreateCommand.CanExecute(null))
                        viewModel.Profiles.CreateCommand.Execute(null);
                    return;
                }
                if (ReferenceEquals(box, ProfilesPageView.RenameProfileBox))
                {
                    e.Handled = true;
                    if (viewModel.Profiles.RenameCommand.CanExecute(null))
                        viewModel.Profiles.RenameCommand.Execute(null);
                    return;
                }
                if (ReferenceEquals(box, ProfilesPageView.CloneProfileBox))
                {
                    e.Handled = true;
                    _ = ProfilesPageView.ExecuteCloneAsync();
                    return;
                }
                if (ReferenceEquals(box, PresetsPageView.PresetNameBox))
                {
                    e.Handled = true;
                    if (viewModel.Presets.AddPresetCommand.CanExecute(null))
                        viewModel.Presets.AddPresetCommand.Execute(null);
                    return;
                }
            }
        }
        e.Handled = true;
        viewModel.SaveCommand.Execute(null);
    }
}
