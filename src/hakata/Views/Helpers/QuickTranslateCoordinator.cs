using System;
using System.Collections.Generic;
using System.Threading;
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
    internal const string MacOsAccessibilityCopiedToastFallback =
        "Translated & copied (enable Accessibility to auto-paste)";

    readonly SettingsService settingsService;
    readonly GlobalHotkeyService? hotkeyService;
    readonly Func<QuickTranslateWindow>? createQuickTranslateWindow;
    readonly Func<IClipboard?> getClipboard;
    readonly Func<bool> isClosed;
    readonly Action<string, string, string, HistoryEntry?, string?, IReadOnlyList<WordInsight>?, bool, bool> openInMain;
    readonly Action<int?> openSettings;
    readonly Func<bool>? isNativeWaylandOverride;
    readonly IMacOsPermissionService? macOsPermissions;
    readonly Func<bool>? isMacOsAccessibilityGrantedOverride;

    QuickTranslateWindow? quickPopup;
    QuickStatusToastWindow? quickToast;
    QuickTranslateViewModel? activeHeadlessVm;
    CancellationTokenSource pastesCts = new(); // for all running pastes
    ulong? quickTargetShellWindowId;
    readonly HashSet<Task> activeIdleTasks = [];
    int quickTriggerGen;
    uint quickTargetPid;

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?, string?, IReadOnlyList<WordInsight>?, bool, bool> openInMain,
        Action<int?> openSettings,
        Func<bool>? isNativeWaylandOverride = null,
        IMacOsPermissionService? macOsPermissions = null,
        Func<bool>? isMacOsAccessibilityGrantedOverride = null)
    {
        this.settingsService = settingsService;
        this.hotkeyService = hotkeyService;
        this.createQuickTranslateWindow = createQuickTranslateWindow;
        this.getClipboard = getClipboard;
        this.isClosed = isClosed;
        this.openInMain = openInMain;
        this.openSettings = openSettings;
        this.isNativeWaylandOverride = isNativeWaylandOverride;
        this.macOsPermissions = macOsPermissions;
        this.isMacOsAccessibilityGrantedOverride = isMacOsAccessibilityGrantedOverride;
    }

    bool IsNativeWayland => isNativeWaylandOverride?.Invoke() ?? LinuxSession.IsNativeWayland;

    bool IsX11 => !IsNativeWayland && LinuxSession.IsX11;

    bool IsMacOsAccessibilityGranted() =>
        isMacOsAccessibilityGrantedOverride?.Invoke() ??
        (macOsPermissions is not null
            ? macOsPermissions.Check(MacOsPermissionKind.Accessibility).State == MacOsPermissionState.Granted
            : MacOsInterop.IsAccessibilityTrustedSafe());

    PixelPoint GetCursorPosition(Window? referenceWindow = null)
    {
        if (OperatingSystem.IsWindows())
            return Win32Input.GetCursorPosition();
        if (OperatingSystem.IsMacOS())
            return MacOsInput.GetCursorPosition(referenceWindow);
        return hotkeyService?.GetX11PointerPosition() ?? default;
    }

    internal static string ResolveMacOsAccessibilityCopiedToast()
    {
        var localized = Loc.Manager.GetString("Quick_ToastCopiedMacOsAccessibility", Loc.Instance.ActiveCulture);
        return string.IsNullOrWhiteSpace(localized) ? MacOsAccessibilityCopiedToastFallback : localized;
    }

    public QuickTranslateCoordinator(
        SettingsService settingsService,
        GlobalHotkeyService? hotkeyService,
        Func<QuickTranslateWindow>? createQuickTranslateWindow,
        Func<IClipboard?> getClipboard,
        Func<bool> isClosed,
        Action<string, string, string, HistoryEntry?, string?, IReadOnlyList<WordInsight>?, bool> openInMain,
        Action<int?> openSettings)
        : this(settingsService, hotkeyService, createQuickTranslateWindow, getClipboard, isClosed,
            (src, from, to, entry, outputOverride, insightsOverride, insightsFromFullScan, _) =>
                openInMain(src, from, to, entry, outputOverride, insightsOverride, insightsFromFullScan), openSettings)
    {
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
            (src, from, to, entry, outputOverride, _, _, _) => openInMain(src, from, to, entry, outputOverride), openSettings)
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
            (src, from, to, entry, _, _, _, _) => openInMain(src, from, to, entry), openSettings)
    {
    }

    internal QuickTranslateWindow? QuickPopup => quickPopup;
    internal QuickStatusToastWindow? QuickToast => quickToast;

    internal bool CanOpen =>
        !isClosed() &&
        createQuickTranslateWindow is not null &&
        (Application.Current is not App app || (!app.IsTransitioning && !app.IsSwitching));

    void TrackIdleTask(Task task)
    {
        if (task.IsCompleted) return;
        lock (activeIdleTasks)
            activeIdleTasks.Add(task);
        _ = RemoveCompletedIdleTaskAsync(task);
    }

    async Task RemoveCompletedIdleTaskAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* callers observe task exceptions; idle tracking only tracks lifetime */ }
        finally
        {
            lock (activeIdleTasks)
                activeIdleTasks.Remove(task);
        }
    }

    internal void CloseAll()
    {
        quickTriggerGen++;
        CancelActivePastes();
        if (activeHeadlessVm is { } headless)
        {
            headless.CancelCommand.Execute(null);
            TrackIdleTask(headless.WhenIdleAsync());
            headless.Dispose(); // counts what the cancelled run has cost: when the app quits, the run itself cannot any more
        }
        activeHeadlessVm = null;
        if (quickPopup is { DataContext: QuickTranslateViewModel popupVm })
            TrackIdleTask(popupVm.WhenIdleAsync());
        quickPopup?.Close();
        quickPopup = null;
        quickToast?.Close();
        quickToast = null;
    }

    internal async Task WhenIdleAsync()
    {
        while (true)
        {
            List<Task> snapshot;
            lock (activeIdleTasks)
            {
                activeIdleTasks.RemoveWhere(static t => t.IsCompleted);
                snapshot = [.. activeIdleTasks];
            }
            if (activeHeadlessVm is { } headless)
            {
                var t = headless.WhenIdleAsync();
                if (!t.IsCompleted) snapshot.Add(t);
            }
            if (quickPopup is { DataContext: QuickTranslateViewModel popupVm })
            {
                var t = popupVm.WhenIdleAsync();
                if (!t.IsCompleted) snapshot.Add(t);
            }
            if (snapshot.Count == 0)
                return;
            try { await Task.WhenAll(snapshot); }
            catch { /* keep awaiting remaining tasks until all active work is idle */ }
        }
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
        if (activeHeadlessVm is { } supersededHeadless)
        {
            supersededHeadless.CancelCommand.Execute(null);
            TrackIdleTask(supersededHeadless.WhenIdleAsync());
            activeHeadlessVm = null;
        }
        CancelActivePastes();
        quickToast?.Close();
        quickToast = null;
        var text = "";
        var clipboardRead = false;
        if (TryGetPinnedPopup(out var pinnedPopup, out var pinnedVm))
        {
            if (fromClipboard)
            {
                var cb = getClipboard() ?? pinnedPopup.Clipboard;
                text = (hotkeyService is not null
                    ? await hotkeyService.TryReadClipboardTextWithFallbackAsync(cb)
                    : cb is not null ? await GlobalHotkeyService.TryReadClipboardTextAsync(cb) : null)?.Trim() ?? "";
            }
            clipboardRead = true;

            if (gen != quickTriggerGen || !CanOpen)
                return;

            if (ReferenceEquals(quickPopup, pinnedPopup) && pinnedVm.IsPinned)
            {
                var pinnedCursor = GetCursorPosition(pinnedPopup);
                var pinnedTrigger = new QuickTranslateTrigger(text, IntPtr.Zero, pinnedCursor, FromDoubleCopy: false);
                var hasText = !string.IsNullOrWhiteSpace(text);
                ReusePinnedPopup(pinnedPopup, pinnedVm, pinnedTrigger, preserveExisting: fromClipboard && !hasText);
                if (fromClipboard && !hasText)
                {
                    pinnedVm.Status = Loc.T("Quick_ClipboardEmpty");
                    pinnedVm.IsError = false;
                }
                return;
            }
        }

        if (quickPopup is { DataContext: QuickTranslateViewModel closingVm })
            TrackIdleTask(closingVm.WhenIdleAsync());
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
            if (!clipboardRead && fromClipboard)
            {
                var cb = getClipboard() ?? popup.Clipboard;
                text = (hotkeyService is not null
                    ? await hotkeyService.TryReadClipboardTextWithFallbackAsync(cb)
                    : cb is not null ? await GlobalHotkeyService.TryReadClipboardTextAsync(cb) : null)?.Trim() ?? "";
            }

            if (gen != quickTriggerGen || !CanOpen)
                return;

            var cursor = GetCursorPosition(popup);
            var trigger = new QuickTranslateTrigger(text, IntPtr.Zero, cursor, FromDoubleCopy: false);
            ShowQuickPopup(popup, vm, trigger, startTranslation: !string.IsNullOrWhiteSpace(text),
                centerWhenNoCursor: cursor == default || IsNativeWayland);
            if (fromClipboard && string.IsNullOrWhiteSpace(text))
            {
                vm.Status = Loc.T("Quick_ClipboardEmpty");
                vm.IsError = false;
            }
            showed = true;
        }
        finally
        {
            if (!showed)
            {
                TrackIdleTask(vm.WhenIdleAsync());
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
            quickTriggerGen++;
            if (activeHeadlessVm is { } supersededHeadless)
            {
                supersededHeadless.CancelCommand.Execute(null);
                TrackIdleTask(supersededHeadless.WhenIdleAsync());
                activeHeadlessVm = null;
            }
            CancelActivePastes();
            quickToast?.Close();
            quickToast = null;
            if (openPopup.DataContext is QuickTranslateViewModel openVm)
            {
                if (trigger.ShellWindowId is > 0 && openVm.IsPinned) // Wayland: pressed in another app, so the reply goes there
                    RememberTarget(openVm, trigger);
                if (trigger.AsContext)
                {
                    if (openPopup.IsActive && !openVm.HasContext && !string.IsNullOrWhiteSpace(openVm.SourceText))
                        openVm.UseAsContextCommand.Execute(null);
                    else if (openPopup.IsActive || openVm.IsPinned)
                        openVm.LoadContext("", openVm.TargetWindow, preserveSession: true);
                }
                if (trigger.ShellWindowId is > 0 || (trigger.ShellWindowId is null && !openPopup.IsActive))
                    ApplyWaylandEmptySelectionHintIfNeeded(openVm, trigger, IsNativeWayland);
            }
            if (!string.IsNullOrWhiteSpace(trigger.ActivationToken))
                WaylandActivationHelper.ActivateWindow(openPopup, trigger.ActivationToken);
            else
                openPopup.Activate();
            return;
        }

        var gen = ++quickTriggerGen;
        if (activeHeadlessVm is { } prevHeadless)
        {
            prevHeadless.CancelCommand.Execute(null);
            TrackIdleTask(prevHeadless.WhenIdleAsync());
            activeHeadlessVm = null;
        }
        CancelActivePastes();
        quickToast?.Close();
        quickToast = null;

        var isNativeWayland = IsNativeWayland;
        var isMacOsClipboardCopyMode = !isNativeWayland &&
            (OperatingSystem.IsMacOS() || isMacOsAccessibilityGrantedOverride is not null) &&
            trigger.TargetWindow != IntPtr.Zero &&
            !IsMacOsAccessibilityGranted();
        var waylandClipboardCopyMode = isNativeWayland && trigger.TargetWindow == IntPtr.Zero;
        var usePasteResult =
            !trigger.AsContext &&
            settingsService.Settings.QuickTranslateAction == QuickTranslateAction.PasteResult &&
            !string.IsNullOrWhiteSpace(trigger.Text) &&
            (trigger.TargetWindow != IntPtr.Zero || (isNativeWayland && trigger.ShellWindowId != 0)) &&
            settingsService.Settings.HasProvider &&
            hotkeyService is not null;

        if (!usePasteResult && TryGetPinnedPopup(out var pinnedPopup, out var pinnedVm))
        {
            ReusePinnedPopup(pinnedPopup, pinnedVm, trigger, preserveExisting: false);
            ApplyWaylandEmptySelectionHintIfNeeded(pinnedVm, trigger, isNativeWayland);
            return;
        }

        if (!TryGetPinnedPopup(out _, out _))
        {
            if (quickPopup is { DataContext: QuickTranslateViewModel closingVm })
                TrackIdleTask(closingVm.WhenIdleAsync());
            quickPopup?.Close();
        }

        var popup = createQuickTranslateWindow();
        if (popup.DataContext is not QuickTranslateViewModel vm)
        {
            popup.Close();
            return;
        }

        var showed = false;
        QuickStatusToastWindow? toast = null;
        var keepToast = false;
        Action<int, int>? chunkProgressHandler = null;
        try
        {
            if (usePasteResult)
            {
                var hasPinnedContext = false;
                if (TryGetPinnedPopup(out _, out var pinnedWithContext) && pinnedWithContext.HasContext)
                {
                    vm.CopyContextFrom(pinnedWithContext);
                    hasPinnedContext = vm.WillSendContext;
                }
                var pastedToastText = hasPinnedContext
                    ? Loc.T("Quick_ToastPastedWithContext")
                    : Loc.T("Quick_ToastPasted");
                toast = OpenToast(
                    hasPinnedContext ? Loc.T("Quick_ToastTranslatingWithContext") : Loc.T("Quick_ToastTranslating"),
                    trigger.CursorPosition, trigger.ShellWindowId, out var toastPlacement);
                var busyToast = toast;
                hotkeyService!.KeepOverFullScreenViaShell(toastPlacement, () => busyToast.BusyText);

                chunkProgressHandler = (current, total) =>
                {
                    if (gen != quickTriggerGen || total <= 1 || toast is null) return;
                    toast.ShowBusy(Loc.T("VM_Translate_TranslatingChunk", current, total), trigger.CursorPosition);
                };
                vm.ChunkProgressChanged += chunkProgressHandler;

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

                if (ok && !vm.IsSecretBlocked)
                {
                    var sensitive = IsSensitiveText(vm, vm.OutputText);
                    if (gen != quickTriggerGen || !CanOpen)
                        return;
                    if (hotkeyService.PastesThroughPortal)
                    {
                        // KDE: a toast that shows up only now would take the focus right before Ctrl+V.
                        await toastPlacement;
                        if (gen != quickTriggerGen || !CanOpen)
                            return;
                        // This can take long: the first paste waits for the user's permission.
                        toast.ShowBusy(Loc.T("VM_Quick_Pasting"), trigger.CursorPosition);
                    }
                    // GNOME extension and KDE: only pastes if the user is still in the window they triggered from.
                    var shellPaste = hotkeyService.TryPasteIntoShellWindowAsync(
                        vm.OutputText, trigger.ShellWindowId, activateWindow: false, sensitive, pastesCts.Token);
                    TrackIdleTask(shellPaste);
                    var shellPasteResult = await shellPaste;
                    if (gen != quickTriggerGen || !CanOpen)
                        return;
                    if (shellPasteResult == ShellPasteResult.Pasted)
                    {
                        keepToast = true;
                        FinishToast(toast, pastedToastText, vm.IsOutputTooShort);
                        return;
                    }
                    if (shellPasteResult == ShellPasteResult.NotPasted)
                    {
                        ReportPasteFailure(vm);
                    }
                    else if (waylandClipboardCopyMode || isMacOsClipboardCopyMode)
                    {
                        var copyTask = hotkeyService!.TryCopyTextAsync(
                            vm.OutputText,
                            getClipboard() ?? popup.Clipboard,
                            sensitive: sensitive);
                        TrackIdleTask(copyTask);
                        var copied = await copyTask;
                        if (gen != quickTriggerGen || !CanOpen)
                            return;
                        if (copied)
                        {
                            // Native Wayland + optional Shell extension: the translation is on the clipboard,
                            // so let the extension press Ctrl+V. Without it the result stays copy-only.
                            // KDE: the paste into the known window was already tried above, and Ctrl+V must not go
                            // to a window nobody checked.
                            var pastedViaShell = false;
                            if (isNativeWayland && !hotkeyService.PastesThroughPortal)
                            {
                                var sendPaste = hotkeyService.TrySendPasteViaShellAsync(pastesCts.Token);
                                TrackIdleTask(sendPaste);
                                pastedViaShell = await sendPaste;
                                if (pastedViaShell)
                                    hotkeyService.ForgetPastedSecret(vm.OutputText, sensitive);
                            }
                            if (gen != quickTriggerGen || !CanOpen)
                                return;
                            keepToast = true;
                            var toastText = pastedViaShell
                                ? pastedToastText
                                : isMacOsClipboardCopyMode
                                    ? ResolveMacOsAccessibilityCopiedToast()
                                    : Loc.T("Quick_ToastCopiedWayland");
                            FinishToast(toast, toastText, vm.IsOutputTooShort);
                            return;
                        }
                        ReportPasteFailure(vm);
                    }
                    else
                    {
                        // Only auto-paste if the user is still in the window they triggered from; never
                        // steal focus back to a window they already left while waiting on the model.
                        var pasteTask = hotkeyService.PasteToWindowAsync(
                            trigger.TargetWindow,
                            vm.OutputText,
                            getClipboard() ?? popup.Clipboard,
                            expectedPid: trigger.TargetPid,
                            sensitive: sensitive,
                            requireForeground: true,
                            ct: pastesCts.Token);
                        TrackIdleTask(pasteTask);
                        var pasted = await pasteTask;
                        if (gen != quickTriggerGen || !CanOpen)
                            return;
                        if (pasted)
                        {
                            keepToast = true;
                            FinishToast(toast, pastedToastText, vm.IsOutputTooShort);
                            return;
                        }
                        ReportPasteFailure(vm);
                    }
                }
                else if (!vm.IsError &&
                    !vm.IsSecretBlocked &&
                    string.IsNullOrWhiteSpace(vm.OutputText) &&
                    !vm.HasExplicitSkipStatus)
                {
                    vm.Status = Loc.T("Main_QuickNoTranslation");
                }
                // Fall back to showing the popup if translation failed, was paused for a secret, or paste/copy failed.
                toast.Close();
                toast = null;
                if (TryGetPinnedPopup(out var pinnedFallback, out var pinnedFallbackVm))
                {
                    RememberTarget(pinnedFallbackVm, trigger);
                    pinnedFallbackVm.ApplyFallbackFrom(vm, trigger.TargetWindow);
                    ActivatePopup(pinnedFallback, trigger.ActivationToken);
                    return;
                }
                vm.PrepareFallbackPopup();
                ShowQuickPopup(popup, vm, trigger, startTranslation: false,
                    centerWhenNoCursor: trigger.CursorPosition == default || isNativeWayland);
                showed = true;
                return;
            }

            ShowQuickPopup(popup, vm, trigger, startTranslation: true,
                centerWhenNoCursor: trigger.CursorPosition == default || isNativeWayland);
            ApplyWaylandEmptySelectionHintIfNeeded(vm, trigger, isNativeWayland);
            showed = true;
        }
        finally
        {
            if (chunkProgressHandler is not null)
                vm.ChunkProgressChanged -= chunkProgressHandler;
            if (ReferenceEquals(activeHeadlessVm, vm))
                activeHeadlessVm = null;
            if (!keepToast && toast is not null)
                toast.Close();
            if (!showed)
            {
                TrackIdleTask(vm.WhenIdleAsync());
                vm.Dispose();
                popup.Close();
            }
        }
    }

    void ReusePinnedPopup(QuickTranslateWindow popup, QuickTranslateViewModel vm, QuickTranslateTrigger trigger,
        bool preserveExisting)
    {
        if (!preserveExisting)
        {
            RememberTarget(vm, trigger);
            LoadTrigger(vm, trigger, preserveSession: true);
        }
        ActivatePopup(popup, trigger.ActivationToken);
    }

    static void LoadTrigger(QuickTranslateViewModel vm, QuickTranslateTrigger trigger, bool preserveSession)
    {
        if (trigger.AsContext)
            vm.LoadContext(trigger.Text, trigger.TargetWindow, preserveSession);
        else
            vm.LoadTrigger(trigger.Text, trigger.TargetWindow, preserveSession);
    }

    void RememberTarget(QuickTranslateViewModel vm, QuickTranslateTrigger trigger)
    {
        quickTargetPid = trigger.TargetPid;
        quickTargetShellWindowId = trigger.ShellWindowId;
        vm.ShellTargetAppName = trigger.ShellAppName;
    }

    static void ActivatePopup(QuickTranslateWindow popup, string? activationToken)
    {
        if (!string.IsNullOrWhiteSpace(activationToken))
        {
            WaylandActivationHelper.ActivateWindow(popup, activationToken);
            return;
        }
        if (!popup.IsVisible)
            popup.Show();
        popup.Activate();
    }

    void ApplyWaylandEmptySelectionHintIfNeeded(
        QuickTranslateViewModel vm,
        QuickTranslateTrigger trigger,
        bool isNativeWayland)
    {
        if (!isNativeWayland ||
            trigger.FromDoubleCopy ||
            !string.IsNullOrWhiteSpace(trigger.Text) ||
            LinuxSession.CurrentCapabilities.CanCaptureSelection)
        {
            return;
        }

        var integration = hotkeyService?.DesktopIntegrationStatus;
        if (integration is { NeedsShellExtension: true })
        {
            vm.Status = Loc.T("Quick_GnomeExtensionMissing");
            vm.StatusDetail = Loc.T("Settings_Quick_ShellExtension_NoticeMissing");
            vm.StatusSettingsTab = SettingsValidator.QuickTranslateTab;
            vm.IsError = true; // shows the link to the settings
        }
        else if (integration is { NeedsNewLogin: true })
        {
            vm.Status = Loc.T("Quick_GnomeExtensionNewLogin");
            vm.StatusDetail = Loc.T("Settings_Quick_ShellExtension_NoticeNewLogin");
            vm.IsError = false;
        }
        else
        {
            vm.Status = Loc.T("Quick_WaylandSelectionUnavailable");
            vm.IsError = false;
        }
    }

    void ShowQuickPopup(QuickTranslateWindow popup, QuickTranslateViewModel vm, QuickTranslateTrigger trigger,
        bool startTranslation, bool centerWhenNoCursor = false)
    {
        if (quickPopup is not null && !ReferenceEquals(quickPopup, popup))
        {
            if (quickPopup is { DataContext: QuickTranslateViewModel oldVm })
                TrackIdleTask(oldVm.WhenIdleAsync());
            quickPopup.Close();
        }

        RememberTarget(vm, trigger);
        vm.CopyRequested += text =>
        {
            var cb = getClipboard() ?? popup.Clipboard;
            var sensitive = IsSensitiveText(vm, text);
            if (hotkeyService is not null)
                _ = SafeUi.Guard(() => hotkeyService.TryCopyTextAsync(text, cb, sensitive));
            else if (cb is not null)
                _ = SafeUi.Guard(() => GlobalHotkeyService.TrySetClipboardTextAsync(cb, text, sensitive, attachWaylandSecretHint: IsNativeWayland || IsX11));
        };
        vm.InsertAsync = (hwnd, text) =>
        {
            if (hotkeyService is null)
                return Task.FromResult(false);
            var sensitive = IsSensitiveText(vm, text);
            var cb = getClipboard() ?? popup.Clipboard;
            // No known target window: write the clipboard, let the popup go away, then press Ctrl+V in whatever
            // regains focus (Wayland shell/portal, or XTest on X11).
            if (hwnd == IntPtr.Zero && (IsNativeWayland || IsX11) && LinuxSession.CurrentCapabilities.CanSynthesizeInput)
            {
                var shellPasteTask = InsertViaWaylandShellAsync(popup, vm, text, cb, sensitive, pastesCts.Token);
                TrackIdleTask(shellPasteTask);
                return shellPasteTask;
            }
            var pasteTask = hotkeyService.PasteToWindowAsync(hwnd, text, cb,
                expectedPid: quickTargetPid, sensitive: sensitive);
            TrackIdleTask(pasteTask);
            return pasteTask;
        };
        vm.OpenInMainRequested += (src, from, to, entry) =>
        {
            var carryInsights = vm.HasOutput && !vm.IsOutputStale;
            openInMain(src, from, to, entry, entry is null ? vm.OutputText : null,
                carryInsights ? vm.Insights : null, carryInsights && vm.HasFullInsightsScan, vm.IsOutputStale);
        };
        vm.OpenSettingsRequested += tab => openSettings(tab);
        popup.Closed += (_, _) =>
        {
            TrackIdleTask(vm.WhenIdleAsync());
            if (ReferenceEquals(quickPopup, popup))
                quickPopup = null;
        };

        quickPopup = popup;
        if (centerWhenNoCursor)
        {
            popup.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            // Native Wayland: centered stays the fallback; if the optional Shell extension answers,
            // the window is moved next to the pointer once it is shown.
            if (IsNativeWayland)
                popup.RequestShellPlacementNearPointer();
        }
        else
            popup.PositionNearCursor(trigger.CursorPosition);
        if (startTranslation)
            LoadTrigger(vm, trigger, preserveSession: false);
        ActivatePopup(popup, trigger.ActivationToken);
    }

    QuickStatusToastWindow OpenToast(string text, PixelPoint cursor, ulong? userWindowId, out Task placement)
    {
        var toast = new QuickStatusToastWindow();
        quickToast = toast;
        toast.Closed += (_, _) =>
        {
            if (ReferenceEquals(quickToast, toast))
                quickToast = null;
        };
        toast.ShowBusy(text, cursor);
        placement = hotkeyService!.PlaceToastViaShell(
            QuickStatusToastWindow.WindowTitle, text, userWindowId, () => toast.IsClosed);
        return toast;
    }

    static void ReportPasteFailure(QuickTranslateViewModel vm)
    {
        Log.Warn("the translation was not pasted into the other app");
        vm.Status = Loc.T("Main_QuickPasteFailed");
        vm.IsError = true;
    }

    void FinishToast(QuickStatusToastWindow toast, string text, bool isTooShort)
    {
        if (isTooShort) text += "\n" + Loc.T("VM_Quick_TooShort");
        var delayMs = isTooShort ? 3000 : 850; // the warning takes longer to read
        _ = SafeUi.Guard(() => toast.ShowDoneAndCloseAsync(text, delayMs));
        hotkeyService!.ShowOverFullScreenViaShell(text);
    }

    /// <summary>Lets the next trigger, or <see cref="CloseAll"/>, stop a paste that is still waiting for something.</summary>
    void CancelActivePastes()
    {
        var cancelled = pastesCts;
        pastesCts = new CancellationTokenSource();
        cancelled.Cancel();
    }

    /// <exception cref="OperationCanceledException">Stopped before anything was pasted.</exception>
    async Task<bool> InsertViaWaylandShellAsync(
        QuickTranslateWindow popup,
        QuickTranslateViewModel vm,
        string text,
        IClipboard? cb,
        bool sensitive,
        CancellationToken ct)
    {
        var targetWindowId = quickTargetShellWindowId;

        // First use of the RemoteDesktop portal shows a permission dialog: do it before the popup goes away.
        var canPaste = await hotkeyService!.PreparePasteViaShellAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!canPaste)
            return false;

        // Not through the popup's own clipboard access: a secret could not be wiped again once the popup is gone.
        var wrote = await hotkeyService.CopyWithoutFocusAsync(text, sensitive, cb);
        ct.ThrowIfCancellationRequested();
        if (!wrote)
            return false;

        if (!vm.IsPinned)
        {
            var popupPosition = popup.Position;
            popup.Close();
            await Task.Delay(120, ct);
            var closedPopupResult = await PasteIntoTargetAsync();
            if (closedPopupResult == ShellPasteResult.Pasted ||
                (closedPopupResult == ShellPasteResult.Unsupported && await PasteIntoFocusedWindowAsync()))
            {
                return true;
            }

            // The popup is gone and cannot show an error, but the translation is in the clipboard.
            var copiedText = Loc.T("Quick_ToastCopiedWayland");
            var toast = OpenToast(copiedText, popupPosition, targetWindowId, out _);
            _ = SafeUi.Guard(() => toast.ShowDoneAndCloseAsync(copiedText));
            return false;
        }

        // A known window gets the focus directly, so a pinned popup can stay where it is.
        var result = await PasteIntoTargetAsync();
        if (result != ShellPasteResult.Unsupported)
            return result == ShellPasteResult.Pasted;

        // Return focus to the underlying app while keeping a pinned popup available.
        popup.Hide();
        try
        {
            await Task.Delay(120, ct);
            return await PasteIntoFocusedWindowAsync();
        }
        finally
        {
            // It may have been closed meanwhile (profile switch, shutdown), and a closed window cannot be shown again.
            if (ReferenceEquals(quickPopup, popup))
            {
                popup.Show();
                popup.Activate();
            }
        }

        async Task<ShellPasteResult> PasteIntoTargetAsync()
        {
            var targetResult = await hotkeyService.TryPasteIntoShellWindowAsync(
                text, targetWindowId, activateWindow: true, sensitive, ct);
            if (targetResult != ShellPasteResult.Pasted)
                ct.ThrowIfCancellationRequested();
            return targetResult;
        }

        async Task<bool> PasteIntoFocusedWindowAsync()
        {
            var pasted = await hotkeyService.TrySendPasteViaShellAsync(ct);
            if (pasted)
                hotkeyService.ForgetPastedSecret(text, sensitive);
            else
                ct.ThrowIfCancellationRequested();
            return pasted;
        }
    }

    bool IsSensitiveText(QuickTranslateViewModel vm, string text) =>
        vm.HasSecretWarning ||
        SecretGuard.Detect(text, settingsService.Settings.BuildSecretGuardOptions()) is not null;
}
