using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Views;

namespace Hakata.Services;

/// <summary>
/// Manages the application's system tray icon, notification-area quick menu, and live
/// visibility sync with <see cref="SettingsService"/> across profile switches.
/// </summary>
public sealed class TrayController : IDisposable
{
    static readonly string[] TrayLaunchFlags = ["--tray", "--minimized", "--hidden"];

    readonly Application app;
    readonly Action onExitRequested;
    readonly Func<bool>? isTrayHostAvailable;
    readonly LinuxTrayWatcherProbe? trayProbe;
    bool forceShowForSession;
    readonly NativeMenu menu;
    readonly NativeMenuItem toggleWindowItem;
    readonly NativeMenuItem quickTranslateItem;
    readonly NativeMenuItem translateClipboardItem;
    readonly NativeMenuItem settingsItem;
    readonly NativeMenuItem exitItem;

    TrayIcon? trayIcon;
    MainWindow? currentWindow;
    INotifyCollectionChanged? currentOwnedWindows;
    SettingsService? currentSettings;
    string currentProfileName = Profiles.DefaultName;
    bool disposed;

    public TrayController(
        Application app,
        bool forceShowForSession,
        Action onExitRequested,
        Func<bool>? isTrayHostAvailable = null)
    {
        this.app = app;
        this.forceShowForSession = forceShowForSession;
        this.onExitRequested = onExitRequested;
        this.isTrayHostAvailable = isTrayHostAvailable;

        toggleWindowItem = new NativeMenuItem(Loc.T("Tray_ShowHakata"));
        toggleWindowItem.Click += (_, _) => OnToggleWindow();

        quickTranslateItem = new NativeMenuItem(Loc.T("Tray_QuickTranslate"));
        quickTranslateItem.Click += (_, _) => currentWindow?.OpenQuickTranslateFromTray(fromClipboard: false);

        translateClipboardItem = new NativeMenuItem(Loc.T("Tray_TranslateClipboard"));
        translateClipboardItem.Click += (_, _) => currentWindow?.OpenQuickTranslateFromTray(fromClipboard: true);

        settingsItem = new NativeMenuItem(Loc.T("Tray_Settings"));
        settingsItem.Click += (_, _) => currentWindow?.OpenSettingsFromTray();

        exitItem = new NativeMenuItem(Loc.T("Tray_Exit"));
        exitItem.Click += (_, _) => this.onExitRequested();

        menu = new NativeMenu();
        menu.Items.Add(toggleWindowItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quickTranslateItem);
        menu.Items.Add(translateClipboardItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);
        menu.Opening += (_, _) => RefreshMenuState();

        Loc.Instance.LanguageChanged += OnLanguageChanged;

        if (isTrayHostAvailable is null &&
            LinuxSession.CurrentCapabilities.DisplayServer is LinuxDisplayServer.Wayland or LinuxDisplayServer.X11)
        {
            trayProbe = new LinuxTrayWatcherProbe();
            trayProbe.AvailabilityChanged += OnTrayProbeAvailabilityChanged;
            _ = StartTrayProbeAsync(trayProbe);
        }
    }

    public bool IsActive => !disposed && trayIcon is { IsVisible: true };

    public bool IsTrayHostAvailable => !disposed && (isTrayHostAvailable?.Invoke() ?? trayProbe?.IsAvailable ?? true);

    public void Attach(MainWindow window, SettingsService settingsService, string profileName)
    {
        if (disposed) return;

        DetachCurrent();

        currentWindow = window;
        currentSettings = settingsService;
        currentProfileName = profileName;

        window.CanMinimizeToTrayHost = () => IsActive && IsTrayHostAvailable;
        window.TrayStateChanged += OnWindowTrayStateChanged;
        window.PropertyChanged += OnWindowPropertyChanged;
        window.Activated += OnWindowActivationChanged;
        window.Deactivated += OnWindowActivationChanged;
        if (window.OwnedWindows is INotifyCollectionChanged ownedWindows)
        {
            currentOwnedWindows = ownedWindows;
            ownedWindows.CollectionChanged += OnOwnedWindowsChanged;
        }
        settingsService.Saved += OnSettingsSaved;

        SyncIcon();
        RefreshMenuState();
    }

    internal static bool HasStartInTrayArg(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return false;
        foreach (var arg in args)
        {
            foreach (var flag in TrayLaunchFlags)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal static bool ShouldStartInTray(AppSettings settings, IReadOnlyList<string>? args)
    {
        if (!settings.HasProvider) return false;
        if (HasStartInTrayArg(args)) return true;
        return settings.ShowTrayIcon && settings.StartInTray;
    }

    internal static string FormatToolTip(string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName) || Profiles.NameEquals(profileName, Profiles.DefaultName))
            return "Hakata";
        return $"Hakata - {profileName.Trim()}";
    }

    internal static string FormatToggleLabel(bool isWindowShown) =>
        isWindowShown ? Loc.T("Tray_HideToTray") : Loc.T("Tray_ShowHakata");

    internal static bool IsWindowShown(Window? window) =>
        window is { IsVisible: true } && window.WindowState != WindowState.Minimized;

    internal static bool HasOpenModalDialog(MainWindow? window)
    {
        if (window is null) return false;
        if (window.IsSettingsOpen) return true;
        foreach (var owned in window.OwnedWindows)
        {
            if (owned.IsVisible) return true;
        }
        return false;
    }

    internal static bool CanHideToTray(MainWindow? window) =>
        IsWindowShown(window) && !HasOpenModalDialog(window);

    void OnToggleWindow()
    {
        if (currentWindow is not { } window || window.IsClosed) return;
        if (CanHideToTray(window))
        {
            window.HideToTray();
        }
        else
        {
            window.ShowFromTray();
            var topDialog = window.OwnedWindows.LastOrDefault(w => w.IsVisible);
            topDialog?.Activate();
        }
    }

    void OnSettingsSaved()
    {
        if (disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            if (currentSettings is not null && !currentSettings.Settings.ShowTrayIcon)
                forceShowForSession = false;
            SyncIcon();
            RefreshMenuState();
        });
    }

    void OnWindowTrayStateChanged()
    {
        RefreshMenuState();
        if (trayIcon is not null)
            trayIcon.ToolTipText = FormatEffectiveToolTip();
    }

    string FormatEffectiveToolTip()
    {
        var baseTip = FormatToolTip(currentProfileName);
        var err = currentWindow?.ActiveHotkeyError;
        return string.IsNullOrWhiteSpace(err) ? baseTip : $"{baseTip} — {err}";
    }

    void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsVisibleProperty ||
            e.Property == Window.WindowStateProperty ||
            e.Property == WindowBase.IsActiveProperty ||
            e.Property == Window.IsEnabledProperty)
            RefreshMenuState();
    }

    void OnWindowActivationChanged(object? sender, EventArgs e) => RefreshMenuState();

    void OnOwnedWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshMenuState();
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed) RefreshMenuState();
        });
    }

    void RefreshMenuState()
    {
        var hasModal = HasOpenModalDialog(currentWindow);
        toggleWindowItem.Header = FormatToggleLabel(IsWindowShown(currentWindow) && !hasModal);
        quickTranslateItem.IsEnabled = !hasModal;
        translateClipboardItem.IsEnabled = !hasModal;
    }

    void OnLanguageChanged()
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
            RefreshLocalizedLabels();
        else
            Dispatcher.UIThread.Post(RefreshLocalizedLabels);
    }

    void RefreshLocalizedLabels()
    {
        if (disposed) return;
        toggleWindowItem.Header = FormatToggleLabel(CanHideToTray(currentWindow));
        quickTranslateItem.Header = Loc.T("Tray_QuickTranslate");
        translateClipboardItem.Header = Loc.T("Tray_TranslateClipboard");
        settingsItem.Header = Loc.T("Tray_Settings");
        exitItem.Header = Loc.T("Tray_Exit");
        if (trayIcon is not null)
            trayIcon.ToolTipText = FormatEffectiveToolTip();
    }

    void SyncIcon()
    {
        if (disposed || currentSettings is null) return;

        var shouldShow = currentSettings.Settings.ShowTrayIcon || forceShowForSession;
        var tooltip = FormatEffectiveToolTip();

        if (shouldShow)
        {
            if (trayIcon is null)
            {
                trayIcon = new TrayIcon
                {
                    Icon = LoadAppIcon(currentWindow),
                    ToolTipText = tooltip,
                    Menu = menu,
                    IsVisible = true,
                };
                if (OperatingSystem.IsMacOS())
                    MacOSProperties.SetIsTemplateIcon(trayIcon, true);
                trayIcon.Clicked += (_, _) => currentWindow?.ShowFromTray();
                TrayIcon.SetIcons(app, [trayIcon]);
            }
            else
            {
                trayIcon.ToolTipText = tooltip;
                trayIcon.IsVisible = true;
            }
        }
        else if (trayIcon is not null)
        {
            RemoveTrayIcon();
        }
    }

    static WindowIcon? LoadAppIcon(Window? fallbackWindow)
    {
        var primaryUri = OperatingSystem.IsMacOS()
            ? "avares://hakata/Assets/tray-template.png"
            : "avares://hakata/Assets/app.png";
        try
        {
            using var stream = AssetLoader.Open(new Uri(primaryUri));
            return new WindowIcon(stream);
        }
        catch (Exception)
        {
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    using var fallbackStream = AssetLoader.Open(new Uri("avares://hakata/Assets/app.png"));
                    return new WindowIcon(fallbackStream);
                }
                catch (Exception)
                {
                }
            }
            return fallbackWindow?.Icon;
        }
    }

    void RemoveTrayIcon()
    {
        if (trayIcon is null) return;
        try
        {
            trayIcon.IsVisible = false;
            TrayIcon.SetIcons(app, []);
            trayIcon.Dispose();
        }
        catch (Exception)
        {
            // Best-effort cleanup on shutdown.
        }
        finally
        {
            trayIcon = null;
        }
    }

    void DetachCurrent()
    {
        if (currentOwnedWindows is not null)
        {
            currentOwnedWindows.CollectionChanged -= OnOwnedWindowsChanged;
            currentOwnedWindows = null;
        }
        if (currentWindow is not null)
        {
            currentWindow.CanMinimizeToTrayHost = null;
            currentWindow.TrayStateChanged -= OnWindowTrayStateChanged;
            currentWindow.PropertyChanged -= OnWindowPropertyChanged;
            currentWindow.Activated -= OnWindowActivationChanged;
            currentWindow.Deactivated -= OnWindowActivationChanged;
            currentWindow = null;
        }
        if (currentSettings is not null)
        {
            currentSettings.Saved -= OnSettingsSaved;
            currentSettings = null;
        }
    }

    async System.Threading.Tasks.Task StartTrayProbeAsync(LinuxTrayWatcherProbe probe)
    {
        try
        {
            await probe.StartAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Non-blocking fail-safe: tray probe never interrupts app startup.
        }
    }

    void OnTrayProbeAvailabilityChanged(bool _)
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            OnWindowTrayStateChanged();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed) OnWindowTrayStateChanged();
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        if (trayProbe is not null)
        {
            trayProbe.AvailabilityChanged -= OnTrayProbeAvailabilityChanged;
            trayProbe.Dispose();
        }
        DetachCurrent();
        RemoveTrayIcon();
    }
}
