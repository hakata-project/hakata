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

    /// <summary>The keyboard shortcuts' window-side capabilities (see TranslateViewModel.Keyboard.cs).</summary>
    void TranslateViewModel.IKeyboardHost.FocusInput() => WorkspaceView.FocusInput();
    Task TranslateViewModel.IKeyboardHost.OpenSettingsAsync() => OpenSettingsAsync();
    async Task<string?> TranslateViewModel.IKeyboardHost.GetClipboardTextAsync() =>
        Clipboard is { } cb ? await cb.TryGetTextAsync() : null;
    Task TranslateViewModel.IKeyboardHost.SetClipboardTextAsync(string text) =>
        Clipboard is { } cb ? cb.SetTextAsync(text) : Task.CompletedTask;

    readonly DispatcherTimer agoTimer;
    readonly DispatcherTimer disarmTimer;
    readonly DispatcherTimer recordingTimer;
    readonly double sidebarMinWidth;
    readonly double sidebarMaxWidth;
    bool closed;
    bool settingsOpen;
    internal TranslateViewModel ViewModel { get; }
    internal TextBox NewPresetBox => OptionsBarView.PresetNameInput;

    /// <summary>XAML designer entry point; the app resolves the real graph in <see cref="AppServices"/>.</summary>
    public MainWindow() : this(AppServices.Create()) { }

    MainWindow(IServiceProvider services) : this(
        services.GetRequiredService<SettingsService>(),
        services.GetRequiredService<TranslateViewModel>(),
        services.GetRequiredService<Func<SettingsWindow>>()) { }

    public MainWindow(SettingsService settingsService, TranslateViewModel viewModel, Func<SettingsWindow> createSettingsWindow)
    {
        this.settingsService = settingsService;
        this.createSettingsWindow = createSettingsWindow;
        ViewModel = viewModel;
        ViewModel.KeyboardHost = this;

        InitializeComponent();
        DataContext = ViewModel;

        var profile = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
        if (profile != Profiles.DefaultName) Title = $"Hakata — {profile}";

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
        ApplySidebarColumn();

        HeaderView.SettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync());
        HeaderView.ProfilesSettingsRequested += async (_, _) => await SafeUi.Guard(() => OpenSettingsAsync(4));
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
            RestorePosition();
            WorkspaceView.FocusInput();
            if (!settingsService.Settings.HasProvider)
                Dispatcher.UIThread.Post(() => _ = SafeUi.Guard(() => OpenSettingsAsync()), DispatcherPriority.Background);
        };
        Closing += (_, _) =>
        {
            ViewModel.CommitOutputEdit();
            SaveGeometry();
            try { settingsService.Save(); } catch (Exception ex) { Program.LogCrash(ex); }
        };

        PickerUi.EnableOnDemand(this);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        agoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        agoTimer.Tick += (_, _) => ViewModel.History.RefreshAgo();
        agoTimer.Start();

        recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        recordingTimer.Tick += (_, _) => ViewModel.Dictation.TickRecording();
        recordingTimer.Start();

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

        Closed += (_, _) => { closed = true; agoTimer.Stop(); disarmTimer.Stop(); recordingTimer.Stop(); };
    }

    void RestartDisarmTimer()
    {
        disarmTimer.Stop();
        disarmTimer.Start();
    }

    void ApplySidebarColumn()
    {
        var column = BodyGrid.ColumnDefinitions[0];
        if (ViewModel.Chrome.SidebarVisible)
        {
            column.MinWidth = sidebarMinWidth;
            column.Width = new GridLength(Math.Clamp(ViewModel.Chrome.SidebarWidth, sidebarMinWidth, sidebarMaxWidth));
        }
        else
        {
            column.MinWidth = 0;
            column.Width = new GridLength(0);
        }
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
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (await ViewModel.HandleShortcutAsync(shortcut, ctrl, shift))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Program.LogCrash(ex);
        }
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

    async Task OpenSettingsAsync(int? tab = null)
    {
        if (closed || settingsOpen) return;
        settingsOpen = true;
        try
        {
            var window = createSettingsWindow();
            if (tab is { } t && window.DataContext is SettingsViewModel vm) vm.SettingsTab = t;
            await window.ShowDialog(this);
            // A hot profile swap closes this window while Settings is open; never re-apply the old
            // profile's theme over the newly active window's theme.
            if (closed) return;
            ViewModel.Chrome.SyncTheme();
            ViewModel.Chrome.SidebarWidth = settingsService.Settings.SidebarWidth;
            ViewModel.RefreshProviderLabel();
            ViewModel.Presets.Reload();
            ViewModel.RefreshGlossary();
        }
        finally
        {
            settingsOpen = false;
        }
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

    static bool IsSymlink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return false;
        }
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
                if (IsSymlink(localPath))
                {
                    ViewModel.Status = $"{file.Name} is a symbolic link and will not be opened";
                    ViewModel.IsError = true;
                    return;
                }
                text = await StoreFile.ReadAllTextCappedAsync(localPath, MaxDropBytes);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, MaxDropBytes);
            }
            if (text.Length == 0)
            {
                ViewModel.Status = $"{file.Name} is empty";
                return;
            }
            ViewModel.InputText = text;
            WorkspaceView.FocusInput();
        }
        catch (InvalidDataException)
        {
            ViewModel.Status = $"{file.Name} is too large to load";
            ViewModel.IsError = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.Status = $"Could not read {file.Name}";
            ViewModel.IsError = true;
        }
    }

    // ---- streaming -------------------------------------------------------

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranslateViewModel.OutputText) && ViewModel.IsBusy)
            WorkspaceView.ScrollOutputToEndIfPinned();
    }
}
