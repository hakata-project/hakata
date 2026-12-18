using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views.Settings;

namespace Hakata.Views;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel viewModel;
    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this window's
    // key-file operations belong to the profile it was opened for
    readonly string dir = AppSettings.Dir;
    // set when the user confirmed discarding unsaved edits in ConfirmDiscardAsync,
    // so the Closing handler below never re-asks
    bool closeConfirmed;
    bool confirmingDiscard;
    bool skipInitialActivate;
    internal bool OnboardingRequested { get; private set; }
    TextBox? searchBox;
    IconButton? clearSearchButton;
    ItemsPresenter? navItemsPresenter;
    ListBox? searchResultsList;
    TextBlock? noResultsLabel;
    List<SettingsSearchEntry>? searchIndex;
    Control? highlightedTarget;
    DispatcherTimer? highlightTimer;

    public SettingsWindow() : this(new SettingsViewModel(new SettingsService(new AppSettings())), new History()) { }

    public SettingsWindow(SettingsViewModel viewModel, History history, SettingsService? settingsService = null)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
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
        Closed += (_, _) =>
        {
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            ClearHighlight();
            viewModel.Dispose();
        };
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Tabs.TemplateApplied += OnTabsTemplateApplied;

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
        viewModel.About.UpdateFound += u =>
        {
            // both surfaces: the window over this dialog and the main window's header cog, which otherwise stays a plain cog until restart
            if (Owner is MainWindow main) main.ViewModel.Chrome.ShowUpdate(u.Tag);
            UpdaterWindow.ShowFor(this, u, new AppMetadata(), viewModel.IgnoreUpdate, (settingsService ?? viewModel.Service).Settings);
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

    /// <summary>Esc closes open popups, search, or inline panels before cancelling; Ctrl+F focuses search; Enter saves except inside search, a picker, a numeric box, a button, or a multi-line text box.</summary>
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            e.Handled = true;
            FocusSearch();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (CloseOpenPopups())
                return;
            if (searchBox is { Text.Length: > 0 })
            {
                ClearSearch();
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

        if (searchBox?.IsKeyboardFocusWithin == true || searchResultsList?.IsKeyboardFocusWithin == true)
        {
            if (e.Key == Key.Down && searchResultsList is { IsVisible: true, ItemCount: > 0 })
            {
                e.Handled = true;
                searchResultsList.SelectedIndex = Math.Min(searchResultsList.SelectedIndex + 1, searchResultsList.ItemCount - 1);
                if (searchResultsList.SelectedItem is { } downItem)
                    searchResultsList.ScrollIntoView(downItem);
                return;
            }
            if (e.Key == Key.Up && searchResultsList is { IsVisible: true, ItemCount: > 0 })
            {
                e.Handled = true;
                searchResultsList.SelectedIndex = Math.Max(searchResultsList.SelectedIndex - 1, 0);
                if (searchResultsList.SelectedItem is { } upItem)
                    searchResultsList.ScrollIntoView(upItem);
                return;
            }
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (searchResultsList?.SelectedItem is SettingsSearchEntry match)
                    JumpTo(match);
                return;
            }
        }

        if (e.Key != Key.Enter) return;
        if (FocusManager?.GetFocusedElement() is Visual focused)
        {
            if (focused.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<ModelPicker>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<SearchablePicker>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<LanguagePicker>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<ComboBox>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null ||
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
                if (ReferenceEquals(box, GlossaryPageView.SourceBox) ||
                    ReferenceEquals(box, GlossaryPageView.TargetBox))
                {
                    e.Handled = true;
                    if (viewModel.Glossary.SelectedEntry is not null)
                    {
                        if (viewModel.Glossary.UpdateEntryCommand.CanExecute(null))
                            viewModel.Glossary.UpdateEntryCommand.Execute(null);
                    }
                    else if (viewModel.Glossary.AddEntryCommand.CanExecute(null))
                    {
                        viewModel.Glossary.AddEntryCommand.Execute(null);
                    }
                    return;
                }
            }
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
                case SearchablePicker { IsDropDownOpen: true } sp:
                    sp.IsDropDownOpen = false;
                    closedAny = true;
                    break;
                case ModelPicker { IsDropDownOpen: true } mp:
                    mp.IsDropDownOpen = false;
                    closedAny = true;
                    break;
                case LanguagePicker { IsDropDownOpen: true } lp:
                    lp.IsDropDownOpen = false;
                    closedAny = true;
                    break;
                case ComboBox { IsDropDownOpen: true } cb:
                    cb.IsDropDownOpen = false;
                    closedAny = true;
                    break;
                case AutoCompleteBox { IsDropDownOpen: true } acb:
                    acb.IsDropDownOpen = false;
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

    void OnTabsTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (searchBox is not null) searchBox.TextChanged -= OnSearchTextChanged;
        if (clearSearchButton is not null) clearSearchButton.Click -= OnClearSearchClick;
        if (searchResultsList is not null) searchResultsList.Tapped -= OnSearchResultTapped;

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

    void FocusSearch()
    {
        if (searchBox is null) Tabs.ApplyTemplate();
        if (searchBox is null) return;
        searchBox.Focus();
        searchBox.SelectAll();
    }

    void ClearSearch()
    {
        if (searchBox is null) return;
        searchBox.Text = string.Empty;
    }

    void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        ClearSearch();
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

        searchIndex ??= SettingsSearchIndex.Build(Tabs);
        var matches = SettingsSearchIndex.Search(searchIndex, query);
        navItemsPresenter.IsVisible = false;
        searchResultsList.ItemsSource = matches;
        searchResultsList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        searchResultsList.IsVisible = matches.Count > 0;
        noResultsLabel.IsVisible = matches.Count == 0;
    }

    void JumpTo(SettingsSearchEntry entry)
    {
        Tabs.SelectedIndex = entry.TabIndex;
        ExpandCollapsedAncestors(entry.Target);
        ClearHighlight();

        Dispatcher.UIThread.Post(() =>
        {
            entry.Target.BringIntoView();
            ApplyHighlight(entry.Target);
        }, DispatcherPriority.Loaded);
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
