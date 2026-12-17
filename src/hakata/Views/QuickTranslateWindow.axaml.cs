using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class QuickTranslateWindow : Window
{
    public QuickTranslateWindow() : this(null!) { }

    public QuickTranslateWindow(QuickTranslateViewModel viewModel)
    {
        InitializeComponent();
        if (viewModel is null) return;

        DataContext = viewModel;

        void OnCloseRequested(object? sender, EventArgs e) => Close();
        void OnTriggerLoaded(object? sender, EventArgs e) => ScheduleInitialFocus();
        void OnSourceFocusRequested(object? sender, EventArgs e) => SourceBox.Focus();

        viewModel.CloseRequested += OnCloseRequested;
        viewModel.TriggerLoaded += OnTriggerLoaded;
        viewModel.SourceFocusRequested += OnSourceFocusRequested;
        Closed += (_, _) =>
        {
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.TriggerLoaded -= OnTriggerLoaded;
            viewModel.SourceFocusRequested -= OnSourceFocusRequested;
            viewModel.Dispose();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        SourceLangCombo.DropDownClosed += OnComboDropDownClosed;
        TargetLangCombo.DropDownClosed += OnComboDropDownClosed;
        PresetCombo.DropDownClosed += OnComboDropDownClosed;
        SizeChanged += OnWindowSizeChanged;

        Opened += (_, _) => ScheduleInitialFocus();
    }

    void ScheduleInitialFocus()
    {
        ApplyInitialFocus();
        if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
        {
            // Re-apply after activation/layout so Enter pastes instead of typing into SourceBox.
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible && !string.IsNullOrWhiteSpace(vm.SourceText))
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
        if (!IsVisible || !e.HeightChanged || e.NewSize.Height <= e.PreviousSize.Height) return;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling((e.NewSize.Width > 0 ? e.NewSize.Width : Width) * scaling);
        var popupHeight = (int)Math.Ceiling(e.NewSize.Height * scaling);
        var x = Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - popupWidth));
        var y = Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        if (x != Position.X || y != Position.Y)
            Position = new PixelPoint(x, y);
    }

    public void PositionNearCursor(PixelPoint cursor)
    {
        var screen = Screens.ScreenFromPoint(cursor) ?? Screens.Primary;
        if (screen is null)
        {
            Position = new PixelPoint(cursor.X + 12, cursor.Y + 18);
            return;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling((Width > 0 ? Width : 480) * scaling);
        var popupHeight = (int)Math.Ceiling(280 * scaling);

        var x = cursor.X + (int)(12 * scaling);
        var y = cursor.Y + (int)(18 * scaling);

        if (x + popupWidth > area.Right)
            x = Math.Max(area.X, area.Right - popupWidth - (int)(12 * scaling));
        if (y + popupHeight > area.Bottom)
            y = Math.Max(area.Y, cursor.Y - popupHeight - (int)(12 * scaling));

        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - popupWidth));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        Position = new PixelPoint(x, y);
    }

    void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (!ShouldStartWindowDrag(e.Source)) return;
        BeginMoveDrag(e);
    }

    internal static bool ShouldStartWindowDrag(object? source) =>
        source is not Visual v ||
        (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<Button>(includeSelf: true) is null &&
         v.FindAncestorOfType<TextBox>(includeSelf: true) is null);

    void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;

        // Let open dropdowns handle Escape / Enter natively.
        if (SourceLangCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen || PresetCombo.IsDropDownOpen) return;

        if (e.Key == Key.Escape)
        {
            vm.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Enter)
        {
            _ = SafeUi.Guard(vm.TranslateAsync);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter &&
            e.KeyModifiers == KeyModifiers.None &&
            vm.CanInsert &&
            !SourceBox.IsKeyboardFocusWithin &&
            (e.Source is not Visual v ||
             (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
              v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
              v.FindAncestorOfType<Button>(includeSelf: true) is null)))
        {
            vm.InsertCommand.Execute(null);
            e.Handled = true;
        }
    }
}
