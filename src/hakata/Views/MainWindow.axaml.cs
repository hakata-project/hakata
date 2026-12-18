using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class MainWindow : Window, TranslateViewModel.IKeyboardHost
{
    readonly SettingsService settingsService;
    readonly Func<SettingsWindow> createSettingsWindow;
    readonly Func<OnboardingWindow>? createOnboardingWindow;
    readonly GlobalHotkeyService? hotkeyService;
    readonly Func<QuickTranslateWindow>? createQuickTranslateWindow;
    QuickTranslateWindow? quickPopup;
    QuickStatusToastWindow? quickToast;
    internal QuickTranslateWindow? QuickPopup => quickPopup;
    int quickTriggerGen;
    string? activeHotkeyError;

    /// <summary>The keyboard shortcuts' window-side capabilities (see TranslateViewModel.Keyboard.cs).</summary>
    void TranslateViewModel.IKeyboardHost.FocusInput() => WorkspaceView.FocusInput();
    Task TranslateViewModel.IKeyboardHost.OpenSettingsAsync() => OpenSettingsAsync();
    async Task<string?> TranslateViewModel.IKeyboardHost.GetClipboardTextAsync() =>
        Clipboard is { } cb ? await cb.TryGetTextAsync() : null;
    Task TranslateViewModel.IKeyboardHost.SetClipboardTextAsync(string text)
    {
        if (hotkeyService is not null)
            return hotkeyService.TryCopyTextAsync(text, Clipboard);
        return Clipboard is { } cb ? cb.SetTextAsync(text) : Task.CompletedTask;
    }

    readonly DispatcherTimer agoTimer;
    readonly DispatcherTimer disarmTimer;
    readonly DispatcherTimer recordingTimer;
    readonly double sidebarMinWidth;
    readonly double sidebarMaxWidth;
    bool closed;
    bool allowClose;
    bool hotkeysAttached;
    bool hasOpened;
    bool settingsOpen;
    internal bool IsClosed => closed;
    internal bool IsSettingsOpen => settingsOpen;
    internal Func<bool>? CanMinimizeToTrayHost { get; set; }
    internal event Action? TrayStateChanged;
    internal TranslateViewModel ViewModel { get; }
    internal TextBox NewPresetBox => OptionsBarView.PresetNameInput;

    /// <summary>XAML designer entry point; the app resolves the real graph in <see cref="AppServices"/>.</summary>
    public MainWindow() : this(AppServices.Create()) { }

    MainWindow(IServiceProvider services) : this(
        services.GetRequiredService<SettingsService>(),
        services.GetRequiredService<TranslateViewModel>(),
        services.GetRequiredService<Func<SettingsWindow>>(),
        services.GetRequiredService<GlobalHotkeyService>(),
        services.GetRequiredService<Func<QuickTranslateWindow>>(),
        services.GetRequiredService<Func<OnboardingWindow>>()) { }

    public MainWindow(
        SettingsService settingsService,
        TranslateViewModel viewModel,
        Func<SettingsWindow> createSettingsWindow,
        GlobalHotkeyService? hotkeyService = null,
        Func<QuickTranslateWindow>? createQuickTranslateWindow = null,
        Func<OnboardingWindow>? createOnboardingWindow = null)
    {
        this.settingsService = settingsService;
        this.createSettingsWindow = createSettingsWindow;
        this.createOnboardingWindow = createOnboardingWindow;
        this.hotkeyService = hotkeyService;
        this.createQuickTranslateWindow = createQuickTranslateWindow;
        ViewModel = viewModel;
        ViewModel.KeyboardHost = this;

        InitializeComponent();
        DataContext = ViewModel;

        var profile = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
        if (profile != Profiles.DefaultName) Title = $"Hakata - {profile}";

        sidebarMinWidth = BodyGrid.ColumnDefinitions[0].MinWidth;
        sidebarMaxWidth = BodyGrid.ColumnDefinitions[0].MaxWidth;
        BodyGrid.ColumnDefinitions[0].Width = new GridLength(AppSettings.DefaultSidebarWidth);
        ViewModel.Chrome.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChromeViewModel.SidebarVisible) ||
                e.PropertyName == nameof(ChromeViewModel.SidebarWidth))
                ApplySidebarColumn();
        };
        SidebarSplitter.DragCompleted += (_, _) =>
            ViewModel.Chrome.SidebarWidth = BodyGrid.ColumnDefinitions[0].ActualWidth;
        SizeChanged += (_, _) => ApplySidebarColumn();
        ApplySidebarColumn();

        HeaderView.SettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync());
        HeaderView.ProfilesSettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync(8));
        FooterView.NewRequested += (_, _) =>
        {
            ViewModel.ClearAllCommand.Execute(null);
            WorkspaceView.FocusInput();
        };
        FooterView.StatusLinkRequested += async (_, tab) => await SafeUi.Guard(() => OpenSettingsAsync(tab));

        RestoreGeometry();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Opened += (_, _) =>
        {
            hasOpened = true;
            if (!agoTimer.IsEnabled) agoTimer.Start();
            RestorePosition();
            WorkspaceView.FocusInput();
            AttachHotkeys();
            TrayStateChanged?.Invoke();
            if (settingsService.Settings.NeedsOnboarding)
            {
                if (createOnboardingWindow is not null)
                    Dispatcher.UIThread.Post(() => _ = SafeUi.Guard(OpenOnboardingAsync), DispatcherPriority.Background);
                else
                    Dispatcher.UIThread.Post(() => _ = SafeUi.Guard(() => OpenSettingsAsync()), DispatcherPriority.Background);
            }
        };
        Closing += (_, e) =>
        {
            if (ShouldHideToTrayOnClose(e.CloseReason))
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            ViewModel.CommitOutputEdit();
            if (hasOpened && IsVisible) SaveGeometry();
            try { settingsService.Save(); } catch (Exception ex) { Program.LogCrash(ex); }
        };

        PickerUi.EnableOnDemand(this);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        agoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        agoTimer.Tick += (_, _) => ViewModel.History.RefreshAgo();

        recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        recordingTimer.Tick += (_, _) => ViewModel.Dictation.TickRecording();
        ViewModel.Dictation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(DictationViewModel.IsRecording)) return;
            if (ViewModel.Dictation.IsRecording)
            {
                if (!recordingTimer.IsEnabled) recordingTimer.Start();
            }
            else
            {
                recordingTimer.Stop();
            }
        };
        if (ViewModel.Dictation.IsRecording) recordingTimer.Start();

        disarmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        disarmTimer.Tick += (_, _) =>
        {
            disarmTimer.Stop();
            ViewModel.History.ClearArmed = false;
            ViewModel.History.DeleteArmed = false;
            ViewModel.Presets.DeleteArmed = false;
        };
        ViewModel.History.PropertyChanged += (_, e) =>
        {
            if ((e.PropertyName == nameof(HistoryViewModel.ClearArmed) && ViewModel.History.ClearArmed) ||
                (e.PropertyName == nameof(HistoryViewModel.DeleteArmed) && ViewModel.History.DeleteArmed))
                RestartDisarmTimer();
            if (e.PropertyName == nameof(HistoryViewModel.DeleteArmed) && !ViewModel.History.DeleteArmed)
                SidebarView.CloseContextMenu();
        };
        ViewModel.Presets.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PresetsViewModel.DeleteArmed) && ViewModel.Presets.DeleteArmed)
                RestartDisarmTimer();
        };

        Closed += (_, _) =>
        {
            closed = true;
            agoTimer.Stop();
            disarmTimer.Stop();
            recordingTimer.Stop();
            DetachHotkeys();
            quickPopup?.Close();
            quickPopup = null;
            quickToast?.Close();
            quickToast = null;
        };
    }

    void RestartDisarmTimer()
    {
        disarmTimer.Stop();
        disarmTimer.Start();
    }

    void ApplySidebarColumn()
    {
        var column = BodyGrid.ColumnDefinitions[0];
        var effectiveMax = EffectiveMaxSidebarWidth();
        column.MaxWidth = effectiveMax;
        if (ViewModel.Chrome.SidebarVisible)
        {
            column.MinWidth = sidebarMinWidth;
            column.Width = new GridLength(Math.Clamp(ViewModel.Chrome.SidebarWidth, sidebarMinWidth, effectiveMax));
        }
        else
        {
            column.MinWidth = 0;
            column.Width = new GridLength(0);
        }
    }

    double EffectiveMaxSidebarWidth()
    {
        // Sidebar splitter (5) + two workspace panes (170 each + 12 outer margins + 12 pane splitter = 376).
        const double minMainWidth = 376 + 5;
        var windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        if (double.IsNaN(windowWidth) || windowWidth <= 0)
            return sidebarMaxWidth;
        return Math.Clamp(windowWidth - minMainWidth, sidebarMinWidth, sidebarMaxWidth);
    }

    /// <summary>Entry point for the --translate smoke test.</summary>
    internal Task TranslateNow() => ViewModel.TranslateAsync();

    internal Task RunExtrasForTest() => ViewModel.RunExtrasAsync();

    // ---- window geometry -------------------------------------------------

    void RestoreGeometry()
    {
        var settings = settingsService.Settings;
        if (settings.WindowWidth >= MinWidth) Width = settings.WindowWidth;
        if (settings.WindowHeight >= MinHeight) Height = settings.WindowHeight;
    }

    /// <summary>Reapplies a saved position only when it still lands on a connected screen, then the
    /// maximized state with it.</summary>
    void RestorePosition()
    {
        var settings = settingsService.Settings;
        if (settings.WindowX is { } x && settings.WindowY is { } y)
        {
            var point = new PixelPoint(x, y);
            if (Screens.ScreenFromPoint(point) is not null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = point;
            }
        }

        if (settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    void SaveGeometry()
    {
        var settings = settingsService.Settings;
        settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState != WindowState.Normal) return;
        settings.WindowWidth = Width;
        settings.WindowHeight = Height;
        settings.WindowX = Position.X;
        settings.WindowY = Position.Y;
    }

    // ---- keyboard --------------------------------------------------------

    async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            var shortcut = MapShortcutKey(e.Key);
            if (shortcut == ShortcutKey.None) return;
            var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            // Never intercept AltGr (Ctrl+Alt on Windows) or OS-level Alt/Win combos.
            if (alt || meta) return;
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var allowPasteShortcut = !IsInOtherTextBox(e.Source);
            if (ViewModel.WillHandleShortcut(shortcut, ctrl, shift, alt, meta, allowPasteShortcut))
                e.Handled = true;
            if (await ViewModel.HandleShortcutAsync(shortcut, ctrl, shift, alt, meta, allowPasteShortcut))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
    }

    bool IsInOtherTextBox(object? source)
    {
        var target = (source as Visual) ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        return target?.FindAncestorOfType<TextBox>(includeSelf: true) is { } tb &&
               !ReferenceEquals(tb, WorkspaceView.InputTextBox);
    }

    static ShortcutKey MapShortcutKey(Key key) => key switch
    {
        Key.Enter => ShortcutKey.Enter,
        Key.K => ShortcutKey.K,
        Key.N => ShortcutKey.N,
        Key.V => ShortcutKey.V,
        Key.C => ShortcutKey.C,
        Key.S => ShortcutKey.S,
        Key.B => ShortcutKey.B,
        Key.OemComma => ShortcutKey.Comma,
        Key.P => ShortcutKey.P,
        Key.Escape => ShortcutKey.Escape,
        >= Key.D1 and <= Key.D9 => ShortcutKey.Digit1 + (key - Key.D1),
        >= Key.NumPad1 and <= Key.NumPad9 => ShortcutKey.Digit1 + (key - Key.NumPad1),
        _ => ShortcutKey.None,
    };

    // ---- settings & drag/drop --------------------------------------------

    async Task OpenOnboardingAsync()
    {
        if (closed || settingsOpen || createOnboardingWindow is null) return;
        settingsOpen = true;
        try
        {
            var window = createOnboardingWindow();
            await window.ShowDialog(this);
            if (closed) return;
            ViewModel.Chrome.SyncTheme();
            ViewModel.RefreshProviderLabel();
            ViewModel.RefreshLanguageCatalogs();
            if (ViewModel.TargetLanguages.FirstOrDefault(l =>
                    string.Equals(l.Iso, settingsService.Settings.TargetLang, StringComparison.OrdinalIgnoreCase)) is { } target)
                ViewModel.TargetSelected = target;
            ViewModel.RefreshSecretDetection(resetAllowed: true);
            WorkspaceView.FocusInput();
        }
        finally
        {
            settingsOpen = false;
        }
    }

    async Task OpenSettingsAsync(int? tab = null)
    {
        if (closed || settingsOpen) return;
        settingsOpen = true;
        var launchOnboarding = false;
        try
        {
            var window = createSettingsWindow();
            if (tab is { } t && window.DataContext is SettingsViewModel vm) vm.SettingsTab = t;
            await window.ShowDialog(this);
            // A hot profile swap closes this window while Settings is open; never re-apply the old
            // profile's theme over the newly active window's theme.
            if (closed) return;
            launchOnboarding = window.OnboardingRequested;
            ViewModel.Chrome.SyncTheme();
            ViewModel.Chrome.SidebarWidth = settingsService.Settings.SidebarWidth;
            ViewModel.RefreshProviderLabel();
            ViewModel.Presets.Reload();
            ViewModel.RefreshGlossary();
            ViewModel.RefreshLanguageCatalogs();
            ViewModel.RefreshSecretDetection(resetAllowed: true);
        }
        finally
        {
            settingsOpen = false;
        }
        if (launchOnboarding && !closed && createOnboardingWindow is not null)
            await OpenOnboardingAsync();
    }

    /// <summary>One MB of text is plenty for the source box (it warns past 20 000 chars); a bigger file is refused, not loaded.</summary>
    const long MaxDropBytes = 1024 * 1024;

    void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer is { } data && SupportsDrop(data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    static bool SupportsDrop(IDataTransfer data) =>
        data.Formats.Contains(DataFormat.Text) || data.Formats.Contains(DataFormat.File);

    async void OnDrop(object? sender, DragEventArgs e)
    {
        await SafeUi.Guard(async () =>
        {
            if (e.DataTransfer is not { } data) return;
            if (data.TryGetText() is { Length: > 0 } text)
            {
                ViewModel.InputText = text;
                WorkspaceView.FocusInput();
            }
            else if (data.TryGetFiles() is { Length: > 0 } files)
            {
                await LoadDroppedFileAsync(files[0]);
            }
            else return;
            e.Handled = true;
        });
    }

    async Task LoadDroppedFileAsync(IStorageItem item)
    {
        if (item is not IStorageFile file) return;
        try
        {
            string text;
            var localPath = file.TryGetLocalPath();
            if (localPath is not null)
            {
                if (StoreFile.IsSymlinkOrHasSymlinkParent(localPath))
                {
                    ViewModel.Status = Loc.T("Main_DropSymlinkError", file.Name);
                    ViewModel.IsError = true;
                    return;
                }
                text = await StoreFile.ReadAllTextCappedAsync(localPath, MaxDropBytes, rejectSymlinks: true);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, MaxDropBytes);
            }
            if (text.Length == 0)
            {
                ViewModel.Status = Loc.T("Main_DropEmptyError", file.Name);
                return;
            }
            ViewModel.InputText = text;
            WorkspaceView.FocusInput();
        }
        catch (InvalidDataException)
        {
            ViewModel.Status = Loc.T("Main_DropTooLargeError", file.Name);
            ViewModel.IsError = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.Status = Loc.T("Main_DropReadError", file.Name);
            ViewModel.IsError = true;
        }
    }

    // ---- streaming -------------------------------------------------------

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranslateViewModel.OutputText) && ViewModel.IsBusy)
            WorkspaceView.ScrollOutputToEndIfPinned();
    }

    // ---- global quick translate & tray -----------------------------------

    internal void AttachHotkeys()
    {
        if (hotkeysAttached || closed || hotkeyService is null) return;
        if (OperatingSystem.IsWindows() && (TryGetPlatformHandle()?.Handle ?? IntPtr.Zero) == IntPtr.Zero)
            return;
        hotkeysAttached = true;
        hotkeyService.QuickTranslateRequested += OnQuickTranslateRequested;
        hotkeyService.RegistrationStatusChanged += OnHotkeyRegistrationStatusChanged;
        hotkeyService.Attach(this);
        if (hotkeyService.RegistrationError is { Length: > 0 } regError)
        {
            activeHotkeyError = regError;
            ViewModel.Status = regError;
            ViewModel.IsError = true;
        }
    }

    internal void DetachHotkeys()
    {
        if (!hotkeysAttached || hotkeyService is null) return;
        hotkeysAttached = false;
        hotkeyService.QuickTranslateRequested -= OnQuickTranslateRequested;
        hotkeyService.RegistrationStatusChanged -= OnHotkeyRegistrationStatusChanged;
        hotkeyService.Detach();
    }

    internal bool ShouldHideToTrayOnClose(WindowCloseReason reason)
    {
        if (allowClose || closed) return false;
        if (Application.Current is App { IsSwitching: true } or App { IsUpdating: true } or App { IsExiting: true })
            return false;
        if (reason is not (WindowCloseReason.WindowClosing or WindowCloseReason.Undefined))
            return false;
        if (!settingsService.Settings.MinimizeToTray) return false;
        return CanMinimizeToTrayHost?.Invoke() ?? false;
    }

    internal void AllowClose() => allowClose = true;

    internal void ForceClose()
    {
        allowClose = true;
        if (!closed) Close();
    }

    internal void HideToTray()
    {
        if (closed || settingsOpen) return;
        ViewModel.CommitOutputEdit();
        if (hasOpened && IsVisible) SaveGeometry();
        try { settingsService.Save(); } catch (Exception ex) { Program.LogCrash(ex); }
        agoTimer.Stop();
        Hide();
        TrayStateChanged?.Invoke();
    }

    internal void ShowFromTray()
    {
        if (closed) return;
        if (!IsVisible) Show();
        ViewModel.History.RefreshAgo();
        if (!agoTimer.IsEnabled) agoTimer.Start();
        if (WindowState == WindowState.Minimized)
            WindowState = settingsService.Settings.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
        WorkspaceView.FocusInput();
        TrayStateChanged?.Invoke();
    }

    internal void OpenSettingsFromTray()
    {
        if (closed) return;
        ShowFromTray();
        _ = SafeUi.Guard(() => OpenSettingsAsync());
    }

    bool CanOpenQuickTranslate
    {
        get
        {
            if (closed || createQuickTranslateWindow is null) return false;
            return Application.Current is not App app || (!app.IsSwitching && !app.IsUpdating && !app.IsExiting);
        }
    }

    internal void OpenQuickTranslateFromTray(bool fromClipboard)
    {
        if (!CanOpenQuickTranslate) return;
        _ = SafeUi.Guard(() => HandleTrayQuickTranslateAsync(fromClipboard));
    }

    async Task HandleTrayQuickTranslateAsync(bool fromClipboard)
    {
        if (!CanOpenQuickTranslate || createQuickTranslateWindow is null) return;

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
            if (fromClipboard && (Clipboard ?? popup.Clipboard) is { } cb)
                text = (await GlobalHotkeyService.TryReadClipboardTextAsync(cb))?.Trim() ?? "";

            if (gen != quickTriggerGen || !CanOpenQuickTranslate)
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

    void OnHotkeyRegistrationStatusChanged(string? error)
    {
        if (closed) return;
        if (string.IsNullOrEmpty(error))
        {
            if (activeHotkeyError is not null &&
                string.Equals(ViewModel.Status, activeHotkeyError, StringComparison.Ordinal))
            {
                ViewModel.Status = "";
                ViewModel.IsError = false;
            }
            activeHotkeyError = null;
            return;
        }

        activeHotkeyError = error;
        ViewModel.Status = error;
        ViewModel.IsError = true;
    }

    void OnQuickTranslateRequested(QuickTranslateTrigger trigger)
    {
        if (!CanOpenQuickTranslate) return;
        _ = SafeUi.Guard(() => HandleQuickTranslateAsync(trigger));
    }

    internal async Task HandleQuickTranslateAsync(QuickTranslateTrigger trigger)
    {
        if (!CanOpenQuickTranslate || createQuickTranslateWindow is null) return;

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
                if (gen != quickTriggerGen || !CanOpenQuickTranslate)
                    return;

                if (ok)
                {
                    var sensitive = vm.HasSecretWarning ||
                        SecretGuard.Detect(vm.OutputText, settingsService.Settings.BuildSecretGuardOptions()) is not null;
                    var pasted = await hotkeyService.PasteToWindowAsync(trigger.TargetWindow, vm.OutputText, Clipboard ?? popup.Clipboard,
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
            var cb = Clipboard ?? popup.Clipboard;
            var sensitive = vm.HasSecretWarning ||
                SecretGuard.Detect(text, settingsService.Settings.BuildSecretGuardOptions()) is not null;
            if (hotkeyService is not null)
                _ = SafeUi.Guard(() => hotkeyService.TryCopyTextAsync(text, cb, sensitive));
            else if (cb is not null)
                _ = SafeUi.Guard(() => GlobalHotkeyService.TrySetClipboardTextAsync(cb, text, sensitive));
        };
        vm.InsertAsync = (hwnd, text) =>
        {
            if (hotkeyService is null)
                return Task.FromResult(false);
            var sensitive = vm.HasSecretWarning ||
                SecretGuard.Detect(text, settingsService.Settings.BuildSecretGuardOptions()) is not null;
            return hotkeyService.PasteToWindowAsync(hwnd, text, Clipboard ?? popup.Clipboard,
                expectedPid: trigger.TargetPid, sensitive: sensitive);
        };
        vm.OpenInMainRequested += (src, from, to, entry) =>
        {
            if (closed) return;
            ViewModel.LoadFromQuickTranslate(src, from, to, entry);
            ShowFromTray();
        };
        vm.OpenSettingsRequested += tab =>
        {
            if (closed) return;
            ShowFromTray();
            _ = SafeUi.Guard(() => OpenSettingsAsync(tab));
        };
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
}
