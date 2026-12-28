using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

public partial class UiTests
{
    [AvaloniaFact]
    public void ConfirmWindowOkAndCancelResolveExpectedResult()
    {
        var okWin = new ConfirmWindow();
        okWin.Show();
        Pump(6);
        okWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(4);
        Assert.True(okWin.completion.Task.IsCompletedSuccessfully);
        Assert.Equal(true, okWin.completion.Task.Result);

        var cancelWin = new ConfirmWindow();
        cancelWin.Show();
        Pump(6);
        cancelWin.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(4);
        Assert.True(cancelWin.completion.Task.IsCompletedSuccessfully);
        Assert.Null(cancelWin.completion.Task.Result);
    }

    [AvaloniaFact]
    public void QuickTranslateLanguagePinTargetAndSwapWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Show();
            Pump(10);
            try
            {
                var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
                var en = vm.SourceLanguages.First(l => l.Iso == "en");
                var fr = vm.TargetLanguages.First(l => l.Iso == "fr");
                vm.SourceSelected = en;
                vm.TargetSelected = fr;
                Pump(4);

                var pinBtn = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<IconButton>()
                    .First(b => b.Command == vm.TogglePinTargetCommand);
                pinBtn.Command!.Execute(pinBtn.CommandParameter);
                Pump(4);
                Assert.True(vm.IsTargetPinned);
                Assert.Equal("fr", settingsService.Settings.QuickTranslateTargetLang);

                var swapBtn = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<IconButton>()
                    .First(b => b.Command == vm.SwapCommand);
                swapBtn.Command!.Execute(swapBtn.CommandParameter);
                Pump(4);
                Assert.Equal("fr", vm.SourceSelected?.Iso);
                Assert.Equal("en", vm.TargetSelected?.Iso);
            }
            finally
            {
                quick.Close();
            }
        });
    }

    [AvaloniaFact]
    public void ModelsPageTierHeadersAlignWithTierRoutingRowColumns()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers =
            [
                new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", Model = "translategemma:4b" }
            ];
            settingsService.Settings.SettingsTab = 1;
            var win = services.GetRequiredService<SettingsWindow>();
            win.Show();
            Pump(10);
            try
            {
                var modelsPage = win.FindControl<Hakata.Views.Settings.ModelsPage>("ModelsPageView");
                Assert.NotNull(modelsPage);
                var headerGrid = VisualExtensions.GetVisualDescendants(modelsPage!)
                    .OfType<Grid>()
                    .First(g => g.Classes.Contains("fieldRow") && g.FindAncestorOfType<TierRoutingRow>() is null);
                var firstRow = VisualExtensions.GetVisualDescendants(modelsPage!)
                    .OfType<TierRoutingRow>()
                    .First();
                var rowGrid = VisualExtensions.GetVisualDescendants(firstRow)
                    .OfType<Grid>()
                    .First(g => g.Classes.Contains("fieldRow"));

                var headerTier = headerGrid.Children.OfType<TextBlock>().First(c => Grid.GetColumn(c) == 0);
                var headerModel = VisualExtensions.GetVisualDescendants(headerGrid).OfType<TextBlock>().First(t => t.Text == Loc.T("Settings_Common_Model_Label"));
                var headerEffort = headerGrid.Children.OfType<TextBlock>().First(c => Grid.GetColumn(c) == 2);

                var rowTier = rowGrid.Children.OfType<StackPanel>().First(c => Grid.GetColumn(c) == 0);
                var rowModel = VisualExtensions.GetVisualDescendants(rowGrid).OfType<ModelPicker>().First();
                var rowModelBox = VisualExtensions.GetVisualDescendants(rowModel).OfType<TextBox>().First();
                var rowEffort = rowGrid.Children.OfType<SearchablePicker>().First(c => Grid.GetColumn(c) == 2);
                var rowEffortBtn = VisualExtensions.GetVisualDescendants(rowEffort).OfType<Button>().First();

                double LeftX(Visual v) => v.TranslatePoint(new Point(0, 0), modelsPage!)!.Value.X;
                double RightX(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width, 0), modelsPage!)!.Value.X;

                var report = $"HeaderGrid=[{LeftX(headerGrid):F1}..{RightX(headerGrid):F1}] RowGrid=[{LeftX(rowGrid):F1}..{RightX(rowGrid):F1}] | " +
                             $"Tier: {LeftX(headerTier):F1} vs {LeftX(rowTier):F1} | " +
                             $"Model: {LeftX(headerModel):F1}..{RightX(headerModel):F1} vs {LeftX(rowModelBox):F1}..{RightX(rowModelBox):F1} | " +
                             $"Effort: {LeftX(headerEffort):F1}..{RightX(headerEffort):F1} vs {LeftX(rowEffortBtn):F1}..{RightX(rowEffortBtn):F1}";

                Assert.True(Math.Abs(LeftX(headerTier) - LeftX(rowTier)) <= 0.5, report);
                Assert.True(Math.Abs(LeftX(headerModel) - LeftX(rowModelBox)) <= 0.5, report);
                Assert.True(Math.Abs(LeftX(headerEffort) - LeftX(rowEffortBtn)) <= 0.5, report);
                Assert.True(Math.Abs(RightX(headerEffort) - RightX(rowEffortBtn)) <= 0.5, report);
            }
            finally
            {
                win.Close();
            }
        });
    }

    [AvaloniaFact]
    public void WindowGeometryAutoScrollPinAndUpdaterHiddenOwnerGuards()
    {
        // 1. WindowGeometryHelper.SaveGeometry preserves normal bounds and maximized flag when minimized.
        var settings = new AppSettings
        {
            WindowMaximized = true,
            WindowWidth = 1100,
            WindowHeight = 760,
            WindowX = 120,
            WindowY = 80,
        };
        var win = new Window { Width = 300, Height = 200, WindowState = WindowState.Minimized };
        WindowGeometryHelper.SaveGeometry(win, settings);
        Assert.True(settings.WindowMaximized);
        Assert.Equal(1100, settings.WindowWidth);
        Assert.Equal(760, settings.WindowHeight);
        Assert.Equal(120, settings.WindowX);
        Assert.Equal(80, settings.WindowY);

        // 2. AutoScrollPin: scrolling up unpins; Reset() re-enables pinning; background post re-checks isPinned.
        var scrollViewer = new ScrollViewer
        {
            Width = 200,
            Height = 100,
            Content = new Border { Height = 800, Width = 180 },
        };
        var host = new Window { Width = 240, Height = 160, Content = scrollViewer };
        host.Show();
        Pump(8);
        try
        {
            var pin = new AutoScrollPin(scrollViewer, threshold: 24, postToBackground: false);
            scrollViewer.ScrollToEnd();
            Pump(4);
            var endOffset = scrollViewer.Offset.Y;
            Assert.True(endOffset > 100);

            // Scroll up away from bottom -> unpinned
            scrollViewer.Offset = new Vector(0, 50);
            Pump(4);
            pin.ScrollToEndIfPinned();
            Pump(4);
            Assert.True(scrollViewer.Offset.Y < 100, "Unpinned AutoScrollPin must not jump back to bottom");

            // Reset() re-pins and scrolls to end again
            pin.Reset();
            pin.ScrollToEndIfPinned();
            Pump(4);
            Assert.True(scrollViewer.Offset.Y >= endOffset - 1, "Reset() must re-enable pinning");
            pin.Detach();
        }
        finally
        {
            host.Close();
        }

        // 3. UpdaterWindow.ShowFor returns early without throwing when owner is not visible.
        var hiddenOwner = new Window();
        Assert.False(hiddenOwner.IsVisible);
        UpdaterWindow.ShowFor(hiddenOwner, new UpdateResponse("v9.9.9", "https://example.com", "notes"), new AppMetadata());
        Assert.Empty(hiddenOwner.OwnedWindows);
    }

    [Fact]
    public async System.Threading.Tasks.Task UpdaterRestartConfirmsBeforeArmingInstaller()
    {
        var installer = new StubUpdateInstaller();
        var vm = new UpdateViewModel(new UpdateResponse("v9.9.9", "https://example.com", "notes"), new AppMetadata(), installer);
        var exitFired = false;
        vm.ExitRequested += () => exitFired = true;

        // Declining confirmation must NOT arm Update.exe (WaitExitThenApply) or fire ExitRequested.
        vm.ConfirmBeforeRestart = () => System.Threading.Tasks.Task.FromResult(false);
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(0, installer.WaitExitCalls);
        Assert.False(exitFired);

        // Confirming proceeds to arm Update.exe and raise ExitRequested.
        vm.ConfirmBeforeRestart = () => System.Threading.Tasks.Task.FromResult(true);
        await vm.RestartCommand.ExecuteAsync(null);
        Assert.Equal(1, installer.WaitExitCalls);
        Assert.True(exitFired);
    }

    sealed class StubUpdateInstaller : IUpdateInstaller
    {
        public int WaitExitCalls { get; private set; }
        public bool IsAvailable => true;
        public bool CanStage => true;
        public bool HasPendingUpdate => true;
        public string? PendingVersion => "9.9.9";
        public System.Threading.Tasks.Task<string?> CheckAsync(System.Threading.CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>("9.9.9");
        public System.Threading.Tasks.Task<string?> DownloadAsync(System.IProgress<double> progress, System.Threading.CancellationToken cancellationToken = default) =>
            System.Threading.Tasks.Task.FromResult<string?>("9.9.9");
        public bool WaitExitThenApply() { WaitExitCalls++; return true; }
        public UpdateOutcome DiscardPending() => UpdateOutcome.Succeeded;
    }

    // ---- M6 UI regression tests ------------------------------------------

    /// <summary>BUG-05: ModelPicker detached and re-attached invalidates cachedDropWidth and measures long model IDs instead of keeping -1.</summary>
    [AvaloniaFact]
    public void ModelPicker_DetachedReattached_MeasuresLongModelIds()
    {
        var picker = new ModelPicker
        {
            Width = 220,
            ItemsSource = new[] { "short-model" },
        };
        var host = new Window { Width = 500, Height = 360, Content = picker };
        host.Show();
        Pump(6);
        try
        {
            picker.IsDropDownOpen = true;
            Pump(4);
            picker.IsDropDownOpen = false;
            Pump(2);

            // Detach from visual tree and swap in a long model ID, then re-attach.
            host.Content = null;
            Pump(2);
            picker.ItemsSource = new[]
            {
                "organization-namespace/extremely-long-reasoning-model-identifier-for-width-measurement-v3",
            };
            host.Content = picker;
            Pump(6);

            picker.IsDropDownOpen = true;
            Pump(6);

            var popup = ((Panel)picker.Content!).Children.OfType<Popup>().First();
            var border = Assert.IsType<Border>(popup.Child);
            var list = Assert.IsType<PickerList>(border.Child);
            Assert.True(list.Width > 250, $"Expected measured dropdown list width > 250, got {list.Width}");
        }
        finally
        {
            host.Close();
        }
    }

    /// <summary>BUG-08: Unpinned QuickTranslateWindow stays open showing error when Insert fails and window is deactivated.</summary>
    [AvaloniaFact]
    public async Task QuickTranslateWindow_UnpinnedStaysOpenOnInsertFailureAndDeactivation()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-ui-bug08-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        var prevHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        Environment.SetEnvironmentVariable("HAKATA_HOME", dir);
        try
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
            vm.IsPinned = false;
            vm.TargetWindow = new IntPtr(12345);
            vm.SourceText = "hello";
            vm.OutputText = "hallo";

            var pasteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.InsertAsync = (_, _) => pasteTcs.Task;

            quick.Show();
            Pump(6);

            var other = new Window { Width = 200, Height = 120 };
            other.Show();
            try
            {
                var insertTask = vm.InsertCommand.ExecuteAsync(null);
                Pump(4);
                Assert.True(vm.IsInserting);

                // Deactivate QuickTranslateWindow while pasting is in flight
                other.Activate();
                Pump(4);
                pasteTcs.SetResult(false);
                await WithTimeout(insertTask, "BUG-08 insertTask");
                await Task.Delay(120);
                Pump(8);

                Assert.True(quick.IsVisible, "Unpinned QuickTranslateWindow must stay open after Insert fails");
                Assert.True(vm.IsError);
                Assert.Equal(Loc.T("VM_Quick_PasteFailed"), vm.Status);
            }
            finally
            {
                other.Close();
                quick.Close();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", prevHome);
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Enter in the context box is a line break. After the context is removed, Enter pastes again.</summary>
    [AvaloniaFact]
    public void QuickTranslateWindow_EnterInContextBox_DoesNotPaste()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
            vm.AutoRetranslateDelayMs = 0;
            vm.TargetWindow = new IntPtr(12345);
            vm.MacOsAccessibilityOverride = () => true;
            var pasted = 0;
            vm.InsertAsync = (_, _) => { pasted++; return Task.FromResult(true); };
            quick.Show();
            try
            {
                Pump(6);
                var row = quick.FindControl<Border>("ContextRow")!;
                Assert.False(row.IsVisible);

                vm.SourceText = "The current was strong.";
                Pump(2);
                quick.KeyPressQwerty(PhysicalKey.K, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
                Pump(4);
                Assert.True(row.IsVisible);
                Assert.True(quick.FindControl<TextBox>("SourceBox")!.IsFocused);

                vm.SourceText = "bank";
                vm.OutputText = "берег";
                var box = quick.FindControl<TextBox>("ContextBox")!;
                box.Focus();
                quick.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Pump(2);
                Assert.Equal(0, pasted);

                var clear = quick.FindControl<Button>("ClearContextButton")!;
                clear.Focus();
                quick.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                quick.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Pump(4);
                Assert.False(row.IsVisible);
                quick.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Pump(2);
                Assert.Equal(1, pasted);
            }
            finally { quick.Close(); }
        });
    }

    /// <summary>UX-02: Hotkey registration error on MainWindow sets StatusSettingsTab to QuickTranslateTab.</summary>
    [AvaloniaFact]
    public void MainWindow_HotkeyRegistrationError_SetsStatusSettingsTabToQuickTranslate()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(6);
            try
            {
                var handler = typeof(MainWindow).GetMethod(
                    "OnHotkeyRegistrationStatusChanged",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                handler.Invoke(main, ["Ctrl+Shift+T is already in use"]);
                Pump(2);

                Assert.True(main.ViewModel.IsError);
                Assert.Equal("Ctrl+Shift+T is already in use", main.ViewModel.Status);
                Assert.Equal(SettingsValidator.QuickTranslateTab, main.ViewModel.StatusSettingsTab);
                Assert.Equal("Ctrl+Shift+T is already in use", main.ActiveHotkeyError);

                handler.Invoke(main, [null]);
                Pump(2);
                Assert.False(main.ViewModel.IsError);
                Assert.Null(main.ActiveHotkeyError);
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    /// <summary>UX-03: OnboardingViewModel and OnboardingWindow expose capability-driven hotkey/double-copy support and platform notice.</summary>
    [AvaloniaFact]
    public void Onboarding_PlatformGuard_ExposesIsGlobalHotkeySupportedAndNoticeVisibility()
    {
        var svc = new SettingsService(new AppSettings { PersistenceDisabled = true });
        using var vm = new OnboardingViewModel(svc);
        var caps = LinuxDesktopCapabilities.Current;
        var expectedNotice = !caps.GlobalShortcutsSupported || !caps.CanMonitorDoubleCopy || !caps.CanSynthesizeInput;
        Assert.Equal(caps.GlobalShortcutsSupported, vm.IsGlobalHotkeySupported);
        Assert.Equal(caps.CanMonitorDoubleCopy, vm.IsDoubleCopySupported);
        Assert.Equal(caps.GlobalShortcutsSupported || caps.CanMonitorDoubleCopy, vm.IsQuickTriggerSupported);
        Assert.Equal(expectedNotice, vm.ShowPlatformHotkeyNotice);
        Assert.Equal(expectedNotice, vm.ShowWindowsOnlyHotkeyNotice);

        var win = new OnboardingWindow(vm);
        vm.Step = 2;
        win.Show();
        Pump(8);
        try
        {
            var notice = VisualExtensions.GetVisualDescendants(win)
                .OfType<Border>()
                .First(b => b.Classes.Contains("infoCallout"));
            Assert.Equal(vm.ShowPlatformHotkeyNotice, notice.IsVisible);

            var rows = VisualExtensions.GetVisualDescendants(win).OfType<SettingsRow>().ToList();
            var hotkeyRow = rows.First(r => r.Title == vm.GlobalHotkeyTitle);
            var doubleCopyRow = rows.First(r => r.Title == vm.DoubleCopyTitle);
            var actionRow = rows.First(r => r.Title == Loc.T("Onboarding_Prefs_ActionTitle"));

            Assert.Equal(vm.IsGlobalHotkeySupported, hotkeyRow.IsEnabled);
            Assert.Equal(vm.IsDoubleCopySupported, doubleCopyRow.IsEnabled);
            Assert.Equal(vm.IsQuickTriggerSupported, actionRow.IsEnabled);
        }
        finally
        {
            win.Close();
        }

        var waylandPartial = new LinuxDesktopCapabilities(
            DisplayServer: LinuxDisplayServer.Wayland,
            IsNativeWayland: true,
            HasWaylandSocket: true,
            HasX11Display: false,
            GlobalShortcutsSupported: false,
            BackgroundClipboard: WaylandClipboardCapability.AvailableExtDataControl,
            CanCaptureSelection: true,
            CanMonitorDoubleCopy: true,
            CanSynthesizeInput: false,
            TrayWatcherAvailable: true);
        using var waylandVm = new OnboardingViewModel(svc, getCapabilities: () => waylandPartial);
        Assert.False(waylandVm.IsGlobalHotkeySupported);
        Assert.True(waylandVm.IsDoubleCopySupported);
        Assert.True(waylandVm.IsQuickTriggerSupported);
        Assert.True(waylandVm.ShowPlatformHotkeyNotice);
        Assert.Equal(Loc.T("Settings_Quick_WaylandPortalNotice"), waylandVm.PlatformHotkeyNoticeText);

        var waylandWin = new OnboardingWindow(waylandVm);
        waylandVm.Step = 2;
        waylandWin.Show();
        Pump(8);
        try
        {
            var notice = VisualExtensions.GetVisualDescendants(waylandWin)
                .OfType<Border>()
                .First(b => b.Classes.Contains("infoCallout"));
            Assert.True(notice.IsVisible);

            var rows = VisualExtensions.GetVisualDescendants(waylandWin).OfType<SettingsRow>().ToList();
            Assert.False(rows.First(r => r.Title == waylandVm.GlobalHotkeyTitle).IsEnabled);
            Assert.True(rows.First(r => r.Title == waylandVm.DoubleCopyTitle).IsEnabled);
            Assert.True(rows.First(r => r.Title == Loc.T("Onboarding_Prefs_ActionTitle")).IsEnabled);
        }
        finally
        {
            waylandWin.Close();
        }
    }

    /// <summary>UX-04: PresetBar with HasQuickModelOverride = true and a long preset at Width 540..600 keeps ModelButton.Bounds.Width >= 90.</summary>
    [AvaloniaTheory]
    [InlineData(540)]
    [InlineData(560)]
    [InlineData(600)]
    public void QuickTranslateWindow_PresetBarWithOverrideAndLongPreset_KeepsModelButtonWidth(double width)
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var svc = services.GetRequiredService<SettingsService>();
            svc.TryMutate(s =>
            {
                s.Providers.Add(new ProviderConfig { Name = "Cloud", BaseUrl = "https://api.example.com/v1", Model = "gpt-4o" });
                s.StandardProvider = "Cloud";
                s.StandardModel = "gpt-4o";
                s.QuickTranslateModel = "gpt-4o-mini-quick-override";
                s.Options.Presets.Add(new TranslationPreset
                {
                    Id = "long-preset",
                    Name = "Very Long Business Correspondence Preset Title For Narrow Window",
                    Formality = Formality.Formal,
                });
                s.QuickTranslatePresetId = "long-preset";
            }, "save failed", null);

            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Width = width;
            quick.Show();
            Pump(12);
            try
            {
                var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
                Assert.True(vm.HasQuickModelOverride);
                var modelButton = quick.FindControl<Button>("ModelButton")!;
                Assert.True(
                    modelButton.Bounds.Width >= 90,
                    $"Expected ModelButton.Bounds.Width >= 90 at Width={width}, got {modelButton.Bounds.Width:F1}");
            }
            finally
            {
                quick.Close();
            }
        });
    }

    /// <summary>UX-05: Long non-error status promotes StatusArea to wrapped full-width Row 0 in QuickTranslateWindow.</summary>
    [AvaloniaFact]
    public void QuickTranslateWindow_LongNonErrorStatus_PromotesStatusAreaToWrappedRow0()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Width = 540;
            quick.Show();
            Pump(8);
            try
            {
                var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
                var statusArea = quick.FindControl<Grid>("StatusArea")!;
                var statusText = quick.FindControl<SelectableTextBlock>("StatusText")!;

                vm.IsError = false;
                vm.Status = new string('M', 140) + " long informational status message";
                Pump(8);

                Assert.Equal(0, Grid.GetRow(statusArea));
                Assert.Equal(2, Grid.GetColumnSpan(statusArea));
                Assert.Equal(TextWrapping.Wrap, statusText.TextWrapping);

                vm.Status = "OK";
                Pump(6);
                Assert.Equal(1, Grid.GetRow(statusArea));
                Assert.Equal(1, Grid.GetColumnSpan(statusArea));
                Assert.Equal(TextWrapping.NoWrap, statusText.TextWrapping);
            }
            finally
            {
                quick.Close();
            }
        });
    }

    /// <summary>UX-07: OpenQuickTranslateFromTray does not open popup while modal SettingsWindow is open; OpenSettingsAsync activates existing SettingsWindow on requested tab.</summary>
    [AvaloniaFact]
    public void MainWindow_TrayQuickTranslateBlockedWhileSettingsOpen_AndOpenSettingsActivatesExistingTab()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(8);
            try
            {
                var headerView = main.FindControl<Hakata.Views.Main.MainHeader>("HeaderView")!;
                var settingsBtn = VisualExtensions.GetVisualDescendants(headerView)
                    .OfType<IconButton>()
                    .First(b => b.Label == Loc.T("Common_Settings"));
                settingsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(10);

                Assert.True(main.IsSettingsOpen);
                var settingsWin = Assert.Single(main.OwnedWindows.OfType<SettingsWindow>());
                var settingsVm = Assert.IsType<SettingsViewModel>(settingsWin.DataContext);
                Assert.Equal(0, settingsVm.SettingsTab);

                // Tray trigger and global hotkey trigger must not open QuickTranslate while modal SettingsWindow is open
                main.OpenQuickTranslateFromTray(fromClipboard: false);
                Pump(8);
                Assert.Null(main.QuickPopup);

                var onQuickReq = typeof(MainWindow).GetMethod(
                    "OnQuickTranslateRequested",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                onQuickReq.Invoke(main, [new QuickTranslateTrigger("Blocked by settings", IntPtr.Zero, default, FromDoubleCopy: false)]);
                Pump(8);
                Assert.Null(main.QuickPopup);

                // Requesting OpenSettingsAsync with QuickTranslateTab activates existing SettingsWindow on tab 4
                main.ViewModel.Status = "Hotkey error";
                main.ViewModel.IsError = true;
                main.ViewModel.StatusSettingsTab = SettingsValidator.QuickTranslateTab;
                Pump(4);
                var statusSettingsBtn = main.FindControl<Hakata.Views.Main.MainFooter>("FooterView")!
                    .FindControl<Button>("StatusSettingsButton")!;
                statusSettingsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(8);

                Assert.Single(main.OwnedWindows.OfType<SettingsWindow>());
                Assert.Equal(SettingsValidator.QuickTranslateTab, settingsVm.SettingsTab);

                // Close SettingsWindow and verify global trigger is also blocked while modal OnboardingWindow is open
                settingsWin.Close();
                Pump(6);
                var onboarding = services.GetRequiredService<OnboardingWindow>();
                var onboardingDialog = onboarding.ShowDialog(main);
                Pump(8);
                Assert.Single(main.OwnedWindows.OfType<OnboardingWindow>());

                onQuickReq.Invoke(main, [new QuickTranslateTrigger("Blocked by onboarding", IntPtr.Zero, default, FromDoubleCopy: false)]);
                Pump(8);
                Assert.Null(main.QuickPopup);
                Assert.False(onboardingDialog.IsCompleted);
            }
            finally
            {
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                main.ForceClose();
            }
        });
    }

    /// <summary>UX-08: MainHeader QuickTranslateButton and Ctrl+Shift+Q both open the Quick Translate popup.</summary>
    [AvaloniaFact]
    public async Task MainWindow_HeaderButtonAndCtrlShiftQ_OpenQuickTranslatePopup()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hakata-ui-ux08-" + Guid.NewGuid().ToString("n"));
        System.IO.Directory.CreateDirectory(dir);
        var prevHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        Environment.SetEnvironmentVariable("HAKATA_HOME", dir);
        try
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(8);
            try
            {
                var headerBtn = main.FindControl<Hakata.Views.Main.MainHeader>("HeaderView")!
                    .FindControl<IconButton>("QuickTranslateButton")!;
                headerBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(10);

                Assert.NotNull(main.QuickPopup);
                Assert.True(main.QuickPopup!.IsVisible);

                main.QuickPopup.Close();
                Pump(6);
                await WithTimeout(main.WhenQuickTranslateIdleAsync(), "UX-08 idle 1");

                main.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Q,
                    KeyModifiers = ShortcutPlatform.PrimaryModifier | KeyModifiers.Shift,
                    Source = main,
                });
                Pump(10);

                Assert.NotNull(main.QuickPopup);
                Assert.True(main.QuickPopup!.IsVisible);
            }
            finally
            {
                main.ForceClose();
                await WithTimeout(main.WhenQuickTranslateIdleAsync(), "UX-08 idle 2");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", prevHome);
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>UX-10: QuickTranslateWindow InsightsButton is focusable, ResizeGrip has a visible Path indicator, and Stop button carries Footer_StopTip.</summary>
    [AvaloniaFact]
    public void QuickTranslateWindow_InsightsFocusable_ResizeGripHasIndicator_AndStopButtonHasTip()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Show();
            Pump(8);
            try
            {
                var insightsButton = quick.FindControl<IconButton>("InsightsButton")!;
                Assert.True(insightsButton.Focusable);

                var resizeGrip = quick.FindControl<Border>("ResizeGrip")!;
                var gripPath = VisualExtensions.GetVisualDescendants(resizeGrip).OfType<Path>().FirstOrDefault();
                Assert.NotNull(gripPath);
                Assert.True(gripPath!.IsVisible);

                var stopBtn = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<Button>()
                    .First(b => Equals(b.Content, Loc.T("Common_Stop")));
                Assert.Equal(Loc.T("Footer_StopTip"), ToolTip.GetTip(stopBtn));
            }
            finally
            {
                quick.Close();
            }
        });
    }

    sealed class QuickControllableSpeechProvider : ISpeechProvider
    {
        public TaskCompletionSource SpeakStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SpeakRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SpeakCalls { get; private set; }

        public void Reset()
        {
            SpeakStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SpeakRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
        {
            SpeakCalls++;
            SpeakStarted.TrySetResult();
            await SpeakRelease.Task.WaitAsync(ct);
            return ([1, 2, 3], "audio/mpeg", 0d);
        }
    }

    sealed class QuickEchoTranslationProvider : ITranslationProvider
    {
        public async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "translated-" + text;
        }

        public Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult("en");
        public Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", new List<Alternative>()));
        public Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(new List<WordInsight>());
        public Task<string> ApplyInsightAsync(string source, string existing, string sourceWord, string currentPhrase, string chosenVariant, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(existing);
        public Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(("", ""));
        public Task<string> BackTranslateAsync(string source, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null) => Task.FromResult(source);
    }

    [AvaloniaFact]
    public async Task QuickTranslateWindow_SpeakRouteProgressErrorResetTranslateCancelAndCtrlClick()
    {
        await WithTempHomeAsync(async _ =>
        {
            var speech = new QuickControllableSpeechProvider();
            var player = new FakePlayer();
            var collection = new ServiceCollection();
            collection.AddHakata();
            collection.AddSingleton<ITranslationProvider>(new QuickEchoTranslationProvider());
            collection.AddSingleton<ISpeechProvider>(speech);
            collection.AddSingleton<ISpeechPlayer>(player);
            using var services = collection.BuildServiceProvider();

            var settingsSvc = services.GetRequiredService<SettingsService>();
            settingsSvc.Mutate(s =>
            {
                s.OnboardingCompleted = true;
                s.CacheSound = false;
                s.SourceLang = "en";
                s.TargetLang = "de";
                s.Providers.Add(new ProviderConfig { Name = "Incomplete", BaseUrl = "", Model = "" });
            });

            var quick = services.GetRequiredService<QuickTranslateWindow>();
            var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
            vm.AutoRetranslateDelayMs = 0;
            quick.Show();
            Pump(10);
            try
            {
                var speakBtn = quick.FindControl<IconButton>("SpeakButton")!;
                var pointer = new Avalonia.Input.Pointer(0, PointerType.Mouse, true);
                var ctrlLeftProps = new PointerPointProperties(
                    RawInputModifiers.LeftMouseButton | RawInputModifiers.Control,
                    PointerUpdateKind.LeftButtonPressed);

                // 1. Without Sound route, CanSpeak is false and Ctrl+clicking disabled SpeakButton does nothing.
                vm.OutputText = "hallo";
                Pump(4);
                Assert.False(vm.CanSpeak);
                Assert.False(speakBtn.IsEnabled);
                speakBtn.RaiseEvent(new PointerPressedEventArgs(
                    speakBtn, pointer, speakBtn, new Point(4, 4), 0, ctrlLeftProps, ShortcutPlatform.PrimaryModifier));
                Pump(4);
                Assert.Equal(0, speech.SpeakCalls);

                // 2. Enabling Sound route via SettingsService.Save() enables CanSpeak.
                settingsSvc.Mutate(s => s.Providers[0].BaseUrl = "https://api.example.com/v1");
                Pump(6);
                Assert.True(vm.CanSpeak);
                Assert.True(speakBtn.IsEnabled);

                // 3. Prior IsError resets when Speak posts a subsequent info status, ShowBusyProgress tracks Speak.IsFetching,
                //    SpeakButton gets "active" class, and CanSpeak stays true while speaking even when OutputText is cleared.
                vm.Status = "Previous error";
                vm.IsError = true;
                var busyNotified = new List<string>();
                vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) busyNotified.Add(e.PropertyName); };

                speakBtn.RaiseEvent(new PointerPressedEventArgs(
                    speakBtn, pointer, speakBtn, new Point(4, 4), 0, ctrlLeftProps, ShortcutPlatform.PrimaryModifier));
                await WithTimeout(speech.SpeakStarted.Task, "quick speak started");
                Pump(4);

                Assert.Equal(1, speech.SpeakCalls);
                Assert.False(vm.IsError);
                Assert.True(vm.Speak!.IsFetching);
                Assert.True(vm.ShowBusyProgress);
                Assert.Contains(nameof(QuickTranslateViewModel.ShowBusyProgress), busyNotified);
                Assert.True(vm.Speak.IsSpeaking);
                Assert.Contains("active", speakBtn.Classes);

                // Starting a new translation silently cancels active Speak without leaving VM_Speak_PlaybackStopped.
                vm.SourceText = "hello";
                Assert.True(await vm.TranslateAsync());
                Pump(6);
                Assert.False(vm.Speak.IsSpeaking);
                Assert.False(vm.Speak.IsFetching);
                Assert.False(vm.ShowBusyProgress);
                Assert.DoesNotContain("active", speakBtn.Classes);
                Assert.NotEqual(Loc.T("VM_Speak_PlaybackStopped"), vm.Status);
                Assert.Equal("translated-hello", vm.OutputText);

                // Finish cleanly and verify CanSpeak allows stopping even if IsBusy becomes true while IsSpeaking.
                speech.Reset();
                var speakTask2 = vm.Speak.ToggleCommand.ExecuteAsync(null);
                await WithTimeout(speech.SpeakStarted.Task, "quick second speak started");
                vm.IsBusy = true;
                Assert.True(vm.CanSpeak);
                vm.IsBusy = false;
                vm.Speak.Cancel(silent: true);
                await WithTimeout(speakTask2, "quick second speak stopped");
            }
            finally
            {
                speech.SpeakRelease.TrySetResult();
                quick.Close();
            }
        });
    }

    [AvaloniaFact]
    public void SearchablePicker_UnlistedLangItem_DisplaysLabelAndNeverBlanks()
    {
        var picker = new SearchablePicker
        {
            Width = 240,
            ItemsSource = GlossaryViewModel.LanguageChoices,
            PlaceholderText = "Select language",
            SelectedItem = GlossaryViewModel.LanguageChoices[0],
        };
        var host = new Window { Width = 360, Height = 200, Content = picker };
        host.Show();
        Pump(6);
        try
        {
            var triggerLabel = VisualExtensions.GetVisualDescendants(picker)
                .OfType<Button>()
                .First(b => b.Classes.Contains("pickerTrigger"))
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .First();

            var unlisted = new LangItem("tlh", Languages.NameOf("tlh"));
            picker.SelectedItem = unlisted;
            Pump(4);

            Assert.Equal(-1, picker.SelectedIndex);
            Assert.Equal(unlisted, picker.SelectedItem);
            Assert.Equal("tlh", triggerLabel.Text);
            Assert.DoesNotContain("placeholder", triggerLabel.Classes);

            // Even a LangItem with an empty Name falls back to its ISO code rather than blanking.
            picker.SelectedItem = new LangItem("qya", "");
            Pump(4);
            Assert.Equal("qya", triggerLabel.Text);
            Assert.DoesNotContain("placeholder", triggerLabel.Classes);
        }
        finally
        {
            host.Close();
        }
    }

    sealed class UiBlockingProbeHandler(string targetUrlPrefix = "https://api.example.com/") : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (!url.StartsWith(targetUrlPrefix, StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            Started.TrySetResult();
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    sealed class UiStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [AvaloniaFact]
    public void OnboardingWindow_PlaceholderAndPresetFocusTargets()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        using var vm = new OnboardingViewModel(new SettingsService(settings));
        vm.Step = 1;
        var win = new OnboardingWindow(vm);
        win.Show();
        Pump(8);
        try
        {
            var providerNameBox = win.FindControl<TextBox>("ProviderNameBox")!;
            var apiKeyBox = win.FindControl<TextBox>("ApiKeyBox")!;
            Assert.Equal(Loc.T("Settings_Providers_Name_AutoName"), providerNameBox.PlaceholderText);
            Assert.NotEqual("OpenAI", providerNameBox.PlaceholderText);

            var presetButtons = VisualExtensions.GetVisualDescendants(win)
                .OfType<Button>()
                .Where(b => b.Classes.Contains("presetChip") && b.DataContext is OnboardingViewModel.ProviderPreset)
                .ToList();

            var customBtn = presetButtons.First(b => ((OnboardingViewModel.ProviderPreset)b.DataContext!).Id == "custom");
            customBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(4);
            Assert.Equal("custom", vm.SelectedPreset.Id);
            Assert.Equal(Loc.T("Settings_Providers_Name_AutoName"), providerNameBox.PlaceholderText);
            Assert.True(providerNameBox.IsFocused, "Clicking 'custom' preset must focus ProviderNameBox");

            var openAiBtn = presetButtons.First(b => ((OnboardingViewModel.ProviderPreset)b.DataContext!).Id == "openai");
            openAiBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(4);
            Assert.Equal("openai", vm.SelectedPreset.Id);
            Assert.True(apiKeyBox.IsFocused, "Clicking cloud preset must focus ApiKeyBox");
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public async Task OnboardingWindow_IsAdvancingDisablesNavigationPresetAndChipControlsDuringProbeAwait()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new UiBlockingProbeHandler();
        using var http = new HttpClient(handler);

        // 1. With an added chip, IsAdvancing disables primary, Back, DiscardDraft, Test, AddAnother, presets, and chips
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "Existing", BaseUrl = "https://existing.example/v1", ApiKey = "sk-0", Model = "m0" }],
        };
        using var vm = new OnboardingViewModel(new SettingsService(settings), http);
        vm.Step = 1;
        var win = new OnboardingWindow(vm);
        win.Show();
        Pump(8);
        try
        {
            vm.BaseUrl = "https://api.example.com/v1";
            vm.ApiKey = "sk-2";
            vm.Model = "m2";
            Pump(2);

            var probeTask = vm.TestConnectionCommand.ExecuteAsync(null);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Pump(2);

            var nextTask = vm.NextCommand.ExecuteAsync(null);
            Pump(2);

            Assert.True(vm.IsAdvancing);
            var primaryBtn = VisualExtensions.GetVisualDescendants(win).OfType<Button>().First(b => b.Classes.Contains("dialogPrimary"));
            var backBtn = VisualExtensions.GetVisualDescendants(win).OfType<Button>().First(b => b.Command == vm.BackCommand);
            var discardBtn = VisualExtensions.GetVisualDescendants(win).OfType<Button>().First(b => b.Command == vm.DiscardDraftCommand);
            var testBtn = VisualExtensions.GetVisualDescendants(win).OfType<IconButton>().First(b => b.Command == vm.TestConnectionCommand);
            var addBtn = VisualExtensions.GetVisualDescendants(win).OfType<IconButton>().First(b => b.Command == vm.AddAnotherProviderCommand);
            var presetBtns = VisualExtensions.GetVisualDescendants(win)
                .OfType<Button>()
                .Where(b => b.Classes.Contains("presetChip"))
                .ToList();
            var chipEditBtn = VisualExtensions.GetVisualDescendants(win)
                .OfType<Border>()
                .Where(b => b.Classes.Contains("addedChip"))
                .SelectMany(VisualExtensions.GetVisualDescendants)
                .OfType<Button>()
                .First();

            Assert.False(primaryBtn.IsEnabled);
            Assert.False(backBtn.IsEnabled);
            Assert.False(discardBtn.IsEnabled);
            Assert.False(testBtn.IsEnabled);
            Assert.False(addBtn.IsEnabled);
            Assert.NotEmpty(presetBtns);
            Assert.All(presetBtns, b => Assert.False(b.IsEffectivelyEnabled));
            Assert.False(chipEditBtn.IsEffectivelyEnabled);

            handler.Release.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"m2"}]}""", Encoding.UTF8, "application/json"),
            });
            await WithTimeout(nextTask, "onboarding nextTask");
            await WithTimeout(probeTask, "onboarding probeTask");
            Pump(4);

            Assert.False(vm.IsAdvancing);
            Assert.Equal(2, vm.Step);
            Assert.True(primaryBtn.IsEnabled);
        }
        finally
        {
            win.Close();
        }

        // 2. Without added chips, Skip button is also disabled while IsAdvancing
        var handler2 = new UiBlockingProbeHandler();
        using var http2 = new HttpClient(handler2);
        using var vm2 = new OnboardingViewModel(new SettingsService(new AppSettings { PersistenceDisabled = true }), http2);
        vm2.Step = 1;
        var win2 = new OnboardingWindow(vm2);
        win2.Show();
        Pump(8);
        try
        {
            vm2.BaseUrl = "https://api.example.com/v1";
            vm2.ApiKey = "sk-3";
            vm2.Model = "m3";
            var probe2 = vm2.TestConnectionCommand.ExecuteAsync(null);
            await handler2.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var next2 = vm2.NextCommand.ExecuteAsync(null);
            Pump(2);

            var skipBtn = VisualExtensions.GetVisualDescendants(win2).OfType<Button>().First(b => b.Command == vm2.SkipCommand);
            Assert.True(vm2.IsAdvancing);
            Assert.False(skipBtn.IsEffectivelyEnabled);

            handler2.Release.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"m3"}]}""", Encoding.UTF8, "application/json"),
            });
            await WithTimeout(next2, "onboarding next2");
            await WithTimeout(probe2, "onboarding probe2");
        }
        finally
        {
            win2.Close();
        }
    }

    [AvaloniaFact]
    public async Task OnboardingWindow_SampleErrorShowsRetryLabel_AndShutdownClosingPreservesFirstRunState()
    {
        // 1. Sample translation error switches the sample IconButton label to Footer_Retry
        var sampleSettings = new AppSettings { PersistenceDisabled = true };
        using var http = new HttpClient(new UiStubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var sampleVm = new OnboardingViewModel(new SettingsService(sampleSettings), http);
        sampleVm.NextCommand.Execute(null); // -> Step 1
        var ollama = Assert.Single(sampleVm.Presets, p => p.Id == "ollama");
        sampleVm.SelectPresetCommand.Execute(ollama);
        sampleVm.Model = "gemma4:12b";
        sampleVm.NextCommand.Execute(null); // -> Step 2

        var sampleWin = new OnboardingWindow(sampleVm);
        sampleWin.Show();
        Pump(8);
        try
        {
            var sampleBtn = VisualExtensions.GetVisualDescendants(sampleWin)
                .OfType<IconButton>()
                .First(b => b.Command == sampleVm.RunSampleTranslationCommand);
            Assert.Equal(Loc.T("Onboarding_Sample_TryButton"), sampleBtn.Label);

            await sampleVm.RunSampleTranslationCommand.ExecuteAsync(null);
            Pump(4);

            Assert.True(sampleVm.HasSampleError);
            Assert.Equal(Loc.T("Footer_Retry"), sampleBtn.Label);
        }
        finally
        {
            sampleWin.Close();
        }

        // 2. OS / ApplicationShutdown / transition close preserves OnboardingCompleted == false on first-run profile
        var closeCore = typeof(Window).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)!;

        foreach (var reason in new[] { WindowCloseReason.ApplicationShutdown, WindowCloseReason.OSShutdown })
        {
            var firstRun = new AppSettings { PersistenceDisabled = true, OnboardingCompleted = false };
            var vmShutdown = new OnboardingViewModel(new SettingsService(firstRun));
            vmShutdown.Step = 1;
            vmShutdown.ApiKey = "sk-unsaved"; // HasUnsavedProgress == true; shutdown must not prompt or persist
            var winShutdown = new OnboardingWindow(vmShutdown);
            winShutdown.Show();
            Pump(6);

            closeCore.Invoke(winShutdown, [reason, false, false]);
            Pump(4);
            Assert.False(winShutdown.IsVisible);
            Assert.False(firstRun.OnboardingCompleted);
        }

        if (Application.Current is App app)
        {
            var firstRunTrans = new AppSettings { PersistenceDisabled = true, OnboardingCompleted = false };
            var vmTrans = new OnboardingViewModel(new SettingsService(firstRunTrans));
            vmTrans.Step = 1;
            vmTrans.ApiKey = "sk-unsaved";
            var winTrans = new OnboardingWindow(vmTrans);
            winTrans.Show();
            Pump(6);

            app.IsUpdating = true;
            try
            {
                winTrans.Close();
                Pump(4);
            }
            finally
            {
                app.IsUpdating = false;
            }
            Assert.False(winTrans.IsVisible);
            Assert.False(firstRunTrans.OnboardingCompleted);
        }

        // 3. Explicit user close on fresh profile persists OnboardingCompleted == true
        var userCloseSettings = new AppSettings { PersistenceDisabled = true, OnboardingCompleted = false };
        var vmUser = new OnboardingViewModel(new SettingsService(userCloseSettings));
        var winUser = new OnboardingWindow(vmUser);
        winUser.Show();
        Pump(6);
        winUser.Close();
        Pump(4);
        Assert.True(userCloseSettings.OnboardingCompleted);
    }

    [AvaloniaFact]
    public async Task MainWindow_OpenOnboardingAsync_DoesNotStackOverVisibleOwnedWindow()
    {
        await WithTempHomeAsync(async _ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(8);
            try
            {
                UpdaterWindow.ShowFor(
                    main,
                    new UpdateResponse("9.9.9", "https://github.com/hakata-project/hakata/releases/tag/v9.9.9", "notes"),
                    new AppMetadata());
                Pump(8);

                var ownedUpdater = Assert.Single(main.OwnedWindows.OfType<UpdaterWindow>());
                Assert.True(ownedUpdater.IsVisible);

                var openOnboarding = typeof(MainWindow).GetMethod("OpenOnboardingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)openOnboarding.Invoke(main, null)!;
                Pump(6);

                Assert.Empty(main.OwnedWindows.OfType<OnboardingWindow>());
                Assert.False(main.IsSettingsOpen);
                Assert.Single(main.OwnedWindows);
            }
            finally
            {
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                main.ForceClose();
            }
        });
    }

    sealed class UiRecordingLangApplier : ILanguageApplier
    {
        public string LastApplied { get; private set; } = "";
        public void Apply(string? code) => LastApplied = code ?? "";
    }

    sealed class UiRecordingThemeApplier : IThemeApplier
    {
        public ThemeMode? LastApplied { get; private set; }
        public void Apply(ThemeMode theme) => LastApplied = theme;
    }

    [AvaloniaFact]
    public void OnboardingWindow_ClosingWhileTransitioning_SuppressesAppearanceRollbackAndDoesNotPersistFirstRun()
    {
        var app = Assert.IsType<App>(Application.Current);
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = false,
            UiLanguage = "en",
            Theme = ThemeMode.Light,
        };
        var langApplier = new UiRecordingLangApplier();
        var themeApplier = new UiRecordingThemeApplier();
        using var vm = new OnboardingViewModel(new SettingsService(settings), themeApplier: themeApplier, languageApplier: langApplier);
        var win = new OnboardingWindow(vm);
        win.Show();
        Pump(6);

        vm.SelectedUiLanguage = Assert.Single(SettingsViewModel.UiLanguageChoices, c => c.Code == "ja");
        vm.SelectedTheme = SettingsViewModel.ThemeChoices[2]; // Dark
        Assert.Equal("ja", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Dark, themeApplier.LastApplied);

        app.IsUpdating = true;
        try
        {
            win.Close();
            Pump(4);
        }
        finally
        {
            app.IsUpdating = false;
        }

        Assert.False(win.IsVisible);
        Assert.False(settings.OnboardingCompleted);
        Assert.Equal("ja", langApplier.LastApplied);
        Assert.Equal(ThemeMode.Dark, themeApplier.LastApplied);
    }

    [AvaloniaFact]
    public async Task MainWindow_OpenSettingsAsync_ActivatesVisibleUpdaterWindowInsteadOfStacking()
    {
        await WithTempHomeAsync(async _ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.OnboardingCompleted = true;
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(8);
            try
            {
                UpdaterWindow.ShowFor(
                    main,
                    new UpdateResponse("9.9.9", "https://github.com/hakata-project/hakata/releases/tag/v9.9.9", "notes"),
                    new AppMetadata());
                Pump(8);

                var updater = Assert.Single(main.OwnedWindows.OfType<UpdaterWindow>());
                Assert.True(updater.IsVisible);

                var openSettings = typeof(MainWindow).GetMethod("OpenSettingsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)openSettings.Invoke(main, [null])!;
                Pump(6);

                Assert.Empty(main.OwnedWindows.OfType<SettingsWindow>());
                Assert.Single(main.OwnedWindows);
                Assert.True(updater.IsVisible);
            }
            finally
            {
                foreach (var owned in main.OwnedWindows.ToList())
                    owned.Close();
                main.ForceClose();
            }
        });
    }
}
