using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class QuickTranslateWindow : Window
{
    const double MaxPopupHeight = 720;
    const double MinOutputHeight = 64; // two lines of the translation

    readonly AutoScrollPin outputScrollPin;
    bool hasBeenActivated;
    bool isClosed;
    bool userInteractedWithSource;
    string? sourceToSelectOnActivation; // the box loses its focus for a moment then, which clears the selection
    bool userResized;
    double neededHeight; // by the content of a popup without automatic height
    double? heightBeforeGrowth;
    bool resizedDuringPreview;
    PixelPoint? anchorCursor;
    bool placedAboveCursor;
    int deactivationGen;
    readonly ShellPinSynchronizer shellPin;
    bool shellPlacementPending;

    /// <summary>Optional GNOME Shell bridge; replaceable for tests.</summary>
    internal IHakataShellBridge ShellBridge { get; set; } = HakataShellBridge.Default;

    public QuickTranslateWindow() : this(null!) { }

    public QuickTranslateWindow(QuickTranslateViewModel viewModel)
    {
        InitializeComponent();
        shellPin = new ShellPinSynchronizer(() => ShellBridge, () => Title ?? "");
        var nuanceGesture = new KeyGesture(Key.I, ShortcutPlatform.PrimaryModifier);
        QuickSourceNuancesItem.InputGesture = nuanceGesture;
        QuickOutputNuancesItem.InputGesture = nuanceGesture;
        ReplaceContextItem.InputGesture = new KeyGesture(Key.K, ShortcutPlatform.PrimaryModifier);
        outputScrollPin = new AutoScrollPin(OutputScroll, threshold: 36, postToBackground: true, canScroll: () => !isClosed);
        if (viewModel is null) return;

        DataContext = viewModel;
        ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
        UpdateStatusLayout();

        void OnCloseRequested(object? sender, EventArgs e) => Close();
        void OnActivateRequested(object? sender, EventArgs e)
        {
            if (isClosed) return;
            deactivationGen++;
            if (!IsVisible) Show();
            Activate();
        }
        void OnTriggerLoaded(object? sender, EventArgs e)
        {
            userInteractedWithSource = false;
            outputScrollPin.Reset();
            ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            UpdateStatusLayout();
            Dispatcher.UIThread.Post(() =>
            {
                if (!isClosed) UpdatePresetBarLayout();
            }, DispatcherPriority.Loaded);
            ScheduleInitialFocus();
        }
        void OnSourceFocusRequested(object? sender, EventArgs e)
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
            SourceBox.Focus();
        }
        void OnSourceSelectAllRequested(object? sender, EventArgs e)
        {
            SourceBox.SelectAll();
            sourceToSelectOnActivation = IsActive ? null : SourceBox.Text;
        }
        void OnContextFocusRequested(object? sender, EventArgs e) => ContextBox.Focus();
        void OnContextTailScrollRequested(object? sender, EventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (isClosed || ContextBox.IsFocused || !ContextBox.IsVisible) return;
                ContextBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        }
        void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (isClosed) return;
            if (e.PropertyName == nameof(QuickTranslateViewModel.IsSourceCollapsed))
            {
                ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            }
            else if (e.PropertyName is nameof(QuickTranslateViewModel.IsError) or
                     nameof(QuickTranslateViewModel.Status) or
                     nameof(QuickTranslateViewModel.HasStatusSettingsTab) or
                     nameof(QuickTranslateViewModel.ShowUndoContextInStatus))
            {
                UpdateStatusLayout();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsInserting))
            {
                deactivationGen++;
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsPinned))
            {
                _ = shellPin.OnPinChangedAsync(viewModel.IsPinned);
            }
            else if (e.PropertyName is nameof(QuickTranslateViewModel.ModelLabel) or
                     nameof(QuickTranslateViewModel.HasQuickModelOverride) or
                     nameof(QuickTranslateViewModel.SelectedPreset))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!isClosed) UpdatePresetBarLayout();
                }, DispatcherPriority.Loaded);
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsBusy))
            {
                if (viewModel.IsBusy) outputScrollPin.Reset();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.OutputText))
            {
                // The text was replaced from outside: the old selection would cover other words.
                if (!OutputBox.IsFocused) OutputBox.ClearSelection();
                if (viewModel.IsBusy) outputScrollPin.ScrollToEndIfPinned();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.InsightsVisible))
            {
                if (viewModel.InsightsVisible) InsightCard.OpenForModel();
                else InsightCard.Close();
            }
        }

        var trackedFlyouts = new List<FlyoutBase>();
        void TrackFlyout(FlyoutBase? flyout)
        {
            if (flyout is null || trackedFlyouts.Contains(flyout)) return;
            trackedFlyouts.Add(flyout);
            flyout.Closed += OnFlyoutClosed;
        }
        void OnControlFlyoutChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ContextFlyoutProperty)
                TrackFlyout(e.NewValue as FlyoutBase);
        }

        TrackFlyout(ModelButton.Flyout);
        TrackFlyout(ContextMenuButton.Flyout);
        TrackFlyout(ContextBox.ContextFlyout);
        TrackFlyout(ContextTranslationText.ContextFlyout);
        TrackFlyout(SourceBox.ContextFlyout);
        TrackFlyout(OutputBox.ContextFlyout);
        TrackFlyout(OutputTranslit.ContextFlyout);
        TrackFlyout(StatusText.ContextFlyout);
        ContextBox.PropertyChanged += OnControlFlyoutChanged;
        ContextTranslationText.PropertyChanged += OnControlFlyoutChanged;
        SourceBox.PropertyChanged += OnControlFlyoutChanged;
        OutputBox.PropertyChanged += OnControlFlyoutChanged;
        OutputTranslit.PropertyChanged += OnControlFlyoutChanged;
        StatusText.PropertyChanged += OnControlFlyoutChanged;

        viewModel.CloseRequested += OnCloseRequested;
        viewModel.ActivateRequested += OnActivateRequested;
        viewModel.TriggerLoaded += OnTriggerLoaded;
        viewModel.SourceFocusRequested += OnSourceFocusRequested;
        viewModel.SourceSelectAllRequested += OnSourceSelectAllRequested;
        viewModel.ContextFocusRequested += OnContextFocusRequested;
        viewModel.ContextTailScrollRequested += OnContextTailScrollRequested;
        viewModel.PropertyChanged += OnVmPropertyChanged;
        Closing += (_, _) => _ = shellPin.OnClosingAsync(viewModel.IsPinned);
        Closed += (_, _) =>
        {
            isClosed = true;
            InsightCard.Detach();
            SpeakButton.RemoveHandler(PointerPressedEvent, OnSpeakForcePressed);
            outputScrollPin.Detach();
            SourceLangCombo.DropDownClosed -= OnComboDropDownClosed;
            TargetLangCombo.DropDownClosed -= OnComboDropDownClosed;
            PresetCombo.DropDownClosed -= OnComboDropDownClosed;
            ContextBox.PropertyChanged -= OnControlFlyoutChanged;
            ContextTranslationText.PropertyChanged -= OnControlFlyoutChanged;
            SourceBox.PropertyChanged -= OnControlFlyoutChanged;
            OutputBox.PropertyChanged -= OnControlFlyoutChanged;
            OutputTranslit.PropertyChanged -= OnControlFlyoutChanged;
            StatusText.PropertyChanged -= OnControlFlyoutChanged;
            foreach (var flyout in trackedFlyouts)
                flyout.Closed -= OnFlyoutClosed;
            trackedFlyouts.Clear();
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.ActivateRequested -= OnActivateRequested;
            viewModel.TriggerLoaded -= OnTriggerLoaded;
            viewModel.SourceFocusRequested -= OnSourceFocusRequested;
            viewModel.SourceSelectAllRequested -= OnSourceSelectAllRequested;
            viewModel.ContextFocusRequested -= OnContextFocusRequested;
            viewModel.ContextTailScrollRequested -= OnContextTailScrollRequested;
            viewModel.PropertyChanged -= OnVmPropertyChanged;
            viewModel.ReplaceOutputInBox = null;
            viewModel.Dispose();
        };
        InsightCard.Attach(this,
            new InsightCardPane(OutputBox, OutputScroll, QuickOutputUnderlines),
            OutputPreviewBox,
            input: null);
        InsightCard.CanHover = () => !IsAnyDropDownOpen;
        InsightCard.DefaultFocus = this; // where Enter pastes
        InsightCard.CanBeDraggedBelowWindow = true;
        InsightCard.RefreshRequested += async () => await SafeUi.Guard(viewModel.RefreshInsightsAsync);
        InsightCard.OpenChanged += () =>
        {
            if (InsightCard.IsOpen) return;
            if (!IsActive) ScheduleDeactivationCheck();
            if (resizedDuringPreview)
            {
                resizedDuringPreview = false;
                Dispatcher.UIThread.Post(() => MoveToFit(Bounds.Size), DispatcherPriority.Background); // after the layout
            }
        };
        InsightCard.PointerLeft += () =>
        {
            if (!IsActive) ScheduleDeactivationCheck();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        PositionChanged += (_, _) => InsightCard.HandleHostWindowPositionChanged();
        SourceBox.AddHandler(PointerPressedEvent, (_, _) =>
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
        }, RoutingStrategies.Tunnel);
        SourceBox.AddHandler(KeyDownEvent, (_, _) =>
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
        }, RoutingStrategies.Tunnel);
        // On release, because a press places the caret and removes the selection.
        SourceBox.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && e.Source is TextPresenter && viewModel.TakeSentReplySelection() &&
                SourceBox.SelectionStart == SourceBox.SelectionEnd)
                SourceBox.SelectAll();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        SpeakButton.AddHandler(PointerPressedEvent, OnSpeakForcePressed, RoutingStrategies.Tunnel);
        StatusText.AddHandler(PointerReleasedEvent, OnStatusReleased, RoutingStrategies.Bubble, handledEventsToo: true);

        SourceLangCombo.DropDownClosed += OnComboDropDownClosed;
        TargetLangCombo.DropDownClosed += OnComboDropDownClosed;
        PresetCombo.DropDownClosed += OnComboDropDownClosed;
        SizeChanged += OnWindowSizeChanged;
        PopupGrid.LayoutUpdated += (_, _) => KeepOutputVisible();
        PresetBar.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetBarGrid.SizeChanged += (_, _) => UpdatePresetBarLayout();
        TierTrack.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetCombo.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetLabelText.SizeChanged += (_, _) => UpdatePresetBarLayout();
        FooterRow1Grid.SizeChanged += (_, _) => UpdateStatusLayout();
        FooterButtonsPanel.SizeChanged += (_, _) => UpdateStatusLayout();
        UndoContextLinkButton.SizeChanged += (_, _) => UpdateStatusLayout();
        viewModel.ReplaceOutputInBox = text => TextBoxUndo.ReplaceText(OutputBox, text);

        Opened += (_, _) =>
        {
            if (OperatingSystem.IsMacOS())
                MacOsInput.ConfigureQuickTranslatePopupWindow(this);
            ScheduleInitialFocus();
            _ = shellPin.OnShownAsync(viewModel.IsPinned);
            if (shellPlacementPending)
            {
                shellPlacementPending = false;
                _ = PlaceNearPointerViaShellAsync();
            }
        };
        Activated += (_, _) =>
        {
            hasBeenActivated = true;
            deactivationGen++;
            if (sourceToSelectOnActivation is { } text && text == SourceBox.Text)
                SourceBox.SelectAll();
            sourceToSelectOnActivation = null;
        };
        Deactivated += (_, _) =>
        {
            sourceToSelectOnActivation = null;
            InsightCard.HandleHostWindowDeactivated();
            if (DataContext is not QuickTranslateViewModel { IsInserting: true })
                ScheduleDeactivationCheck();
        };
    }

    bool IsAnyDropDownOpen =>
        SourceLangCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen ||
        PresetCombo.IsDropDownOpen || ModelButton.Flyout?.IsOpen == true ||
        ContextMenuButton.Flyout?.IsOpen == true ||
        ContextBox.ContextFlyout?.IsOpen == true ||
        ContextTranslationText.ContextFlyout?.IsOpen == true ||
        SourceBox.ContextFlyout?.IsOpen == true || OutputBox.ContextFlyout?.IsOpen == true ||
        OutputTranslit.ContextFlyout?.IsOpen == true || StatusText.ContextFlyout?.IsOpen == true ||
        InsightCard.IsMenuOpen;

    // The clicked button disappears, and with the focus gone Enter would no longer paste.
    void OnClearContextClick(object? sender, RoutedEventArgs e) => ApplyInitialFocus();
    void OnContextActionButtonClick(object? sender, RoutedEventArgs e) => ApplyInitialFocus();
    void OnContextMenuClosed(object? sender, EventArgs e) => ApplyInitialFocus();

    void OnModelButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is QuickTranslateViewModel vm)
            vm.LoadModelMenu();
    }

    void OnModelPicked(object? sender, RoutedEventArgs e)
    {
        var vm = DataContext as QuickTranslateViewModel;
        var choice = (sender as Button)?.CommandParameter as QuickModelChoice;
        deactivationGen++;
        if (!isClosed && IsVisible) Activate();
        ModelButton.Flyout?.Hide();
        if (vm is not null && choice is not null)
            vm.PickModel(choice);
    }

    static int SelectionStart(TextBox box) => Math.Min(box.SelectionStart, box.SelectionEnd);

    static string? GetValidQuickSelection(TextBox box)
    {
        var text = box.Text;
        if (string.IsNullOrEmpty(text)) return null;
        var start = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        if (end <= start) return null;
        var selected = text[start..end].Trim();
        if (selected.Length == 0 || selected.Length > TranslateViewModel.MaxFocusPhraseChars) return null;
        if (selected.Contains('\r') || selected.Contains('\n')) return null;
        return selected;
    }

    void OnSourceContextFlyoutOpening(object? sender, EventArgs e)
    {
        var hasSel = SourceBox.SelectionStart != SourceBox.SelectionEnd;
        QuickSourceCutItem.IsEnabled = hasSel;
        QuickSourceCopyItem.IsEnabled = hasSel;
        QuickSourceSelectAllItem.IsEnabled = !string.IsNullOrEmpty(SourceBox.Text);
        var phrase = GetValidQuickSelection(SourceBox);
        QuickSourceNuancesItem.IsEnabled = phrase is not null &&
                                           DataContext is QuickTranslateViewModel vm &&
                                           vm.CanOpenPhraseInsights(phrase, fromOutput: false);
    }

    void OnOutputContextFlyoutOpening(object? sender, EventArgs e)
    {
        var hasSel = OutputBox.SelectionStart != OutputBox.SelectionEnd;
        QuickOutputCutItem.IsEnabled = hasSel && !OutputBox.IsReadOnly;
        QuickOutputCopyItem.IsEnabled = hasSel;
        QuickOutputPasteItem.IsEnabled = !OutputBox.IsReadOnly;
        QuickOutputSelectAllItem.IsEnabled = !string.IsNullOrEmpty(OutputBox.Text);
        var phrase = GetValidQuickSelection(OutputBox);
        QuickOutputNuancesItem.IsEnabled = phrase is not null &&
                                           DataContext is QuickTranslateViewModel vm &&
                                           vm.CanOpenPhraseInsights(phrase, fromOutput: true, SelectionStart(OutputBox));
    }

    void OnQuickSourceCut(object? sender, RoutedEventArgs e) => SourceBox.Cut();
    void OnQuickSourceCopy(object? sender, RoutedEventArgs e) => SourceBox.Copy();
    void OnQuickSourcePaste(object? sender, RoutedEventArgs e) => SourceBox.Paste();
    void OnQuickSourceSelectAll(object? sender, RoutedEventArgs e) => SourceBox.SelectAll();

    void OnQuickOutputCut(object? sender, RoutedEventArgs e) => OutputBox.Cut();
    void OnQuickOutputCopy(object? sender, RoutedEventArgs e) => OutputBox.Copy();
    void OnQuickOutputPaste(object? sender, RoutedEventArgs e) => OutputBox.Paste();
    void OnQuickOutputSelectAll(object? sender, RoutedEventArgs e) => OutputBox.SelectAll();

    async void OnQuickSourceNuances(object? sender, RoutedEventArgs e)
    {
        if (GetValidQuickSelection(SourceBox) is not { } phrase) return;
        await SafeUi.Guard(() => OpenCardForPhraseAsync(phrase, fromOutput: false));
    }

    async void OnQuickOutputNuances(object? sender, RoutedEventArgs e)
    {
        if (GetValidQuickSelection(OutputBox) is not { } phrase) return;
        await SafeUi.Guard(() => OpenCardForPhraseAsync(phrase, fromOutput: true));
    }

    async Task OpenCardForPhraseAsync(string phrase, bool fromOutput)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        var box = fromOutput ? OutputBox : SourceBox;
        var start = SelectionStart(box);
        var end = Math.Max(box.SelectionStart, box.SelectionEnd);
        box.Focus(); // the context menu may still have it; the card gives it back when it closes
        await InsightCard.OpenForPhraseAsync(fromOutput, start, end, () =>
        {
            vm.PopoverInsight = null; // a rejected lookup must not show the previous word
            return vm.InsightsForPhraseAsync(phrase, fromOutput, start);
        });
    }

    async Task OpenCardForTextAsync(QuickTranslateViewModel vm)
    {
        // The request below would close a card opened by hover instead of answering it.
        if (!InsightCard.IsPinned) InsightCard.Close();
        InsightCard.Retry = vm.InsightsAsync;
        await vm.InsightsAsync();
    }

    (string Phrase, bool FromOutput)? GetFocusedQuickSelection()
    {
        if (OutputBox.IsFocused)
            return GetValidQuickSelection(OutputBox) is { } outFocused ? (outFocused, true) : null;
        if (SourceBox.IsFocused)
            return GetValidQuickSelection(SourceBox) is { } srcFocused ? (srcFocused, false) : null;
        return null;
    }

    async void OnQuickInsightsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        await SafeUi.Guard(() => OpenCardForTextAsync(vm));
    }

    void OnSpeakForcePressed(object? sender, PointerPressedEventArgs e)
    {
        if (isClosed || !SpeakButton.IsEnabled || DataContext is not QuickTranslateViewModel { CanSpeak: true } vm) return;
        if (!ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers)) return;
        if (!e.GetCurrentPoint(SpeakButton).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        vm.Speak?.ForceToggleCommand.Execute(null);
    }

    void OnOpenModelSettings(object? sender, RoutedEventArgs e)
    {
        var vm = DataContext as QuickTranslateViewModel;
        ModelButton.Flyout?.Hide();
        vm?.OpenQuickTranslateSettingsCommand.Execute(null);
    }

    void ApplySourceCollapsedHeight(bool collapsed)
    {
        SourceBox.MaxHeight = collapsed ? 36 : 126;
        ScrollViewer.SetVerticalScrollBarVisibility(SourceBox,
            collapsed ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);
    }

    void UpdatePresetBarLayout()
    {
        if (isClosed) return;
        var gridWidth = PresetBarGrid.Bounds.Width;
        var tierWidth = TierTrack.Bounds.Width;
        if (gridWidth <= 0 || tierWidth <= 0) return;

        var usedWidth =
            PresetLabelText.Bounds.Width + PresetLabelText.Margin.Left + PresetLabelText.Margin.Right +
            PresetCombo.Bounds.Width + PresetCombo.Margin.Left + PresetCombo.Margin.Right +
            tierWidth + TierTrack.Margin.Left + TierTrack.Margin.Right;
        var remainingWidth = gridWidth - usedWidth;

        if (remainingWidth < 120)
        {
            Grid.SetRow(ModelButton, 1);
            Grid.SetColumn(ModelButton, 0);
            Grid.SetColumnSpan(ModelButton, 4);
            ModelButton.HorizontalAlignment = HorizontalAlignment.Right;
            ModelButton.Margin = new Thickness(0, 4, 0, 0);
            ModelLabelText.MaxWidth = 320;
        }
        else
        {
            Grid.SetRow(ModelButton, 0);
            Grid.SetColumn(ModelButton, 2);
            Grid.SetColumnSpan(ModelButton, 1);
            ModelButton.HorizontalAlignment = HorizontalAlignment.Right;
            ModelButton.Margin = new Thickness(8, 0, 0, 0);
            ModelLabelText.MaxWidth = 170;
        }
    }

    void UpdateStatusLayout()
    {
        if (isClosed || DataContext is not QuickTranslateViewModel vm) return;

        var status = vm.Status ?? "";
        var promote = false;
        if (!string.IsNullOrEmpty(status))
        {
            if (vm.IsError)
            {
                promote = true;
            }
            else if (FooterRow1Grid.Bounds.Width > 0)
            {
                var availableRow1Width = FooterRow1Grid.Bounds.Width - FooterButtonsPanel.Bounds.Width - 16;
                var typeface = new Typeface(StatusText.FontFamily, StatusText.FontStyle, StatusText.FontWeight);
                var formatted = new FormattedText(
                    status,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    StatusText.FontSize,
                    Brushes.Black);
                var measuredWidth = formatted.Width;
                if (vm.HasStatusSettingsTab && StatusSettingsButton.Bounds.Width > 0)
                    measuredWidth += StatusSettingsButton.Bounds.Width + 6;
                if (vm.ShowUndoContextInStatus && UndoContextLinkButton.Bounds.Width > 0)
                    measuredWidth += UndoContextLinkButton.Bounds.Width + 6;
                if (measuredWidth > availableRow1Width)
                    promote = true;
            }
        }

        if (promote)
        {
            Grid.SetRow(StatusArea, 0);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 2);
            StatusArea.Margin = new Thickness(0, 0, 0, 6);
            StatusText.TextWrapping = TextWrapping.Wrap;
            StatusText.TextTrimming = TextTrimming.None;
        }
        else
        {
            Grid.SetRow(StatusArea, 1);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 1);
            StatusArea.Margin = new Thickness(0, 0, 8, 0);
            StatusText.TextWrapping = TextWrapping.NoWrap;
            StatusText.TextTrimming = TextTrimming.CharacterEllipsis;
        }
    }

    void OnStatusSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        vm.OpenSettingsForErrorCommand.Execute(null);
    }

    void OnStatusReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (StatusText.SelectionStart != StatusText.SelectionEnd) return;
        if (DataContext is not QuickTranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        e.Handled = true;
        vm.OpenSettingsForErrorCommand.Execute(null);
    }

    void ScheduleDeactivationCheck()
    {
        var gen = ++deactivationGen;
        _ = HandleDeactivatedAsync(gen);
    }

    async Task HandleDeactivatedAsync(int gen)
    {
        if (isClosed || !hasBeenActivated || !IsVisible) return;
        await Task.Delay(80);
        if (gen != deactivationGen || isClosed || !hasBeenActivated || !IsVisible || IsActive) return;
        if (IsAnyDropDownOpen || InsightCard.IsPointerOverCard) return;
        if (DataContext is QuickTranslateViewModel vm && (vm.IsInserting || vm.IsPinned)) return;
        Close();
    }

    void ScheduleInitialFocus()
    {
        ApplyInitialFocus();
        if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
        {
            // Re-apply after activation/layout so Enter pastes instead of typing into SourceBox,
            // without stealing focus if the user already interacted with SourceBox or a picker.
            Dispatcher.UIThread.Post(() =>
            {
                if (isClosed || !IsVisible || userInteractedWithSource) return;
                if (SourceBox.IsKeyboardFocusWithin || OutputBox.IsKeyboardFocusWithin || IsAnyDropDownOpen) return;
                if (!string.IsNullOrWhiteSpace(vm.SourceText))
                    Focus();
            }, DispatcherPriority.Background);
        }
    }

    void ApplyInitialFocus()
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (string.IsNullOrWhiteSpace(vm.SourceText))
            SourceBox.Focus();
        else
            Focus();
    }

    void OnComboDropDownClosed(object? sender, EventArgs e)
    {
        if (IsActive)
        {
            if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
                Focus();
            return;
        }
        ScheduleDeactivationCheck();
    }

    void OnFlyoutClosed(object? sender, EventArgs e)
    {
        if (!IsActive)
            ScheduleDeactivationCheck();
    }

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            UpdatePresetBarLayout();
        if (LinuxSession.IsNativeWayland) return; // the KWin script and the GNOME extension do this
        if (!e.HeightChanged) return;
        if (InsightCard.IsPreviewing)
        {
            resizedDuringPreview = true; // the window must not move under the mouse
            return;
        }
        if (!placedAboveCursor && e.NewSize.Height <= e.PreviousSize.Height) return;
        MoveToFit(e.NewSize);
    }

    /// <summary>A popup resized by the user or by a Linux window manager no longer grows with its content, and the
    /// output row gets only what the other rows leave: without a minimum it shrinks to nothing and the footer ends up
    /// below the window. The popup gets its height back when the content no longer needs more.</summary>
    void KeepOutputVisible()
    {
        if (SizeToContent != SizeToContent.Manual) return;
        var otherRows = PopupGrid.RowDefinitions.Where(row => row.Height.IsAuto).Sum(row => row.ActualHeight);
        var border = PopupBorder.BorderThickness.Top + PopupBorder.BorderThickness.Bottom;
        var needed = Math.Min(Math.Ceiling(otherRows + MinOutputHeight + border), MaxHeight);
        if (needed == neededHeight) return;
        if (Math.Abs(Height - neededHeight) >= 1) heightBeforeGrowth = null; // resized from outside since then
        neededHeight = needed;
        MinHeight = needed;
        if (needed - Height >= 1)
        {
            heightBeforeGrowth ??= Height;
            Height = needed;
        }
        else if (heightBeforeGrowth is { } previous)
        {
            Height = Math.Max(previous, needed);
            if (previous >= needed) heightBeforeGrowth = null;
        }
    }

    void LimitHeightTo(Screen screen) => // a taller popup would hide its footer
        MaxHeight = Math.Min(MaxPopupHeight, screen.WorkingArea.Height / (screen.Scaling > 0 ? screen.Scaling : 1.0));

    /// <summary>Keeps a window of this size on the screen, next to the cursor it was opened at.</summary>
    void MoveToFit(Size size)
    {
        if (!IsVisible) return;
        if (userResized && Math.Abs(size.Height - MinHeight) >= 1) return; // the size is the user's choice
        var screen = (anchorCursor is { } c ? Screens.ScreenFromPoint(c) : null) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        LimitHeightTo(screen);
        var popupWidth = (int)Math.Ceiling((size.Width > 0 ? size.Width : Width) * scaling);
        var popupHeight = (int)Math.Ceiling(Math.Min(size.Height, MaxHeight) * scaling);
        var x = Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - popupWidth));
        int y;

        if (anchorCursor is { } cursor)
        {
            var pad = (int)(12 * scaling);
            if (placedAboveCursor)
            {
                y = cursor.Y - popupHeight - pad;
            }
            else if (Position.Y + popupHeight > area.Bottom && cursor.Y - popupHeight - pad >= area.Y)
            {
                placedAboveCursor = true;
                y = cursor.Y - popupHeight - pad;
            }
            else
            {
                y = Position.Y;
            }
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        }
        else
        {
            y = Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        }

        if (x != Position.X || y != Position.Y)
            Position = new PixelPoint(x, y);
    }

    /// <summary>
    /// Asks to be moved next to the pointer via the desktop bridge once the window is shown (native Wayland only).
    /// The window stays fully transparent until it is placed (or a short deadline passes), so the user never sees
    /// it appear centered and then jump.
    /// </summary>
    internal void RequestShellPlacementNearPointer()
    {
        shellPlacementPending = true;
        Opacity = 0;
    }

    async Task PlaceNearPointerViaShellAsync()
    {
        // Safety net: whatever happens below, the popup becomes visible again.
        DispatcherTimer.RunOnce(
            RestoreOpacityAfterShellPlacement, ShellPlacement.Deadline + TimeSpan.FromMilliseconds(500));
        try
        {
            await ShellPlacement.PlaceNearPointerAsync(ShellBridge, () => Title ?? "", () => isClosed);
        }
        catch (Exception)
        {
            // Optional integration; the window stays where the compositor put it (centered).
        }
        finally
        {
            RestoreOpacityAfterShellPlacement();
        }
    }

    void RestoreOpacityAfterShellPlacement()
    {
        if (!isClosed && Opacity < 1)
            Opacity = 1;
    }

    public void PositionNearCursor(PixelPoint cursor)
    {
        anchorCursor = cursor;
        var logicalWidth = Width > 0 ? Width : 600;
        var logicalHeight = Bounds.Height > 0 ? Bounds.Height : 280;
        placedAboveCursor = CursorPopupPositioner.PositionNearCursor(this, cursor, logicalWidth, logicalHeight);
    }

    void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (!ShouldStartWindowDrag(e.Source)) return;
        anchorCursor = null;
        BeginMoveDrag(e);
    }

    void OnResizeGripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        userResized = true;
        anchorCursor = null;
        if (Screens.ScreenFromWindow(this) is { } screen) LimitHeightTo(screen); // it may be on another screen now
        if (SizeToContent != SizeToContent.Manual)
        {
            var currentHeight = Bounds.Height > 0 ? Bounds.Height : Height;
            SizeToContent = SizeToContent.Manual;
            if (!double.IsNaN(currentHeight) && currentHeight >= MinHeight)
                Height = currentHeight;
            OutputScroll.MaxHeight = double.PositiveInfinity;
        }
        BeginResizeDrag(WindowEdge.SouthEast, e);
        e.Handled = true;
    }

    internal static bool ShouldStartWindowDrag(object? source) =>
        source is not Visual v ||
        (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<Button>(includeSelf: true) is null &&
         v.FindAncestorOfType<ToggleButton>(includeSelf: true) is null &&
         v.FindAncestorOfType<TextBox>(includeSelf: true) is null);

    async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            if (DataContext is not QuickTranslateViewModel vm) return;

            if (e.Key == Key.Escape && InsightCard.IsMenuOpen)
            {
                e.Handled = InsightCard.TryCloseWordInsightPopover(); // closes only the menu
                return;
            }

            // Let open dropdowns or flyouts handle Escape / Enter natively.
            if (IsAnyDropDownOpen) return;

            if (TextBoxUndo.TryHandleKey(OutputBox, e))
            {
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && vm.InsightPick is not null)
            {
                e.Handled = true;
                vm.CancelInsightPick(); // the first Escape must not close the window
                return;
            }

            var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            if (OperatingSystem.IsMacOS() && e.Key == Key.W &&
                ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                !shift && !ShortcutPlatform.HasDisallowedExtraModifiers(e.KeyModifiers))
            {
                e.Handled = true;
                Close();
                return;
            }

            // Ctrl+I with a selection in a text box looks that phrase up, whether the card is open or not.
            var isPhraseShortcut = e.Key == Key.I && ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                                   GetFocusedQuickSelection() is not null;
            if (!isPhraseShortcut &&
                InsightCard.HandlePopoverKeyDown(e.Key, e.KeyModifiers, InsightCard.HasKeyboardFocus, e.Source))
            {
                e.Handled = true;
                return;
            }
            // Enter on a button of the card presses that button and never pastes the translation.
            if (e.Key == Key.Enter && !ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) && InsightCard.HasKeyboardFocus)
                return;

            var shortcut = MapShortcutKey(e.Key);
            if (shortcut == ShortcutKey.None) return;

            var allowBareEnter = CanBareEnterSubmit(e.Source);

            if (shortcut == ShortcutKey.I &&
                ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                !shift &&
                !ShortcutPlatform.HasDisallowedExtraModifiers(e.KeyModifiers))
            {
                e.Handled = true;
                if (GetFocusedQuickSelection() is { } sel)
                {
                    await OpenCardForPhraseAsync(sel.Phrase, sel.FromOutput);
                    return;
                }
                await OpenCardForTextAsync(vm);
                return;
            }

            if (vm.WillHandleShortcut(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
            if (await vm.HandleShortcutAsync(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Log.Error("a keyboard shortcut failed", ex);
        }
    }

    bool CanBareEnterSubmit(object? source) =>
        !ContextBox.IsKeyboardFocusWithin &&
        !SourceBox.IsKeyboardFocusWithin &&
        !OutputBox.IsKeyboardFocusWithin &&
        (source is not Visual v ||
         (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
          v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
          v.FindAncestorOfType<Button>(includeSelf: true) is null &&
          v.FindAncestorOfType<ToggleButton>(includeSelf: true) is null));

    static ShortcutKey MapShortcutKey(Key key) => key switch
    {
        Key.Escape => ShortcutKey.Escape,
        Key.Enter => ShortcutKey.Enter,
        Key.C => ShortcutKey.C,
        Key.S => ShortcutKey.S,
        Key.O => ShortcutKey.O,
        Key.I => ShortcutKey.I,
        Key.K => ShortcutKey.K,
        Key.D0 or Key.NumPad0 => ShortcutKey.Digit0,
        Key.D1 or Key.NumPad1 => ShortcutKey.Digit1,
        Key.D2 or Key.NumPad2 => ShortcutKey.Digit2,
        Key.D3 or Key.NumPad3 => ShortcutKey.Digit3,
        _ => ShortcutKey.None,
    };
}
