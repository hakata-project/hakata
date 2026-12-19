using System;
using System.Collections.Generic;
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
    readonly Action<string, string, string, HistoryEntry?, string?, IReadOnlyList<WordInsight>?, bool> openInMain;
    readonly Action<int?> openSettings;

    QuickTranslateWindow? quickPopup;
    QuickStatusToastWindow? quickToast;
    QuickTranslateViewModel? activeHeadlessVm;
    readonly List<Task> closingIdleTasks = [];
    int quickTriggerGen;
    uint quickTargetPid;

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?, string?, IReadOnlyList<WordInsight>?, bool> openInMain,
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

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?, string?> openInMain,
        Action<int?> openSettings)
        : this(settingsService, hotkeyService, createQuickTranslateWindow, getClipboard, isClosed,
            (src, from, to, entry, outputOverride, _, _) => openInMain(src, from, to, entry, outputOverride), openSettings)
    {
    }

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?> openInMain,
        Action<int?> openSettings)
        : this(settingsService, hotkeyService, createQuickTranslateWindow, getClipboard, isClosed,
            (src, from, to, entry, _, _, _) => openInMain(src, from, to, entry), openSettings)
    {
    }

    internal QuickTranslateWindow? QuickPopup => quickPopup;

    internal bool CanOpen =>
        !isClosed() &&
        createQuickTranslateWindow is not null &&
        Application.Current is not App { IsTransitioning: true };

    internal void CloseAll()
    {
        quickTriggerGen++;
        if (activeHeadlessVm is { } headless)
        {
            headless.CancelCommand.Execute(null);
            closingIdleTasks.Add(headless.WhenIdleAsync());
        }
        activeHeadlessVm = null;
        if (quickPopup is { DataContext: QuickTranslateViewModel popupVm })
            closingIdleTasks.Add(popupVm.WhenIdleAsync());
        quickPopup?.Close();
        quickPopup = null;
        quickToast?.Close();
        quickToast = null;
    }

    internal async Task WhenIdleAsync()
    {
        var tasks = new List<Task>(closingIdleTasks);
        closingIdleTasks.Clear();
        if (activeHeadlessVm is { } headless) tasks.Add(headless.WhenIdleAsync());
        if (quickPopup is { DataContext: QuickTranslateViewModel popupVm }) tasks.Add(popupVm.WhenIdleAsync());
        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    bool TryGetPinnedPopup(out QuickTranslateWindow popup, out QuickTranslateViewModel vm)
    {
        if (quickPopup is { DataContext: QuickTranslateViewModel { IsPinned: true } existingVm } existing)
        {
            popup = existing;
            vm = existingVm;
            return true;
        }
        popup = null!;
        vm = null!;
        return false;
    }

    internal async Task HandleTrayQuickTranslateAsync(bool fromClipboard)
    {
        if (!CanOpen || createQuickTranslateWindow is null) return;

        var gen = ++quickTriggerGen;
        quickToast?.Close();
        quickToast = null;
        var text = "";
        var clipboardRead = false;
        if (TryGetPinnedPopup(out var pinnedPopup, out var pinnedVm))
        {
            if (fromClipboard && (getClipboard() ?? pinnedPopup.Clipboard) is { } cb)
                text = (await GlobalHotkeyService.TryReadClipboardTextAsync(cb))?.Trim() ?? "";
            clipboardRead = true;

            if (gen != quickTriggerGen || !CanOpen)
                return;

            if (ReferenceEquals(quickPopup, pinnedPopup) && pinnedVm.IsPinned)
            {
                var pinnedCursor = OperatingSystem.IsWindows() ? Win32Input.GetCursorPosition() : default;
                var pinnedTrigger = new QuickTranslateTrigger(text, IntPtr.Zero, pinnedCursor, FromDoubleCopy: false);
                var hasText = !string.IsNullOrWhiteSpace(text);
                ReusePinnedPopup(pinnedPopup, pinnedVm, pinnedTrigger, preserveExisting: fromClipboard && !hasText);
                if (fromClipboard && !hasText)
                    pinnedVm.Status = Loc.T("Quick_ClipboardEmpty");
                return;
            }
        }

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
            if (!clipboardRead && fromClipboard && (getClipboard() ?? popup.Clipboard) is { } cb)
                text = (await GlobalHotkeyService.TryReadClipboardTextAsync(cb))?.Trim() ?? "";

            if (gen != quickTriggerGen || !CanOpen)
                return;

            var cursor = OperatingSystem.IsWindows() ? Win32Input.GetCursorPosition() : default;
            var trigger = new QuickTranslateTrigger(text, IntPtr.Zero, cursor, FromDoubleCopy: false);
            ShowQuickPopup(popup, vm, trigger, startTranslation: !string.IsNullOrWhiteSpace(text), centerWhenNoCursor: cursor == default);
            if (fromClipboard && string.IsNullOrWhiteSpace(text))
                vm.Status = Loc.T("Quick_ClipboardEmpty");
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

        // Pressing the global hotkey inside Hakata with nothing captured should focus an already-open popup instead of wiping it.
        if (trigger.TargetWindow == IntPtr.Zero &&
            string.IsNullOrWhiteSpace(trigger.Text) &&
            quickPopup is { IsVisible: true } openPopup)
        {
            openPopup.Activate();
            return;
        }

        var gen = ++quickTriggerGen;
        activeHeadlessVm?.CancelCommand.Execute(null);
        quickToast?.Close();
        quickToast = null;

        var usePasteResult =
            settingsService.Settings.QuickTranslateAction == QuickTranslateAction.PasteResult &&
            !string.IsNullOrWhiteSpace(trigger.Text) &&
            trigger.TargetWindow != IntPtr.Zero &&
            settingsService.Settings.HasProvider &&
            hotkeyService is not null;

        if (!usePasteResult && TryGetPinnedPopup(out var pinnedPopup, out var pinnedVm))
        {
            ReusePinnedPopup(pinnedPopup, pinnedVm, trigger, preserveExisting: false);
            return;
        }

        if (!TryGetPinnedPopup(out _, out _))
            quickPopup?.Close();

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
            if (usePasteResult)
            {
                toast = new QuickStatusToastWindow();
                quickToast = toast;
                toast.Closed += (_, _) =>
                {
                    if (ReferenceEquals(quickToast, toast))
                        quickToast = null;
                };
                toast.ShowBusy(Loc.T("Quick_ToastTranslating"), trigger.CursorPosition);

                activeHeadlessVm = vm;
                vm.SkipTransliteration = true;
                vm.SourceText = trigger.Text;
                vm.TargetWindow = trigger.TargetWindow;
                var ok = await vm.TranslateAsync();
                vm.SkipTransliteration = false;
                if (ReferenceEquals(activeHeadlessVm, vm))
                    activeHeadlessVm = null;
                if (gen != quickTriggerGen || !CanOpen)
                    return;

                if (ok)
                {
                    var sensitive = IsSensitiveText(vm, vm.OutputText);
                    // Only auto-paste if the user is still in the window they triggered from; never
                    // steal focus back to a window they already left while waiting on the model.
                    var pasted = await hotkeyService!.PasteToWindowAsync(trigger.TargetWindow, vm.OutputText, getClipboard() ?? popup.Clipboard,
                        expectedPid: trigger.TargetPid, sensitive: sensitive, requireForeground: true);
                    if (gen != quickTriggerGen || !CanOpen)
                        return;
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
                if (TryGetPinnedPopup(out var pinnedFallback, out var pinnedFallbackVm))
                {
                    quickTargetPid = trigger.TargetPid;
                    pinnedFallbackVm.ApplyFallbackFrom(vm, trigger.TargetWindow);
                    if (!pinnedFallback.IsVisible)
                        pinnedFallback.Show();
                    pinnedFallback.Activate();
                    return;
                }
                ShowQuickPopup(popup, vm, trigger, startTranslation: false);
                showed = true;
                return;
            }

            ShowQuickPopup(popup, vm, trigger, startTranslation: true);
            showed = true;
        }
        finally
        {
            if (ReferenceEquals(activeHeadlessVm, vm))
                activeHeadlessVm = null;
            if (!keepToast && toast is not null)
                toast.Close();
            if (!showed)
            {
                vm.Dispose();
                popup.Close();
            }
        }
    }

    void ReusePinnedPopup(QuickTranslateWindow popup, QuickTranslateViewModel vm, QuickTranslateTrigger trigger,
        bool preserveExisting)
    {
        quickTargetPid = trigger.TargetPid;
        if (!preserveExisting)
            vm.LoadTrigger(trigger.Text, trigger.TargetWindow, preserveSession: true);
        if (!popup.IsVisible)
            popup.Show();
        popup.Activate();
    }

    void ShowQuickPopup(QuickTranslateWindow popup, QuickTranslateViewModel vm, QuickTranslateTrigger trigger,
        bool startTranslation, bool centerWhenNoCursor = false)
    {
        if (quickPopup is not null && !ReferenceEquals(quickPopup, popup))
            quickPopup.Close();

        quickTargetPid = trigger.TargetPid;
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
                expectedPid: quickTargetPid, sensitive: sensitive);
        };
        vm.OpenInMainRequested += (src, from, to, entry) =>
        {
            var carryInsights = vm.HasOutput && !vm.IsOutputStale;
            openInMain(src, from, to, entry, entry is null ? vm.OutputText : null,
                carryInsights ? vm.Insights : null, carryInsights && vm.HasFullInsightsScan);
        };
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
