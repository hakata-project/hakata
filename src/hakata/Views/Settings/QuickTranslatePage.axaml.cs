using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.ViewModels;
using Material.Icons;

namespace Hakata.Views.Settings;

public partial class QuickTranslatePage : UserControl
{
    bool isRecordingHotkey;
    bool recordButtonPressed;
    string? savedHotkeyText;
    SettingsViewModel? recordingVm;
    Window? subscribedWindow;

    internal bool IsRecordingHotkey => isRecordingHotkey;

    public QuickTranslatePage()
    {
        InitializeComponent();
        GlobalHotkeyBox.AddHandler(KeyDownEvent, OnHotkeyBoxKeyDown, RoutingStrategies.Tunnel);
        RecordHotkeyButton.AddHandler(PointerPressedEvent, (_, _) => recordButtonPressed = true, RoutingStrategies.Tunnel);
        RecordHotkeyButton.AddHandler(PointerReleasedEvent, (_, _) => recordButtonPressed = false, RoutingStrategies.Tunnel);
        RecordHotkeyButton.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            recordButtonPressed = false;
            if (!isRecordingHotkey) return;
            if (GlobalHotkeyBox.IsFocused || GlobalHotkeyBox.IsKeyboardFocusWithin) return;
            // Dragging off the Cancel button releases pointer capture while keeping focus on the button;
            // restore focus to GlobalHotkeyBox so recording stays responsive to chords and Escape.
            if (RecordHotkeyButton.IsFocused || RecordHotkeyButton.IsKeyboardFocusWithin)
            {
                if (!RecordHotkeyButton.IsPointerOver)
                    GlobalHotkeyBox.Focus();
            }
            else
            {
                StopRecording(restorePrevious: true);
            }
        }, RoutingStrategies.Tunnel);
        RecordHotkeyButton.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (isRecordingHotkey && (e.Key == Key.Escape || e.PhysicalKey == PhysicalKey.Escape))
            {
                e.Handled = true;
                StopRecording(restorePrevious: true);
            }
        }, RoutingStrategies.Tunnel);
        RecordHotkeyButton.LostFocus += (_, _) =>
        {
            if (isRecordingHotkey && !GlobalHotkeyBox.IsFocused && !GlobalHotkeyBox.IsKeyboardFocusWithin)
                StopRecording(restorePrevious: true);
        };
        GlobalHotkeyBox.LostFocus += (_, _) =>
        {
            if (isRecordingHotkey && !recordButtonPressed &&
                !RecordHotkeyButton.IsFocused && !RecordHotkeyButton.IsKeyboardFocusWithin)
                StopRecording(restorePrevious: true);
            else if (!isRecordingHotkey && DataContext is SettingsViewModel vm)
                vm.CommitGlobalHotkeyDisplay();
        };
        AttachedToVisualTree += (_, _) => AttachWindowActivation();
        DetachedFromVisualTree += (_, _) =>
        {
            DetachWindowActivation();
            if (isRecordingHotkey)
                StopRecording(restorePrevious: true);
        };
        Loc.SubscribeWeak(this, static p => p.RefreshHotkeyLabels());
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
        var isMacOs = (DataContext as SettingsViewModel)?.IsMacOs ?? OperatingSystem.IsMacOS();
        GlobalHotkeyBox.PlaceholderText = isRecordingHotkey
            ? Loc.T("Settings_Display_Shortcut_Recording")
            : Loc.T(isMacOs ? "Settings_Display_Shortcut_Placeholder_MacOs" : "Settings_Display_Shortcut_Placeholder");
        RecordHotkeyButton.Label = isRecordingHotkey
            ? Loc.T("Common_Cancel")
            : Loc.T("Settings_Display_Shortcut_Record");
    }

    void OnRecordHotkeyClick(object? sender, RoutedEventArgs e)
    {
        recordButtonPressed = false;
        if (isRecordingHotkey)
        {
            StopRecording(restorePrevious: true);
            return;
        }
        StartRecording();
    }

    void StartRecording()
    {
        isRecordingHotkey = true;
        if (DataContext is SettingsViewModel vm)
        {
            recordingVm = vm;
            savedHotkeyText = vm.GlobalHotkey;
            vm.SuspendGlobalHotkey();
        }
        else
        {
            savedHotkeyText = GlobalHotkeyBox.Text;
        }
        GlobalHotkeyBox.IsReadOnly = true;
        GlobalHotkeyBox.Text = "";
        GlobalHotkeyBox.PlaceholderText = Loc.T("Settings_Display_Shortcut_Recording");
        RecordHotkeyButton.Icon = MaterialIconKind.Stop;
        RecordHotkeyButton.Label = Loc.T("Common_Cancel");
        GlobalHotkeyBox.Focus();
    }

    void StopRecording(bool restorePrevious)
    {
        var wasRecording = isRecordingHotkey;
        var vm = recordingVm ?? DataContext as SettingsViewModel;
        var isMacOs = vm?.IsMacOs ?? OperatingSystem.IsMacOS();
        isRecordingHotkey = false;
        GlobalHotkeyBox.IsReadOnly = false;
        GlobalHotkeyBox.PlaceholderText = Loc.T(isMacOs
            ? "Settings_Display_Shortcut_Placeholder_MacOs"
            : "Settings_Display_Shortcut_Placeholder");
        RecordHotkeyButton.Icon = MaterialIconKind.KeyboardOutline;
        RecordHotkeyButton.Label = Loc.T("Settings_Display_Shortcut_Record");
        if (restorePrevious && savedHotkeyText is not null)
        {
            if (vm is not null)
                vm.GlobalHotkey = savedHotkeyText;
            else
                GlobalHotkeyBox.Text = savedHotkeyText;
        }
        savedHotkeyText = null;
        recordingVm = null;
        if (wasRecording)
            vm?.ResumeGlobalHotkey();
    }

    void OnHotkeyBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (!isRecordingHotkey) return;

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
            vm.GlobalHotkey = canonical;
        else
            GlobalHotkeyBox.Text = canonical;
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
