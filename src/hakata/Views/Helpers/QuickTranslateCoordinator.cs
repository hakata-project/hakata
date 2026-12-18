using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

/// <summary>Coordinates quick-translate popups, status toasts, clipboard/paste actions, and
/// secret-sensitivity checks on behalf of <see cref="MainWindow"/>.</summary>
internal sealed class QuickTranslateCoordinator
{
    readonly SettingsService settingsService;
    readonly GlobalHotkeyService? hotkeyService;
    readonly Func<QuickTranslateWindow>? createQuickTranslateWindow;
    readonly Func<IClipboard?> getClipboard;
    readonly Func<bool> isClosed;
    readonly Action<string, string, string, HistoryEntry?> openInMain;
    readonly Action<int?> openSettings;

    QuickTranslateWindow? quickPopup;
    QuickStatusToastWindow? quickToast;
    int quickTriggerGen;

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?> openInMain,
        Action<int?> openSettings)
    {
        this.settingsService = settingsService;
        this.hotkeyService = hotkeyService;
        this.createQuickTranslateWindow = createQuickTranslateWindow;
        this.getClipboard = getClipboard;
        this.isClosed = isClosed;
        this.openInMain = openInMain;
        this.openSettings = openSettings;
    }

    internal QuickTranslateWindow? QuickPopup => quickPopup;

    internal bool CanOpen =>
        !isClosed() &&
        createQuickTranslateWindow is not null &&
        Application.Current is not App { IsTransitioning: true };

    internal void CloseAll()
    {
        quickPopup?.Close();
        quickPopup = null;
        quickToast?.Close();
        quickToast = null;
    }

    internal async Task HandleTrayQuickTranslateAsync(bool fromClipboard)
    {
        if (!CanOpen || createQuickTranslateWindow is null) return;

        var gen = ++quickTriggerGen;
        quickPopup?.Close();
        var popup = createQuickTranslateWindow();
        if (popup.DataContext is not QuickTranslateViewModel vm)
        {
            popup.Close();
            return;
        }

        var showed = false;
        try
        {
            var text = "";
            if (fromClipboard && (getClipboard() ?? popup.Clipboard) is { } cb)
                text = (await GlobalHotkeyService.TryReadClipboardTextAsync(cb))?.Trim() ?? "";

            if (gen != quickTriggerGen || !CanOpen)
                return;

            var cursor = OperatingSystem.IsWindows() ? Win32Input.GetCursorPosition() : default;
            var trigger = new QuickTranslateTrigger(text, IntPtr.Zero, cursor, FromDoubleCopy: false);
            ShowQuickPopup(popup, vm, trigger, startTranslation: !string.IsNullOrWhiteSpace(text), centerWhenNoCursor: cursor == default);
            showed = true;
        }
        finally
        {
            if (!showed)
            {
                vm.Dispose();
                popup.Close();
            }
        }
    }

    internal async Task HandleQuickTranslateAsync(QuickTranslateTrigger trigger)
    {
        if (!CanOpen || createQuickTranslateWindow is null) return;

        var gen = ++quickTriggerGen;
        quickPopup?.Close();
        quickToast?.Close();
        quickToast = null;
        var popup = createQuickTranslateWindow();
        if (popup.DataContext is not QuickTranslateViewModel vm)
        {
            popup.Close();
            return;
        }

        var showed = false;
        QuickStatusToastWindow? toast = null;
        var keepToast = false;
        try
        {
            if (settingsService.Settings.QuickTranslateAction == QuickTranslateAction.PasteResult &&
                !string.IsNullOrWhiteSpace(trigger.Text) &&
                trigger.TargetWindow != IntPtr.Zero &&
                settingsService.Settings.HasProvider &&
                hotkeyService is not null)
            {
                toast = new QuickStatusToastWindow();
                quickToast = toast;
                toast.Closed += (_, _) =>
                {
                    if (ReferenceEquals(quickToast, toast))
                        quickToast = null;
                };
                toast.ShowBusy(Loc.T("Quick_ToastTranslating"), trigger.CursorPosition);

                vm.SourceText = trigger.Text;
                vm.TargetWindow = trigger.TargetWindow;
                var ok = await vm.TranslateAsync();
                if (gen != quickTriggerGen || !CanOpen)
                    return;

                if (ok)
                {
                    var sensitive = IsSensitiveText(vm, vm.OutputText);
                    var pasted = await hotkeyService.PasteToWindowAsync(trigger.TargetWindow, vm.OutputText, getClipboard() ?? popup.Clipboard,
                        expectedPid: trigger.TargetPid, sensitive: sensitive);
                    if (pasted)
                    {
                        keepToast = true;
                        _ = SafeUi.Guard(() => toast.ShowDoneAndCloseAsync(Loc.T("Quick_ToastPasted")));
                        return;
                    }
                    vm.Status = Loc.T("Main_QuickPasteFailed");
                    vm.IsError = true;
                }
                else if (!vm.IsError &&
                    !vm.IsSecretBlocked &&
                    string.IsNullOrWhiteSpace(vm.OutputText) &&
                    !vm.HasExplicitSkipStatus)
                {
                    vm.Status = Loc.T("Main_QuickNoTranslation");
                }
                // Fall back to showing the popup if translation failed, was paused for a secret, or paste failed.
                toast.Close();
                toast = null;
                ShowQuickPopup(popup, vm, trigger, startTranslation: false);
                showed = true;
                return;
            }

            ShowQuickPopup(popup, vm, trigger, startTranslation: true);
            showed = true;
        }
        finally
        {
            if (!keepToast && toast is not null)
                toast.Close();
            if (!showed)
            {
                vm.Dispose();
                popup.Close();
            }
        }
    }

    void ShowQuickPopup(QuickTranslateWindow popup, QuickTranslateViewModel vm, QuickTranslateTrigger trigger,
        bool startTranslation, bool centerWhenNoCursor = false)
    {
        vm.CopyRequested += text =>
        {
            var cb = getClipboard() ?? popup.Clipboard;
            var sensitive = IsSensitiveText(vm, text);
            if (hotkeyService is not null)
                _ = SafeUi.Guard(() => hotkeyService.TryCopyTextAsync(text, cb, sensitive));
            else if (cb is not null)
                _ = SafeUi.Guard(() => GlobalHotkeyService.TrySetClipboardTextAsync(cb, text, sensitive));
        };
        vm.InsertAsync = (hwnd, text) =>
        {
            if (hotkeyService is null)
                return Task.FromResult(false);
            var sensitive = IsSensitiveText(vm, text);
            return hotkeyService.PasteToWindowAsync(hwnd, text, getClipboard() ?? popup.Clipboard,
                expectedPid: trigger.TargetPid, sensitive: sensitive);
        };
        vm.OpenInMainRequested += (src, from, to, entry) => openInMain(src, from, to, entry);
        vm.OpenSettingsRequested += tab => openSettings(tab);
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(quickPopup, popup))
                quickPopup = null;
        };

        quickPopup = popup;
        if (centerWhenNoCursor)
            popup.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        else
            popup.PositionNearCursor(trigger.CursorPosition);
        if (startTranslation)
            vm.LoadTrigger(trigger.Text, trigger.TargetWindow);
        popup.Show();
        popup.Activate();
    }

    bool IsSensitiveText(QuickTranslateViewModel vm, string text) =>
        vm.HasSecretWarning ||
        SecretGuard.Detect(text, settingsService.Settings.BuildSecretGuardOptions()) is not null;
}
