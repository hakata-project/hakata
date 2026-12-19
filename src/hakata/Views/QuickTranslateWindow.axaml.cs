using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class QuickTranslateWindow : Window
{
    readonly AutoScrollPin outputScrollPin;
    bool hasBeenActivated;
    bool isClosed;
    bool userInteractedWithSource;
    bool userResized;
    PixelPoint? anchorCursor;
    bool placedAboveCursor;
    int deactivationGen;

    public QuickTranslateWindow() : this(null!) { }

    public QuickTranslateWindow(QuickTranslateViewModel viewModel)
    {
        InitializeComponent();
        outputScrollPin = new AutoScrollPin(OutputScroll, threshold: 36, postToBackground: true, canScroll: () => !isClosed);
        if (viewModel is null) return;

        DataContext = viewModel;
        ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
        ApplyErrorStatusLayout(viewModel.IsError);

        void OnCloseRequested(object? sender, EventArgs e) => Close();
        void OnActivateRequested(object? sender, EventArgs e)
        {
            if (isClosed) return;
            if (!IsVisible) Show();
            Activate();
        }
        void OnTriggerLoaded(object? sender, EventArgs e)
        {
            userInteractedWithSource = false;
            outputScrollPin.Reset();
            ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            ApplyErrorStatusLayout(viewModel.IsError);
            ScheduleInitialFocus();
        }
        void OnSourceFocusRequested(object? sender, EventArgs e)
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
            SourceBox.Focus();
        }
        void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (isClosed) return;
            if (e.PropertyName == nameof(QuickTranslateViewModel.IsSourceCollapsed))
            {
                ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsError))
            {
                ApplyErrorStatusLayout(viewModel.IsError);
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsBusy) && viewModel.IsBusy)
            {
                outputScrollPin.Reset();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.OutputText) && viewModel.IsBusy)
            {
                outputScrollPin.ScrollToEndIfPinned();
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
        TrackFlyout(SourceBox.ContextFlyout);
        TrackFlyout(OutputBox.ContextFlyout);
        TrackFlyout(OutputTranslit.ContextFlyout);
        TrackFlyout(StatusText.ContextFlyout);
        SourceBox.PropertyChanged += OnControlFlyoutChanged;
        OutputBox.PropertyChanged += OnControlFlyoutChanged;
        OutputTranslit.PropertyChanged += OnControlFlyoutChanged;
        StatusText.PropertyChanged += OnControlFlyoutChanged;

        viewModel.CloseRequested += OnCloseRequested;
        viewModel.ActivateRequested += OnActivateRequested;
        viewModel.TriggerLoaded += OnTriggerLoaded;
        viewModel.SourceFocusRequested += OnSourceFocusRequested;
        viewModel.PropertyChanged += OnVmPropertyChanged;
        Closed += (_, _) =>
        {
            isClosed = true;
            outputScrollPin.Detach();
            SourceLangCombo.DropDownClosed -= OnComboDropDownClosed;
            TargetLangCombo.DropDownClosed -= OnComboDropDownClosed;
            PresetCombo.DropDownClosed -= OnComboDropDownClosed;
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
            viewModel.PropertyChanged -= OnVmPropertyChanged;
            viewModel.Dispose();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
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
        StatusText.AddHandler(PointerReleasedEvent, OnStatusReleased, RoutingStrategies.Bubble, handledEventsToo: true);

        SourceLangCombo.DropDownClosed += OnComboDropDownClosed;
        TargetLangCombo.DropDownClosed += OnComboDropDownClosed;
        PresetCombo.DropDownClosed += OnComboDropDownClosed;
        SizeChanged += OnWindowSizeChanged;

        Opened += (_, _) => ScheduleInitialFocus();
        Activated += (_, _) =>
        {
            hasBeenActivated = true;
            deactivationGen++;
        };
        Deactivated += (_, _) => ScheduleDeactivationCheck();
    }

    bool IsAnyDropDownOpen =>
        SourceLangCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen ||
        PresetCombo.IsDropDownOpen || ModelButton.Flyout?.IsOpen == true ||
        SourceBox.ContextFlyout?.IsOpen == true || OutputBox.ContextFlyout?.IsOpen == true ||
        OutputTranslit.ContextFlyout?.IsOpen == true || StatusText.ContextFlyout?.IsOpen == true;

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

    void ApplyErrorStatusLayout(bool isError)
    {
        if (isError)
        {
            Grid.SetRow(StatusArea, 0);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 2);
            StatusArea.Margin = new Thickness(0, 0, 0, 6);
            StatusText.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
            StatusText.TextTrimming = Avalonia.Media.TextTrimming.None;
        }
        else
        {
            Grid.SetRow(StatusArea, 1);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 1);
            StatusArea.Margin = new Thickness(0, 0, 8, 0);
            StatusText.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            StatusText.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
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
        if (IsAnyDropDownOpen) return;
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
        if (!IsVisible || userResized || !e.HeightChanged) return;
        if (!placedAboveCursor && e.NewSize.Height <= e.PreviousSize.Height) return;
        var screen = (anchorCursor is { } c ? Screens.ScreenFromPoint(c) : null) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling((e.NewSize.Width > 0 ? e.NewSize.Width : Width) * scaling);
        var popupHeight = (int)Math.Ceiling(e.NewSize.Height * scaling);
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

            // Let open dropdowns or flyouts handle Escape / Enter natively.
            if (IsAnyDropDownOpen) return;

            var shortcut = MapShortcutKey(e.Key);
            if (shortcut == ShortcutKey.None) return;

            var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var allowBareEnter = CanBareEnterSubmit(e.Source);

            if (vm.WillHandleShortcut(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
            if (await vm.HandleShortcutAsync(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
    }

    bool CanBareEnterSubmit(object? source) =>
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
        Key.D0 or Key.NumPad0 => ShortcutKey.Digit0,
        Key.D1 or Key.NumPad1 => ShortcutKey.Digit1,
        Key.D2 or Key.NumPad2 => ShortcutKey.Digit2,
        Key.D3 or Key.NumPad3 => ShortcutKey.Digit3,
        _ => ShortcutKey.None,
    };
}
