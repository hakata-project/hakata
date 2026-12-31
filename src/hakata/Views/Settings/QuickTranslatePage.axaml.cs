using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.ViewModels;
using Material.Icons;

namespace Hakata.Views.Settings;

public partial class QuickTranslatePage : UserControl
{
    /// <summary>A hotkey on this page: the box that shows it, its record button and the setting behind them.</summary>
    sealed record HotkeyField(
        TextBox Box,
        IconButton RecordButton,
        Func<SettingsViewModel, string> Get,
        Action<SettingsViewModel, string> Set,
        bool CanType,
        Func<bool, string> PlaceholderKey);

    readonly HotkeyField globalField;
    readonly HotkeyField contextField;
    HotkeyField? recording;
    HotkeyField? pressedField;
    string? savedHotkeyText;
    SettingsViewModel? recordingVm;
    Window? subscribedWindow;

    internal bool IsRecordingHotkey => recording is not null;

    public QuickTranslatePage()
    {
        InitializeComponent();
        globalField = new HotkeyField(GlobalHotkeyBox, RecordHotkeyButton,
            vm => vm.GlobalHotkey, (vm, hotkey) => vm.GlobalHotkey = hotkey, CanType: true,
            isMacOs => isMacOs ? "Settings_Display_Shortcut_Placeholder_MacOs" : "Settings_Display_Shortcut_Placeholder");
        contextField = new HotkeyField(ContextHotkeyBox, RecordContextHotkeyButton,
            vm => vm.ContextHotkey, (vm, hotkey) => vm.ContextHotkey = hotkey, CanType: false,
            _ => "Settings_Display_ContextShortcut_Off");
        AttachRecorder(globalField);
        AttachRecorder(contextField);
        GlobalHotkeyBox.LostFocus += (_, _) =>
        {
            if (recording != globalField && DataContext is SettingsViewModel vm)
                vm.CommitGlobalHotkeyDisplay();
        };
        ContextHotkeyBox.LostFocus += (_, _) =>
        {
            if (recording != contextField && DataContext is SettingsViewModel vm)
                vm.CommitContextHotkeyDisplay();
        };
        AttachedToVisualTree += (_, _) => AttachWindowActivation();
        DetachedFromVisualTree += (_, _) =>
        {
            DetachWindowActivation();
            StopRecording(restorePrevious: true);
        };
        Loc.SubscribeWeak(this, static p => p.RefreshHotkeyLabels());
    }

    void AttachRecorder(HotkeyField field)
    {
        var (box, button) = (field.Box, field.RecordButton);
        box.AddHandler(KeyDownEvent, OnHotkeyBoxKeyDown, RoutingStrategies.Tunnel);
        button.AddHandler(PointerPressedEvent, (_, _) => pressedField = field, RoutingStrategies.Tunnel);
        button.AddHandler(PointerReleasedEvent, (_, _) => pressedField = null, RoutingStrategies.Tunnel);
        button.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            pressedField = null;
            if (recording != field) return;
            if (box.IsFocused || box.IsKeyboardFocusWithin) return;
            // Dragging off the Cancel button releases pointer capture while keeping focus on the button;
            // restore focus to the box so recording stays responsive to chords and Escape.
            if (button.IsFocused || button.IsKeyboardFocusWithin)
            {
                if (!button.IsPointerOver)
                    box.Focus();
            }
            else
            {
                StopRecording(restorePrevious: true);
            }
        }, RoutingStrategies.Tunnel);
        button.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (recording == field && (e.Key == Key.Escape || e.PhysicalKey == PhysicalKey.Escape))
            {
                e.Handled = true;
                StopRecording(restorePrevious: true);
            }
        }, RoutingStrategies.Tunnel);
        button.LostFocus += (_, _) =>
        {
            if (recording == field && !box.IsFocused && !box.IsKeyboardFocusWithin)
                StopRecording(restorePrevious: true);
        };
        box.LostFocus += (_, _) =>
        {
            if (recording == field && pressedField != field && !button.IsFocused && !button.IsKeyboardFocusWithin)
                StopRecording(restorePrevious: true);
        };
    }

    void AttachWindowActivation()
    {
        var win = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(subscribedWindow, win))
            return;
        DetachWindowActivation();
        if (win is not null)
        {
            subscribedWindow = win;
            win.Activated += OnHostWindowActivated;
            if (DataContext is SettingsViewModel { IsMacOs: true } vm)
                vm.RefreshPermissionsCommand.Execute(null);
        }
    }

    void DetachWindowActivation()
    {
        if (subscribedWindow is null)
            return;
        subscribedWindow.Activated -= OnHostWindowActivated;
        subscribedWindow = null;
    }

    void OnHostWindowActivated(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel { IsMacOs: true } vm)
            vm.RefreshPermissionsCommand.Execute(null);
    }

    void RefreshHotkeyLabels()
    {
        RefreshLabels(globalField);
        RefreshLabels(contextField);
    }

    void RefreshLabels(HotkeyField field)
    {
        var isMacOs = (recordingVm ?? DataContext as SettingsViewModel)?.IsMacOs ?? OperatingSystem.IsMacOS();
        var isRecording = recording == field;
        field.Box.PlaceholderText = Loc.T(isRecording ? "Settings_Display_Shortcut_Recording" : field.PlaceholderKey(isMacOs));
        field.RecordButton.Label = Loc.T(isRecording ? "Common_Cancel" : "Settings_Display_Shortcut_Record");
        field.RecordButton.Icon = isRecording ? MaterialIconKind.Stop : MaterialIconKind.KeyboardOutline;
    }

    void OnRecordHotkeyClick(object? sender, RoutedEventArgs e) => ToggleRecording(globalField);
    void OnRecordContextHotkeyClick(object? sender, RoutedEventArgs e) => ToggleRecording(contextField);

    void ToggleRecording(HotkeyField field)
    {
        pressedField = null;
        if (recording == field)
        {
            StopRecording(restorePrevious: true);
            return;
        }
        StopRecording(restorePrevious: true);
        StartRecording(field);
    }

    void StartRecording(HotkeyField field)
    {
        recording = field;
        if (DataContext is SettingsViewModel vm)
        {
            recordingVm = vm;
            savedHotkeyText = field.Get(vm);
            vm.SuspendGlobalHotkey();
        }
        else
        {
            savedHotkeyText = field.Box.Text;
        }
        field.Box.IsReadOnly = true;
        field.Box.Text = "";
        RefreshLabels(field);
        field.Box.Focus();
    }

    void StopRecording(bool restorePrevious)
    {
        if (recording is not { } field) return;
        var vm = recordingVm ?? DataContext as SettingsViewModel;
        recording = null;
        field.Box.IsReadOnly = !field.CanType;
        RefreshLabels(field);
        if (restorePrevious && savedHotkeyText is not null)
        {
            if (vm is not null)
                field.Set(vm, savedHotkeyText);
            else
                field.Box.Text = savedHotkeyText;
        }
        savedHotkeyText = null;
        recordingVm = null;
        vm?.ResumeGlobalHotkey();
    }

    void OnHotkeyBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (recording is not { } field) return;

        e.Handled = true;
        if (e.Key == Key.Escape || e.PhysicalKey == PhysicalKey.Escape)
        {
            StopRecording(restorePrevious: true);
            return;
        }

        if (IsModifierKey(e.Key, e.PhysicalKey))
            return;

        if (!TryFormatAvaloniaHotkey(e.Key, e.KeyModifiers, out var canonical, e.PhysicalKey))
            return;

        savedHotkeyText = null;
        if (DataContext is SettingsViewModel vm)
            field.Set(vm, canonical);
        else
            field.Box.Text = canonical;
        StopRecording(restorePrevious: false);
    }

    static bool IsModifierKey(Key key, PhysicalKey physicalKey = PhysicalKey.None) =>
        key is
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin ||
        physicalKey is
            PhysicalKey.ControlLeft or PhysicalKey.ControlRight or
            PhysicalKey.AltLeft or PhysicalKey.AltRight or
            PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight or
            PhysicalKey.MetaLeft or PhysicalKey.MetaRight;

    internal static bool TryFormatAvaloniaHotkey(
        Key key,
        KeyModifiers modifiers,
        out string canonical,
        PhysicalKey physicalKey = PhysicalKey.None)
    {
        canonical = "";
        var mods = HotkeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) mods |= HotkeyModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Alt)) mods |= HotkeyModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Shift)) mods |= HotkeyModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Meta)) mods |= HotkeyModifiers.Win;
        if (mods == HotkeyModifiers.None) return false;

        var keyName = MapKeyName(key) ?? MapPhysicalKeyName(physicalKey);
        if (keyName is null) return false;

        var candidate = GlobalHotkeyParser.Format(mods, keyName);
        if (!GlobalHotkeyParser.TryParse(candidate, out var binding, out _) || binding is null)
            return false;

        canonical = binding.Canonical;
        return true;
    }

    static string? MapKeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ((char)('A' + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.F1 and <= Key.F24 => $"F{1 + (key - Key.F1)}",
        Key.Space => "Space",
        Key.Enter => "Enter",
        Key.Tab => "Tab",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.OemSemicolon => ";",
        Key.OemPlus => "=",
        Key.OemComma => ",",
        Key.OemMinus => "-",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemTilde => "`",
        _ => null,
    };

    static string? MapPhysicalKeyName(PhysicalKey key) => key switch
    {
        >= PhysicalKey.A and <= PhysicalKey.Z => ((char)('A' + (key - PhysicalKey.A))).ToString(),
        >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 => ((char)('0' + (key - PhysicalKey.Digit0))).ToString(),
        >= PhysicalKey.F1 and <= PhysicalKey.F24 => $"F{1 + (key - PhysicalKey.F1)}",
        PhysicalKey.Space => "Space",
        PhysicalKey.Enter => "Enter",
        PhysicalKey.Tab => "Tab",
        PhysicalKey.Insert => "Insert",
        PhysicalKey.Delete => "Delete",
        PhysicalKey.Home => "Home",
        PhysicalKey.End => "End",
        PhysicalKey.PageUp => "PageUp",
        PhysicalKey.PageDown => "PageDown",
        PhysicalKey.ArrowUp => "Up",
        PhysicalKey.ArrowDown => "Down",
        PhysicalKey.ArrowLeft => "Left",
        PhysicalKey.ArrowRight => "Right",
        PhysicalKey.Semicolon => ";",
        PhysicalKey.Equal => "=",
        PhysicalKey.Comma => ",",
        PhysicalKey.Minus => "-",
        PhysicalKey.Period => ".",
        PhysicalKey.Slash => "/",
        PhysicalKey.Backquote => "`",
        _ => null,
    };
}
