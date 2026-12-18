using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hakata;

public sealed class TrayTests : SelfTestBase
{
    [Fact]
    public void TrayController_LaunchFlagsAndStartInTray_RespectsProviderAndSettings()
    {
        Assert.False(TrayController.HasStartInTrayArg(null));
        Assert.False(TrayController.HasStartInTrayArg([]));
        Assert.False(TrayController.HasStartInTrayArg(["--profile", "work"]));
        Assert.True(TrayController.HasStartInTrayArg(["--tray"]));
        Assert.True(TrayController.HasStartInTrayArg(["--profile=work", "--MINIMIZED"]));
        Assert.True(TrayController.HasStartInTrayArg(["--hidden"]));

        var noProvider = new AppSettings { ShowTrayIcon = true, StartInTray = true };
        Assert.False(TrayController.ShouldStartInTray(noProvider, ["--tray"]));

        var configured = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
            ShowTrayIcon = true,
            StartInTray = false,
        };
        Assert.False(TrayController.ShouldStartInTray(configured, []));
        Assert.True(TrayController.ShouldStartInTray(configured, ["--tray"]));

        configured.StartInTray = true;
        Assert.True(TrayController.ShouldStartInTray(configured, []));

        configured.ShowTrayIcon = false;
        Assert.False(TrayController.ShouldStartInTray(configured, []));
        Assert.True(TrayController.ShouldStartInTray(configured, ["--hidden"]));
    }

    [Fact]
    public void TrayController_Formatting_ReflectsProfileAndVisibility()
    {
        Assert.Equal("Hakata", TrayController.FormatToolTip(null));
        Assert.Equal("Hakata", TrayController.FormatToolTip(""));
        Assert.Equal("Hakata", TrayController.FormatToolTip(Profiles.DefaultName));
        Assert.Equal("Hakata - work", TrayController.FormatToolTip(" work "));

        Assert.Equal("Hide to tray", TrayController.FormatToggleLabel(isWindowShown: true));
        Assert.Equal("Show Hakata", TrayController.FormatToggleLabel(isWindowShown: false));
    }

    [Fact]
    public void SettingsViewModel_TraySettings_RoundTripAndMarkDirty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-tray-test-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                ShowTrayIcon = true,
                MinimizeToTray = true,
                StartInTray = false,
            };
            var service = new SettingsService(settings);
            using var vm = new SettingsViewModel(service);

            Assert.True(vm.ShowTrayIcon);
            Assert.True(vm.MinimizeToTray);
            Assert.False(vm.StartInTray);
            Assert.False(vm.IsDirty);

            vm.StartInTray = true;
            Assert.True(vm.IsDirty);

            vm.MinimizeToTray = false;
            vm.ShowTrayIcon = false;
            vm.SaveCommand.Execute(null);

            Assert.False(vm.IsDirty);
            Assert.False(settings.ShowTrayIcon);
            Assert.False(settings.MinimizeToTray);
            Assert.True(settings.StartInTray);

            var reloaded = SettingsService.Load();
            Assert.False(reloaded.ShowTrayIcon);
            Assert.False(reloaded.MinimizeToTray);
            Assert.True(reloaded.StartInTray);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void DisplayPage_TrayToggles_BindAndDisableDependentsWhenTrayOff()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-tray-ui-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "OpenAI", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" }],
                SettingsTab = 6,
                ShowTrayIcon = true,
                MinimizeToTray = true,
                StartInTray = false,
            };
            var service = new SettingsService(settings);
            var vm = new SettingsViewModel(service);
            var window = new SettingsWindow(vm, new History(dir), service);
            window.Show();
            try
            {
                Pump(15);
                var page = window.FindDescendantOfType<DisplayPage>();
                Assert.NotNull(page);

                var showToggle = page!.FindControl<ToggleSwitch>("ShowTrayIconToggle");
                var minimizeToggle = page.FindControl<ToggleSwitch>("MinimizeToTrayToggle");
                var startToggle = page.FindControl<ToggleSwitch>("StartInTrayToggle");
                Assert.NotNull(showToggle);
                Assert.NotNull(minimizeToggle);
                Assert.NotNull(startToggle);

                Assert.True(showToggle!.IsChecked);
                Assert.True(minimizeToggle!.IsChecked);
                Assert.False(startToggle!.IsChecked);
                Assert.True(minimizeToggle.IsEffectivelyEnabled);
                Assert.True(startToggle.IsEffectivelyEnabled);

                startToggle.IsChecked = true;
                Pump(5);
                Assert.True(vm.StartInTray);

                showToggle.IsChecked = false;
                Pump(5);
                Assert.False(vm.ShowTrayIcon);
                Assert.False(minimizeToggle.IsEffectivelyEnabled);
                Assert.False(startToggle.IsEffectivelyEnabled);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void MainWindow_MinimizeToTray_HidesOnCloseAndRespectsForceAndShutdown()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-tray-win-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            using var services = AppServices.Create();
            var settings = services.GetRequiredService<SettingsService>().Settings;
            settings.Providers.Add(new ProviderConfig
            {
                Name = "OpenAI",
                BaseUrl = "https://api.example.com/v1",
                Model = "gpt-4o",
            });
            settings.ShowTrayIcon = true;
            settings.MinimizeToTray = true;

            var window = services.GetRequiredService<MainWindow>();
            var trayChanges = 0;
            window.CanMinimizeToTrayHost = () => settings.ShowTrayIcon;
            window.TrayStateChanged += () => trayChanges++;

            window.Show();
            Pump(15);
            Assert.True(window.IsVisible);
            Assert.False(window.IsClosed);

            Assert.True(window.ShouldHideToTrayOnClose(WindowCloseReason.WindowClosing));
            Assert.False(window.ShouldHideToTrayOnClose(WindowCloseReason.OSShutdown));
            Assert.False(window.ShouldHideToTrayOnClose(WindowCloseReason.ApplicationShutdown));
            Assert.False(window.ShouldHideToTrayOnClose(WindowCloseReason.OwnerWindowClosing));

            window.Close();
            Pump(10);
            Assert.False(window.IsClosed);
            Assert.False(window.IsVisible);
            Assert.True(trayChanges >= 2);

            window.ShowFromTray();
            Pump(10);
            Assert.True(window.IsVisible);
            Assert.False(window.IsClosed);

            window.ForceClose();
            Pump(10);
            Assert.True(window.IsClosed);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void TrayController_AttachRebindAndDispose_TracksSettingsAndDoesNotThrow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-tray-ctrl-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;

            using var services1 = AppServices.Create();
            var settings1 = services1.GetRequiredService<SettingsService>();
            settings1.Settings.ShowTrayIcon = true;
            settings1.Settings.MinimizeToTray = true;
            var window1 = services1.GetRequiredService<MainWindow>();

            var exited = false;
            using var controller = new TrayController(Avalonia.Application.Current!, forceShowForSession: false, () => exited = true);
            controller.Attach(window1, settings1, Profiles.DefaultName);
            Assert.True(controller.IsActive);

            // Live settings update hides the tray icon without restart.
            settings1.Settings.ShowTrayIcon = false;
            settings1.Save();
            Pump(10);
            Assert.False(controller.IsActive);

            // Re-enabling restores it.
            settings1.Settings.ShowTrayIcon = true;
            settings1.Save();
            Pump(10);
            Assert.True(controller.IsActive);

            // Hot profile switch rebinds cleanly to a second MainWindow + SettingsService.
            using var services2 = AppServices.Create();
            var settings2 = services2.GetRequiredService<SettingsService>();
            settings2.Settings.ShowTrayIcon = true;
            var window2 = services2.GetRequiredService<MainWindow>();
            controller.Attach(window2, settings2, "work");
            Assert.True(controller.IsActive);

            window1.ForceClose();
            window2.ForceClose();
            Assert.False(exited);
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
