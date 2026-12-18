using System;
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
    bool hasBeenActivated;
    bool isClosed;
    bool userInteractedWithSource;
    bool hasStartedStreaming;
    bool userResized;
    PixelPoint? anchorCursor;
    bool placedAboveCursor;

    public QuickTranslateWindow() : this(null!) { }

    public QuickTranslateWindow(QuickTranslateViewModel viewModel)
    {
        InitializeComponent();
        if (viewModel is null) return;

        DataContext = viewModel;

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
            hasStartedStreaming = false;
            ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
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
            else if (e.PropertyName == nameof(QuickTranslateViewModel.OutputText) && viewModel.IsBusy)
            {
                if (!string.IsNullOrEmpty(viewModel.OutputText))
                    hasStartedStreaming = true;
                ScrollOutputToEndIfPinned();
            }
        }

        viewModel.CloseRequested += OnCloseRequested;
        viewModel.ActivateRequested += OnActivateRequested;
        viewModel.TriggerLoaded += OnTriggerLoaded;
        viewModel.SourceFocusRequested += OnSourceFocusRequested;
        viewModel.PropertyChanged += OnVmPropertyChanged;
        Closed += (_, _) =>
        {
            isClosed = true;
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
        StatusText.AddHandler(PointerPressedEvent, OnStatusPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

        SourceLangCombo.DropDownClosed += OnComboDropDownClosed;
        TargetLangCombo.DropDownClosed += OnComboDropDownClosed;
        PresetCombo.DropDownClosed += OnComboDropDownClosed;
        SizeChanged += OnWindowSizeChanged;

        Opened += (_, _) => ScheduleInitialFocus();
        Activated += (_, _) => hasBeenActivated = true;
        Deactivated += (_, _) => _ = HandleDeactivatedAsync();
    }

    bool IsAnyDropDownOpen =>
        SourceLangCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen ||
        PresetCombo.IsDropDownOpen || ModelButton.Flyout?.IsOpen == true;

    void OnModelButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is QuickTranslateViewModel vm)
            vm.LoadModelMenu();
    }

    void OnModelPicked(object? sender, RoutedEventArgs e)
    {
        var vm = DataContext as QuickTranslateViewModel;
        var choice = (sender as Button)?.CommandParameter as QuickModelChoice;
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

    void ApplySourceCollapsedHeight(bool collapsed) =>
        SourceBox.MaxHeight = collapsed ? 44 : 130;

    void ScrollOutputToEndIfPinned()
    {
        var maxOffset = Math.Max(0, OutputScroll.Extent.Height - OutputScroll.Viewport.Height);
        if (maxOffset - OutputScroll.Offset.Y <= 36)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!isClosed)
                    OutputScroll.ScrollToEnd();
            }, DispatcherPriority.Background);
        }
    }

    void OnStatusPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        e.Handled = true;
        vm.OpenSettingsForErrorCommand.Execute(null);
    }

    async Task HandleDeactivatedAsync()
    {
        if (isClosed || !hasBeenActivated || !IsVisible) return;
        await Task.Delay(60);
        if (isClosed || !hasBeenActivated || !IsVisible || IsActive) return;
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
        if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
            Focus();
    }

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || userResized || !e.HeightChanged || e.NewSize.Height <= e.PreviousSize.Height) return;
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
            else if (!hasStartedStreaming && Position.Y + popupHeight > area.Bottom && cursor.Y - popupHeight - pad >= area.Y)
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
        placedAboveCursor = false;

        var screen = Screens.ScreenFromPoint(cursor) ?? Screens.Primary;
        if (screen is null)
        {
            Position = new PixelPoint(cursor.X + 12, cursor.Y + 18);
            return;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling((Width > 0 ? Width : 600) * scaling);
        var popupHeight = (int)Math.Ceiling((Bounds.Height > 0 ? Bounds.Height : 280) * scaling);

        var x = cursor.X + (int)(12 * scaling);
        var y = cursor.Y + (int)(18 * scaling);

        if (x + popupWidth > area.Right)
            x = Math.Max(area.X, area.Right - popupWidth - (int)(12 * scaling));
        if (y + popupHeight > area.Bottom)
        {
            placedAboveCursor = true;
            y = Math.Max(area.Y, cursor.Y - popupHeight - (int)(12 * scaling));
        }

        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - popupWidth));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        Position = new PixelPoint(x, y);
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

    void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;

        // Let open dropdowns or flyouts handle Escape / Enter natively.
        if (IsAnyDropDownOpen) return;

        if (e.Key == Key.Escape)
        {
            vm.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }

        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (alt || meta) return;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrl && !shift && e.Key == Key.Enter)
        {
            _ = SafeUi.Guard(vm.TranslateAsync);
            e.Handled = true;
            return;
        }

        if (ctrl && shift && e.Key == Key.C)
        {
            if (vm.HasOutput)
                vm.CopyCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && shift && e.Key == Key.S)
        {
            if (vm.CanSwap)
                vm.SwapCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && e.Key == Key.O)
        {
            if (vm.CanOpenInMain)
                vm.OpenInMainCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && (e.Key == Key.D0 || e.Key == Key.NumPad0))
        {
            if (vm.HasQuickModelOverride)
                vm.SelectQuickModelTierCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && (e.Key == Key.D1 || e.Key == Key.NumPad1))
        {
            vm.SelectBasicTierCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && (e.Key == Key.D2 || e.Key == Key.NumPad2))
        {
            vm.SelectStandardTierCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && (e.Key == Key.D3 || e.Key == Key.NumPad3))
        {
            vm.SelectBestTierCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter &&
            e.KeyModifiers == KeyModifiers.None &&
            !SourceBox.IsKeyboardFocusWithin &&
            !OutputBox.IsKeyboardFocusWithin &&
            (e.Source is not Visual v ||
             (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
              v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
              v.FindAncestorOfType<Button>(includeSelf: true) is null &&
              v.FindAncestorOfType<ToggleButton>(includeSelf: true) is null)))
        {
            if (vm.CanInsert)
            {
                vm.InsertCommand.Execute(null);
                e.Handled = true;
            }
            else if (vm.HasOutput)
            {
                vm.CopyCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
