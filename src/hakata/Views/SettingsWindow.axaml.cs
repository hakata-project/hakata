using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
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
using Hakata.Views.Settings;

namespace Hakata.Views;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel viewModel;
    readonly SettingsSearchController search;
    // set when the user confirmed discarding unsaved edits in ConfirmDiscardAsync,
    // so the Closing handler below never re-asks
    bool closeConfirmed;
    bool confirmingDiscard;
    bool skipInitialActivate;
    internal bool OnboardingRequested { get; private set; }
    internal bool HasUnsavedChanges => viewModel.IsDirty;

    public SettingsWindow() : this(new SettingsViewModel(new SettingsService(new AppSettings())), new History()) { }

    public SettingsWindow(SettingsViewModel viewModel, History history, SettingsService? settingsService = null)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        search = new SettingsSearchController(Tabs);
        void OnCloseRequested(object? sender, EventArgs e) => Close();
        void OnUpdateFound(UpdateResponse u)
        {
            if (!IsVisible) return;
            // both surfaces: the window over this dialog and the main window's header cog, which otherwise stays a plain cog until restart
            if (Owner is MainWindow main) main.ViewModel.Chrome.ShowUpdate(u.Tag);
            UpdaterWindow.ShowFor(this, u, new AppMetadata(), tag =>
            {
                viewModel.IgnoreUpdate(tag);
                viewModel.About.ClearIgnoredUpdate(tag);
                if (Owner is MainWindow mainWin) mainWin.ViewModel.Chrome.ShowUpdate("");
            }, (settingsService ?? viewModel.Service).Settings);
        }

        viewModel.CloseRequested += OnCloseRequested;
        // closing via the window chrome with unsaved edits asks first; a profile hot-swap or update
        // restart closes this window as part of the transition and must not block on a prompt
        Closing += (_, e) =>
        {
            if (closeConfirmed || !viewModel.IsDirty) return;
            if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
            if (Application.Current is App { IsTransitioning: true }) return;
            e.Cancel = true;
            _ = SafeUi.Guard(ConfirmDiscardAsync);
        };
        // closing abandons the view model; its pending probe must not keep running past the dialog
        Closed += (_, _) =>
        {
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.About.UpdateFound -= OnUpdateFound;
            search.Dispose();
            DataContext = null;
            ProvidersPageView.DataContext = null;
            ModelsPageView.DataContext = null;
            SpeechPageView.DataContext = null;
            TranslationPageView.DataContext = null;
            QuickTranslatePageView.DataContext = null;
            DisplayPageView.DataContext = null;
            SecurityPageView.DataContext = null;
            ProfilesPageView.DataContext = null;
            PresetsPageView.DataContext = null;
            GlossaryPageView.DataContext = null;
            AboutPageView.DataContext = null;
            Content = null;
            viewModel.Dispose();
        };
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnKeyDownBubble, RoutingStrategies.Bubble);

        // a click or Down opens any picker, including the provider rows a template builds; tabbing
        // through the form must not open a drop-down at every step
        PickerUi.EnableOnDemand(this);

        // wire child pages to their respective view models and window context
        ProvidersPageView.SetupWizardRequested += (_, _) =>
        {
            OnboardingRequested = true;
            Close();
        };
        PresetsPageView.Initialize(viewModel, this);
        GlossaryPageView.Initialize(viewModel, this);
        ProfilesPageView.Initialize(history, settingsService ?? viewModel.Service, this);
        ProfilesPageView.DataContext = viewModel.Profiles;
        PresetsPageView.DataContext = viewModel.Presets;
        GlossaryPageView.DataContext = viewModel.Glossary;
        AboutPageView.DataContext = viewModel.About;

        // a release found on the About page opens the update window, owned by this dialog
        viewModel.About.UpdateFound += OnUpdateFound;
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
            else
            {
                OnboardingRequested = false;
            }
        }
        finally
        {
            confirmingDiscard = false;
        }
    }

    /// <summary>Esc closes open popups, search, or inline panels before cancelling; Ctrl+F focuses search; search navigation routes to the rail.</summary>
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Let the global hotkey recorder capture Escape and Ctrl/Win+F chords directly.
        if (QuickTranslatePageView.IsRecordingHotkey)
            return;

        if (e.Key == Key.F && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            e.Handled = true;
            search.Focus();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (CloseOpenPopups())
                return;
            if (search.ClearIfActive())
                return;
            if (viewModel.Glossary.DeleteArmed ||
                viewModel.Presets.DeleteArmed ||
                viewModel.Profiles.DeleteArmed ||
                viewModel.Profiles.PasswordArmed ||
                viewModel.Profiles.BulkDeleteArmed)
            {
                viewModel.Glossary.DeleteArmed = false;
                viewModel.Presets.DeleteArmed = false;
                viewModel.Profiles.DeleteArmed = false;
                viewModel.Profiles.PasswordArmed = false;
                viewModel.Profiles.BulkDeleteArmed = false;
                return;
            }
            if (ReferenceEquals(Tabs.SelectedItem, ProfilesTab) && viewModel.Profiles.IsCloning)
            {
                viewModel.Profiles.CancelCloneCommand.Execute(null);
                return;
            }
            viewModel.CancelCommand.Execute(null);
            return;
        }

        search.HandleNavigationKeyDown(e);
    }

    /// <summary>Enter saves unless handled by a child page or focused inside a picker, numeric box, button, or multi-line text box.</summary>
    void OnKeyDownBubble(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (FocusManager?.GetFocusedElement() is Visual focused)
        {
            if (focused.FindAncestorOfType<IDropDownControl>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<ComboBox>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<Button>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<TabItem>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
                return;
            if (focused.FindAncestorOfType<TextBox>(includeSelf: true) is { AcceptsReturn: true })
                return;
        }
        e.Handled = true;
        viewModel.SaveCommand.Execute(null);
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
