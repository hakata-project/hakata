using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views.Main;

namespace Hakata.Views;

public partial class MainWindow : Window, TranslateViewModel.IKeyboardHost
{
    readonly SettingsService settingsService;
    readonly Func<SettingsWindow> createSettingsWindow;
    readonly Func<OnboardingWindow>? createOnboardingWindow;
    readonly GlobalHotkeyService? hotkeyService;
    readonly QuickTranslateCoordinator quickTranslate;
    internal QuickTranslateWindow? QuickPopup => quickTranslate.QuickPopup;
    internal Task WhenQuickTranslateIdleAsync() => quickTranslate.WhenIdleAsync();
    string? activeHotkeyError;
    internal string? ActiveHotkeyError => activeHotkeyError;
    bool wasMaximizedBeforeTray;

    /// <summary>The keyboard shortcuts' window-side capabilities (see TranslateViewModel.Keyboard.cs).</summary>
    void TranslateViewModel.IKeyboardHost.FocusInput() => WorkspaceView.FocusInput();
    Task TranslateViewModel.IKeyboardHost.OpenSettingsAsync() => OpenSettingsAsync();
    Task<bool> TranslateViewModel.IKeyboardHost.TriggerInsightsShortcutAsync() => WorkspaceView.TriggerInsightsShortcutAsync();
    void TranslateViewModel.IKeyboardHost.OpenQuickTranslate() => OpenQuickTranslateFromTray(fromClipboard: false);
    async Task<string?> TranslateViewModel.IKeyboardHost.GetClipboardTextAsync() =>
        Clipboard is { } cb ? await cb.TryGetTextAsync() : null;
    async Task<bool> TranslateViewModel.IKeyboardHost.SetClipboardTextAsync(string text)
    {
        if (hotkeyService is not null)
            return await hotkeyService.TryCopyTextAsync(text, Clipboard);
        if (Clipboard is not { } cb) return false;
        try
        {
            await cb.SetTextAsync(text);
            return true;
        }
        catch
        {
            return false;
        }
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

    /// <summary>Runs <paramref name="action"/> now, or once the window first appears after a start in the tray.</summary>
    internal void RunWhenVisible(Action action)
    {
        if (IsVisible)
        {
            action();
            return;
        }

        void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != IsVisibleProperty || !IsVisible) return;
            PropertyChanged -= OnPropertyChanged;
            // the window is still opening here; a dialog needs it fully shown
            Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
        }
        PropertyChanged += OnPropertyChanged;
    }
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
        ViewModel = viewModel;
        ViewModel.KeyboardHost = this;
        quickTranslate = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService,
            createQuickTranslateWindow,
            () => Clipboard,
            () => closed,
            (src, from, to, entry, outputOverride, insightsOverride, insightsFromFullScan, outputIsStale) =>
            {
                if (closed) return;
                ViewModel.LoadFromQuickTranslate(src, from, to, entry, outputOverride, insightsOverride, insightsFromFullScan, outputIsStale);
                ShowFromTray();
            },
            tab =>
            {
                if (closed) return;
                ShowFromTray();
                _ = SafeUi.Guard(() => OpenSettingsAsync(tab));
            });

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
            if (e.PropertyName == nameof(ChromeViewModel.SidebarVisible) &&
                !ViewModel.Chrome.SidebarVisible &&
                SidebarView.IsKeyboardFocusWithin)
                WorkspaceView.FocusInput();
        };
        SidebarSplitter.DragCompleted += (_, _) =>
            ViewModel.Chrome.SidebarWidth = BodyGrid.ColumnDefinitions[0].ActualWidth;
        SizeChanged += (_, _) => ApplySidebarColumn();
        PositionChanged += (_, _) => WorkspaceView.HandleHostWindowPositionChanged();
        Deactivated += (_, _) => WorkspaceView.HandleHostWindowDeactivated();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                WorkspaceView.TryCloseWordInsightPopover();
        };
        ApplySidebarColumn();

        HeaderView.SettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync());
        HeaderView.ProfilesSettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync(8));
        HeaderView.QuickTranslateRequested += (_, _) => OpenQuickTranslateFromTray(fromClipboard: false);
        FooterView.NewRequested += (_, _) => ViewModel.NewTranslationCommand.Execute(null);
        FooterView.StatusLinkRequested += async (_, tab) => await SafeUi.Guard(() => OpenSettingsAsync(tab));

        WindowGeometryHelper.RestoreGeometry(this, settingsService.Settings);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Visual source && !WorkspaceView.IsVisualAncestorOf(source)) // clicks inside it are its own
                WorkspaceView.TryCancelInsightPick();
        }, RoutingStrategies.Tunnel);

        agoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        agoTimer.Tick += (_, _) => ViewModel.History.RefreshAgo();

        Opened += (_, _) =>
        {
            hasOpened = true;
            if (!agoTimer.IsEnabled) agoTimer.Start();
            WindowGeometryHelper.RestorePosition(this, settingsService.Settings);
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
            ViewModel.SavePendingDraftOnClose();
            if (hasOpened && IsVisible) WindowGeometryHelper.SaveGeometry(this, settingsService.Settings);
            try { settingsService.Save(); } catch (Exception ex) { Log.Error("saving the settings on close failed", ex); }
        };

        PickerUi.EnableOnDemand(this);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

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
            ViewModel.History.Disarm();
            ViewModel.Presets.DeleteArmed = false;
        };
        ViewModel.History.PropertyChanged += (_, e) =>
        {
            if ((e.PropertyName == nameof(HistoryViewModel.ClearArmed) && ViewModel.History.ClearArmed) ||
                (e.PropertyName == nameof(HistoryViewModel.DeleteArmed) && ViewModel.History.DeleteArmed) ||
                (e.PropertyName == nameof(HistoryViewModel.ClearDraftsArmed) && ViewModel.History.ClearDraftsArmed))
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
            ViewModel.Dictation.DiscardRecording(silent: true);
            ViewModel.Dictation.Cancel(silent: true);
            ViewModel.Speak.Cancel(silent: true);
            ViewModel.Cancel(speak: false, silentDictation: true, silentSpeak: true);
            DetachHotkeys();
            quickTranslate.CloseAll();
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

    // ---- keyboard --------------------------------------------------------

    async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            var shortcut = MapShortcutKey(e.Key);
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

            if (!HasOpenLightDismissPopupOrFlyout() && WorkspaceView.TryUndoOutput(e))
            {
                e.Handled = true;
                return;
            }
            if (shortcut == ShortcutKey.None) return;
            // Never intercept AltGr (Ctrl+Alt on Windows) or non-primary OS modifiers.
            if (ShortcutPlatform.HasDisallowedExtraModifiers(e.KeyModifiers)) return;
            if (shortcut == ShortcutKey.Escape && !ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) && !shift &&
                (WorkspaceView.TryCloseWordInsightPopover() || WorkspaceView.TryCancelInsightPick()))
            {
                e.Handled = true;
                return;
            }
            if (shortcut != ShortcutKey.Escape && HasOpenLightDismissPopupOrFlyout())
                return;
            if (shortcut == ShortcutKey.Escape && !ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) && !shift && !HasOpenPopupOrFlyout() &&
                IsInOptionsBar(e.Source) && ViewModel.Presets.DeleteArmed)
            {
                ViewModel.Presets.DeleteArmed = false;
                e.Handled = true;
                return;
            }
            var allowPasteShortcut = !IsInOtherTextBox(e.Source);
            var allowWorkspaceShortcuts = !IsInAuxiliaryInput(e.Source);
            var allowEscapeCancel = shortcut != ShortcutKey.Escape || ShouldAllowEscapeCancel(e.Source);
            if (ViewModel.WillHandleShortcut(shortcut, ctrl, shift, alt, meta, allowPasteShortcut, allowWorkspaceShortcuts, allowEscapeCancel))
                e.Handled = true;
            if (await ViewModel.HandleShortcutAsync(shortcut, ctrl, shift, alt, meta, allowPasteShortcut, allowWorkspaceShortcuts, allowEscapeCancel))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Log.Error("a keyboard shortcut failed", ex);
        }
    }

    bool IsInOtherTextBox(object? source)
    {
        var target = (source as Visual) ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        return target?.FindAncestorOfType<TextBox>(includeSelf: true) is { } tb &&
               !ReferenceEquals(tb, WorkspaceView.InputTextBox);
    }

    bool IsInOptionsBar(object? source)
    {
        var target = (source as Visual) ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        return target?.FindAncestorOfType<TranslationOptionsBar>(includeSelf: true) is not null;
    }

    bool IsInAuxiliaryInput(object? source)
    {
        var target = (source as Visual) ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        if (target is null) return false;
        if (target.FindAncestorOfType<FlyoutPresenter>(includeSelf: true) is not null ||
            target.FindAncestorOfType<PopupRoot>(includeSelf: true) is not null)
            return true;
        if (target.FindAncestorOfType<TextBox>(includeSelf: true) is { } tb &&
            (ReferenceEquals(tb, OptionsBarView.PresetNameInput) ||
             tb.FindAncestorOfType<HistorySidebar>(includeSelf: true) is not null))
            return true;
        return false;
    }

    bool ShouldAllowEscapeCancel(object? source)
    {
        if (HasOpenPopupOrFlyout()) return false;
        var target = (source as Visual) ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        if (target is null) return true;
        if (target.FindAncestorOfType<FlyoutPresenter>(includeSelf: true) is not null ||
            target.FindAncestorOfType<PopupRoot>(includeSelf: true) is not null)
            return false;
        if (target.FindAncestorOfType<TranslationOptionsBar>(includeSelf: true) is not null &&
            ViewModel.Presets.DeleteArmed)
            return false;
        if (target.FindAncestorOfType<HistorySidebar>(includeSelf: true) is not null)
        {
            if (ViewModel.History.ClearArmed || ViewModel.History.DeleteArmed || ViewModel.History.ClearDraftsArmed)
                return false;
            if (target.FindAncestorOfType<TextBox>(includeSelf: true) is not null && ViewModel.History.HasSearchText)
                return false;
            if (target.FindAncestorOfType<ListBox>(includeSelf: true) is not null &&
                (ViewModel.History.Selection.Count > 0 || ViewModel.History.SelectedEntry is not null || ViewModel.History.SelectedDraft is not null))
                return false;
        }
        return true;
    }

    bool HasOpenPopupOrFlyout() => HasOpenPopupOrFlyout(lightDismissOnly: false);

    bool HasOpenLightDismissPopupOrFlyout() => HasOpenPopupOrFlyout(lightDismissOnly: true);

    bool HasOpenPopupOrFlyout(bool lightDismissOnly)
    {
        if (ViewModel.History.IsContextMenuOpen) return true;
        foreach (var visual in this.GetVisualDescendants())
        {
            switch (visual)
            {
                case IDropDownControl { IsDropDownOpen: true }:
                case ComboBox { IsDropDownOpen: true }:
                case Button { Flyout.IsOpen: true }:
                    return true;
                case Popup { IsOpen: true } popup:
                    if (!lightDismissOnly || popup.IsLightDismissEnabled)
                        return true;
                    break;
            }
            if (visual is Control c &&
                (FlyoutBase.GetAttachedFlyout(c)?.IsOpen == true ||
                 c.ContextMenu?.IsOpen == true ||
                 c.ContextFlyout?.IsOpen == true))
                return true;
        }
        return false;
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
        Key.I => ShortcutKey.I,
        Key.OemComma => ShortcutKey.Comma,
        Key.P => ShortcutKey.P,
        Key.Q => ShortcutKey.Q,
        Key.Escape => ShortcutKey.Escape,
        >= Key.D1 and <= Key.D9 => ShortcutKey.Digit1 + (key - Key.D1),
        >= Key.NumPad1 and <= Key.NumPad9 => ShortcutKey.Digit1 + (key - Key.NumPad1),
        _ => ShortcutKey.None,
    };

    // ---- settings & drag/drop --------------------------------------------

    void CloseTransientPopups()
    {
        WorkspaceView.TryCloseWordInsightPopover();
        SidebarView.CloseContextMenu();
        foreach (var visual in this.GetVisualDescendants())
        {
            switch (visual)
            {
                case IDropDownControl { IsDropDownOpen: true } dd:
                    dd.IsDropDownOpen = false;
                    break;
                case ComboBox { IsDropDownOpen: true } cb:
                    cb.IsDropDownOpen = false;
                    break;
                case Button { Flyout: { IsOpen: true } btnFlyout }:
                    btnFlyout.Hide();
                    break;
                case Popup { IsOpen: true } popup:
                    popup.IsOpen = false;
                    break;
            }
            if (visual is Control c)
            {
                if (FlyoutBase.GetAttachedFlyout(c) is { IsOpen: true } attached)
                    attached.Hide();
                if (c.ContextMenu is { IsOpen: true } menu)
                    menu.Close();
                if (c.ContextFlyout is { IsOpen: true } contextFlyout)
                    contextFlyout.Hide();
            }
        }
    }

    async Task OpenOnboardingAsync()
    {
        if (closed || settingsOpen || createOnboardingWindow is null) return;
        if (OwnedWindows.Any(w => w.IsVisible)) return;
        CloseTransientPopups();
        settingsOpen = true;
        try
        {
            var window = createOnboardingWindow();
            await window.ShowDialog(this);
            if (closed) return;
            RefreshAfterSettingsChanged(selectDefaultTarget: true);
            WorkspaceView.FocusInput();
        }
        finally
        {
            settingsOpen = false;
        }
    }

    async Task OpenSettingsAsync(int? tab = null)
    {
        if (closed) return;
        if (settingsOpen)
        {
            if (OwnedWindows.OfType<SettingsWindow>().FirstOrDefault(w => w.IsVisible) is { } existingSettings)
            {
                if (tab is { } requestedTab && existingSettings.DataContext is SettingsViewModel existingVm)
                    existingVm.SettingsTab = requestedTab;
                existingSettings.Activate();
            }
            else
            {
                OwnedWindows.LastOrDefault(w => w.IsVisible)?.Activate();
            }
            return;
        }
        if (OwnedWindows.LastOrDefault(w => w.IsVisible) is { } existingOwned)
        {
            existingOwned.Activate();
            return;
        }
        CloseTransientPopups();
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
            RefreshAfterSettingsChanged();
        }
        finally
        {
            settingsOpen = false;
        }
        if (launchOnboarding && !closed && createOnboardingWindow is not null)
            await OpenOnboardingAsync();
    }

    void RefreshAfterSettingsChanged(bool selectDefaultTarget = false)
    {
        ViewModel.Chrome.SyncTheme();
        ViewModel.Chrome.SidebarWidth = settingsService.Settings.SidebarWidth;
        ViewModel.RefreshProviderLabel(showStaleStatus: true);
        ViewModel.Presets.Reload();
        ViewModel.RefreshGlossary();
        ViewModel.RefreshLanguageCatalogs();
        if (selectDefaultTarget && ViewModel.TargetLanguages.FirstOrDefault(l =>
                string.Equals(l.Iso, settingsService.Settings.TargetLang, StringComparison.OrdinalIgnoreCase)) is { } target)
            ViewModel.TargetSelected = target;
        ViewModel.RefreshSecretDetection(resetAllowed: true);
    }

    void SetDragHighlight(bool visible)
    {
        if (DropHighlightOverlay.IsVisible != visible)
            DropHighlightOverlay.IsVisible = visible;
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        var supported = e.DataTransfer is { } data && SupportsDrop(data);
        e.DragEffects = supported ? DragDropEffects.Copy : DragDropEffects.None;
        SetDragHighlight(supported);
        e.Handled = true;
    }

    void OnDragLeave(object? sender, DragEventArgs e) => SetDragHighlight(false);

    static bool SupportsDrop(IDataTransfer data) =>
        data.Formats.Contains(DataFormat.Text) || data.Formats.Contains(DataFormat.File);

    void ClearStatusBeforeDropOrPaste()
    {
        if (ViewModel.IsError || (!ViewModel.IsBusy && !ViewModel.Dictation.IsRecording && !ViewModel.Dictation.IsTranscribing))
        {
            ViewModel.Status = "";
            ViewModel.IsError = false;
        }
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        try
        {
            await SafeUi.Guard(async () =>
            {
                if (e.DataTransfer is not { } data) return;
                if (data.TryGetFiles() is { Length: > 0 } files)
                {
                    if (await DropFileLoader.LoadDroppedFileAsync(files[0]) is not { } result)
                        return;
                    if (result.Text is not null)
                    {
                        ClearStatusBeforeDropOrPaste();
                        ViewModel.InputText = result.Text;
                        if (files.Length > 1)
                        {
                            ViewModel.Status = Loc.T("Main_DropMultiFileNotice", files[0].Name, files.Length - 1);
                            ViewModel.IsError = false;
                        }
                        WorkspaceView.FocusInput();
                    }
                    else if (result.StatusMessage is not null)
                    {
                        ViewModel.Status = result.StatusMessage;
                        ViewModel.IsError = result.IsError;
                    }
                }
                else if (data.TryGetText() is { Length: > 0 } text)
                {
                    ClearStatusBeforeDropOrPaste();
                    ViewModel.InputText = text;
                    WorkspaceView.FocusInput();
                }
                else return;
                e.Handled = true;
            });
        }
        finally
        {
            SetDragHighlight(false);
        }
    }

    // ---- streaming -------------------------------------------------------

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranslateViewModel.IsBusy) && ViewModel.IsStreamingToShown)
            WorkspaceView.ResetOutputScrollPin();
        else if (e.PropertyName == nameof(TranslateViewModel.OutputText) && ViewModel.IsStreamingToShown)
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
        if (!hotkeyService.IsWaylandDesktopIntegrationMissing &&
            hotkeyService.RegistrationError is { Length: > 0 } regError)
        {
            activeHotkeyError = regError;
            ViewModel.Status = regError;
            ViewModel.StatusSettingsTab = SettingsValidator.QuickTranslateTab;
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
        if (Application.Current is App { IsTransitioning: true })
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
        WorkspaceView.TryCloseWordInsightPopover();
        ViewModel.Dictation.DiscardRecording(silent: true);
        ViewModel.Dictation.Cancel(silent: true);
        ViewModel.Speak.Cancel(silent: true);
        ViewModel.CommitOutputEdit();
        wasMaximizedBeforeTray = WindowState == WindowState.Maximized;
        if (hasOpened && IsVisible) WindowGeometryHelper.SaveGeometry(this, settingsService.Settings);
        try { settingsService.Save(); } catch (Exception ex) { Log.Error("saving the settings on hiding to the tray failed", ex); }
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
            WindowState = wasMaximizedBeforeTray || settingsService.Settings.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
        else if (wasMaximizedBeforeTray && WindowState == WindowState.Normal)
            WindowState = WindowState.Maximized;
        wasMaximizedBeforeTray = false;
        Activate();
        if (OperatingSystem.IsMacOS())
            MacOsInterop.ActivateCurrentApp();
        var topDialog = OwnedWindows.LastOrDefault(w => w.IsVisible);
        if (topDialog is not null)
            topDialog.Activate();
        else
            WorkspaceView.FocusInput();
        TrayStateChanged?.Invoke();
    }

    internal void OpenSettingsFromTray()
    {
        if (closed) return;
        ShowFromTray();
        _ = SafeUi.Guard(() => OpenSettingsAsync());
    }

    internal void OpenQuickTranslateFromTray(bool fromClipboard)
    {
        if (!quickTranslate.CanOpen || TrayController.HasOpenModalDialog(this)) return;
        _ = SafeUi.Guard(() => quickTranslate.HandleTrayQuickTranslateAsync(fromClipboard));
    }

    void OnHotkeyRegistrationStatusChanged(string? error)
    {
        if (closed) return;
        if (string.IsNullOrEmpty(error) ||
            (hotkeyService?.IsWaylandDesktopIntegrationMissing == true &&
             string.Equals(error, hotkeyService.RegistrationError, StringComparison.Ordinal)))
        {
            if (activeHotkeyError is not null &&
                string.Equals(ViewModel.Status, activeHotkeyError, StringComparison.Ordinal))
            {
                ViewModel.Status = "";
                ViewModel.IsError = false;
            }
            activeHotkeyError = null;
            TrayStateChanged?.Invoke();
            return;
        }

        activeHotkeyError = error;
        ViewModel.Status = error;
        ViewModel.StatusSettingsTab = SettingsValidator.QuickTranslateTab;
        ViewModel.IsError = true;
        TrayStateChanged?.Invoke();
    }

    void OnQuickTranslateRequested(QuickTranslateTrigger trigger)
    {
        Log.Debug($"quick translation requested by {(trigger.FromDoubleCopy ? "double copy" : "hotkey")}, " +
            $"{trigger.Text.Length} characters selected");
        if (!quickTranslate.CanOpen || TrayController.HasOpenModalDialog(this)) return;
        _ = SafeUi.Guard(() => quickTranslate.HandleQuickTranslateAsync(trigger));
    }

    internal Task HandleQuickTranslateAsync(QuickTranslateTrigger trigger) =>
        quickTranslate.HandleQuickTranslateAsync(trigger);
}
