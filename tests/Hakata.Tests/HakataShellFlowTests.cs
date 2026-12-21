using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

/// <summary>Gating and flow logic for the optional GNOME Shell extension (selection capture, double copy, paste).</summary>
public sealed class HakataShellFlowTests : SelfTestBase
{
    sealed class FakeShellBridge : IHakataShellBridge
    {
        public bool Available = true;
        public string Clipboard = "";
        public string Primary = "";
        public bool PasteResult = true;
        public int PasteCalls;
        public readonly List<string> Reads = [];
        public Action<string>? Changed;

        public Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default)
        {
            if (!Available)
                return Task.FromResult<string?>(null);
            Reads.Add(selection);
            return Task.FromResult<string?>(selection == "primary" ? Primary : Clipboard);
        }

        public Task<bool> SendPasteAsync(CancellationToken ct = default)
        {
            if (!Available)
                return Task.FromResult(false);
            PasteCalls++;
            return Task.FromResult(PasteResult);
        }

        public ShellWindow? Active; // null = extension without targeted paste
        public ShellPasteResult PasteTextResult;
        public readonly List<ShellPasteRequest> PasteTextCalls = [];

        public Task<ShellWindow?> GetActiveWindowAsync(CancellationToken ct = default) => Task.FromResult(Active);

        public Task<ShellPasteResult> PasteTextAsync(ShellPasteRequest request, CancellationToken ct = default)
        {
            PasteTextCalls.Add(request);
            return Task.FromResult(PasteTextResult);
        }

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(Available);

        public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default) => Task.FromResult(false);

        public readonly List<(string Title, int Dx, int Dy)> PlaceCalls = [];

        public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default)
        {
            PlaceCalls.Add((title, dx, dy));
            return Task.FromResult(true);
        }

        public Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default) =>
            Task.FromResult<(int X, int Y)?>(null);

        public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default) => Task.FromResult(false);

        public IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null)
        {
            Changed = onChanged;
            onAvailabilityChanged?.Invoke(Available);
            return new Stop(this);
        }

        sealed class Stop(FakeShellBridge owner) : IDisposable
        {
            public void Dispose() => owner.Changed = null;
        }
    }

    sealed class Rig : IDisposable
    {
        public required GlobalHotkeyService Service;
        public required Window Host;
        public required FakeShellBridge Bridge;
        public readonly List<QuickTranslateTrigger> Triggers = [];

        public void Dispose()
        {
            Service.Detach();
            Service.Dispose();
            Host.Close();
        }
    }

    Rig CreateRig(bool doubleCopy, bool nativeWayland = true, bool attach = true)
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            DoubleCopyEnabled = doubleCopy,
        };
        var bridge = new FakeShellBridge();
        var host = new Window { Width = 200, Height = 120, ShowActivated = false };
        host.Show();
        Pump(4);
        Assert.False(host.IsActive, "test host must not look like the active Hakata window");
        var service = new GlobalHotkeyService(
            new SettingsService(settings),
            macOsPermissions: null,
            isNativeWaylandOverride: () => nativeWayland,
            createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, new LinuxWaylandTests.FakeWaylandTransport(), _ => { }),
            createPortalClient: () => new XdgPortalGlobalShortcutsClient(new LinuxWaylandTests.FakeXdgShortcutsTransport { Available = false }, _ => { }),
            desktopIntegration: null,
            shellBridge: bridge);
        var rig = new Rig { Service = service, Host = host, Bridge = bridge };
        service.QuickTranslateRequested += rig.Triggers.Add;
        if (attach)
        {
            service.Attach(host);
            Pump(4);
        }
        return rig;
    }

    async Task<bool> WaitUntilAsync(Func<bool> condition, int ms = 1500)
    {
        for (var i = 0; i < ms / 10 && !condition(); i++)
        {
            Pump(1);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        return condition();
    }

    async Task CopyTwiceAsync(Rig rig, string text)
    {
        rig.Bridge.Clipboard = text;
        rig.Bridge.Changed!("clipboard");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        rig.Bridge.Changed!("clipboard");
    }

    [AvaloniaFact]
    public async Task DoubleCopy_ExtensionPresent_OpensQuickTranslate()
    {
        using var rig = CreateRig(doubleCopy: true);
        Assert.NotNull(rig.Bridge.Changed);

        await CopyTwiceAsync(rig, "  hello world ");

        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "double copy was not detected");
        var trigger = Assert.Single(rig.Triggers);
        Assert.Equal("hello world", trigger.Text);
        Assert.True(trigger.FromDoubleCopy);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_HeldCtrlC_DoesNotTrigger_AndNextRealOneDoes()
    {
        using var rig = CreateRig(doubleCopy: true);
        rig.Bridge.Active = new ShellWindow(42, IsHakata: false);
        rig.Bridge.Clipboard = "held";
        rig.Bridge.Changed!("clipboard");
        await Task.Delay(400, TestContext.Current.CancellationToken); // keyboard repeat delay
        for (var i = 0; i < 40; i++)
        {
            rig.Bridge.Changed!("clipboard");
            await Task.Delay(30, TestContext.Current.CancellationToken);
        }
        await Task.Delay(700, TestContext.Current.CancellationToken);
        Pump(2);
        Assert.Empty(rig.Triggers);

        await CopyTwiceAsync(rig, "again");
        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "double copy was not detected");
        Assert.Equal(42ul, Assert.Single(rig.Triggers).ShellWindowId);
    }

    [AvaloniaTheory]
    [InlineData(42ul, false, "selected", 42ul)]
    [InlineData(43ul, true, "", 0ul)] // pressed inside Hakata: what is selected elsewhere is not meant
    [InlineData(0ul, false, "selected", 0ul)]
    public async Task HotkeyCapture_RemembersActiveWindow(ulong id, bool isHakata, string expectedText, ulong expectedTarget)
    {
        using var rig = CreateRig(doubleCopy: false);
        rig.Bridge.Primary = "selected";
        rig.Bridge.Active = new ShellWindow(id, isHakata);

        SingleInstanceBridge.RequestQuickTranslate("tok");

        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "trigger not raised");
        Assert.Equal(expectedText, rig.Triggers[0].Text);
        Assert.Equal(expectedTarget, rig.Triggers[0].ShellWindowId);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)] // the user moved to another window while the model was working
    public async Task PasteResult_GoesOnlyIntoTheOriginalWindow(bool stillThere)
    {
        var bridge = new FakeShellBridge
        {
            PasteTextResult = stillThere ? ShellPasteResult.Pasted : ShellPasteResult.NotPasted,
        };
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            QuickTranslateAction = QuickTranslateAction.PasteResult,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "sk-provider", Model = "m" }],
            SourceLang = "en",
            TargetLang = "de",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        using var translationCoord = new TranslationCoordinator(new EchoProviderStub(), settings, history);
        using var hotkeyService = new GlobalHotkeyService(settingsService, macOsPermissions: null, isNativeWaylandOverride: () => true,
            createWaylandDataControl: null, createPortalClient: null, desktopIntegration: null, shellBridge: bridge);
        var clipHost = new Window();
        clipHost.Show();
        var clipboard = clipHost.Clipboard!;
        await clipboard.SetTextAsync("untouched");
        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)) { ShellBridge = bridge },
            () => clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _, _, _, _, _) => { },
            openSettings: _ => { },
            isNativeWaylandOverride: () => true);
        try
        {
            await coord.HandleQuickTranslateAsync(
                new QuickTranslateTrigger("hello world", IntPtr.Zero, default, FromDoubleCopy: false, ShellWindowId: 42));
            await coord.WhenIdleAsync();

            var call = Assert.Single(bridge.PasteTextCalls);
            Assert.Equal(42ul, call.WindowId);
            Assert.False(call.ActivateWindow);
            Assert.Contains("hello world", call.Text);
            Assert.Equal(0, bridge.PasteCalls); // never a blind Ctrl+V as well
            Assert.Equal("untouched", await clipboard.TryGetTextAsync());
            Assert.Equal(stillThere, coord.QuickPopup is null); // otherwise the result is shown instead
        }
        finally
        {
            coord.CloseAll();
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_OwnClipboardWrite_IsIgnored()
    {
        using var rig = CreateRig(doubleCopy: true);

        // Hakata writes the clipboard itself: the suppression window opens before the signals arrive.
        rig.Service.SuppressClipboardMonitoring();
        await CopyTwiceAsync(rig, "own translation");

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Pump(2);
        Assert.Empty(rig.Triggers);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_SettingOff_NeverReadsClipboard()
    {
        using var rig = CreateRig(doubleCopy: false);

        await CopyTwiceAsync(rig, "hello");

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Pump(2);
        Assert.Empty(rig.Triggers);
        Assert.Empty(rig.Bridge.Reads);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_PrimaryChangesAndDifferentTexts_DoNotTrigger()
    {
        using var rig = CreateRig(doubleCopy: true);

        rig.Bridge.Clipboard = "a";
        rig.Bridge.Changed!("primary");
        rig.Bridge.Changed!("primary");
        Assert.Empty(rig.Bridge.Reads);

        rig.Bridge.Changed!("clipboard");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        rig.Bridge.Clipboard = "b";
        rig.Bridge.Changed!("clipboard");

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Pump(2);
        Assert.Empty(rig.Triggers);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_ExtensionAbsent_Unchanged()
    {
        using var rig = CreateRig(doubleCopy: true);
        rig.Bridge.Available = false;

        await CopyTwiceAsync(rig, "hello");

        await Task.Delay(300, TestContext.Current.CancellationToken);
        Pump(2);
        Assert.Empty(rig.Triggers);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_NotNativeWayland_NoMonitorEffect()
    {
        using var rig = CreateRig(doubleCopy: true, nativeWayland: false, attach: false);
        rig.Service.OnShellSelectionChanged("clipboard");
        rig.Service.OnShellSelectionChanged("clipboard");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(rig.Bridge.Reads);
        Assert.Empty(rig.Triggers);
    }

    [AvaloniaFact]
    public async Task Paste_SentOnlyOnNativeWaylandWithExtension()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var rig = CreateRig(doubleCopy: false))
        {
            Assert.True(await rig.Service.TrySendPasteViaShellAsync(ct));
            Assert.Equal(1, rig.Bridge.PasteCalls);

            rig.Bridge.PasteResult = false; // extension rate-limited / failed
            Assert.False(await rig.Service.TrySendPasteViaShellAsync(ct));

            rig.Bridge.Available = false;
            Assert.False(await rig.Service.TrySendPasteViaShellAsync(ct));
            Assert.Equal(2, rig.Bridge.PasteCalls);
        }

        using var x11 = CreateRig(doubleCopy: false, nativeWayland: false, attach: false);
        Assert.False(await x11.Service.TrySendPasteViaShellAsync(ct));
        Assert.Equal(0, x11.Bridge.PasteCalls);
    }

    [AvaloniaFact]
    public async Task HotkeyCapture_UsesShellPrimarySelection_WhenPresent()
    {
        using var rig = CreateRig(doubleCopy: false);
        rig.Bridge.Primary = "  selected text \n";

        SingleInstanceBridge.RequestQuickTranslate("tok-1");

        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "trigger not raised");
        var trigger = Assert.Single(rig.Triggers);
        Assert.Equal("selected text", trigger.Text);
        Assert.False(trigger.FromDoubleCopy);
        Assert.Contains("primary", rig.Bridge.Reads);
    }

    [AvaloniaFact]
    public async Task HotkeyCapture_ExtensionAbsentOrEmpty_FallsBackToEmptyCapture()
    {
        using var rig = CreateRig(doubleCopy: false);
        rig.Bridge.Primary = "";

        SingleInstanceBridge.RequestQuickTranslate("tok-2");

        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "trigger not raised");
        Assert.Equal("", Assert.Single(rig.Triggers).Text);
    }

    // On the UI thread: session changes notify any settings view model an earlier UI test left alive.
    [AvaloniaFact]
    public void Capabilities_FollowExtensionAvailability_OnNativeWaylandOnly()
    {
        try
        {
            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k == "WAYLAND_DISPLAY" ? "wayland-0" : null);
            LinuxSession.SetRemoteDesktopPortalAvailable(false);
            var before = LinuxSession.CurrentCapabilities;
            Assert.True(before.IsNativeWayland);
            Assert.False(before.CanCaptureSelection);
            Assert.False(before.CanMonitorDoubleCopy);
            Assert.False(before.CanSynthesizeInput);

            var present = LinuxSession.SetShellExtensionAvailable(true);
            Assert.True(present.CanCaptureSelection);
            Assert.True(present.CanMonitorDoubleCopy);
            Assert.True(present.CanSynthesizeInput);

            // Data-control state changes must not clobber the extension-provided capabilities.
            var afterDc = LinuxSession.SetBackgroundClipboardCapability(WaylandClipboardCapability.UnsupportedByCompositor);
            Assert.True(afterDc.CanCaptureSelection);
            Assert.True(afterDc.CanMonitorDoubleCopy);
            Assert.True(afterDc.CanSynthesizeInput);

            var gone = LinuxSession.SetShellExtensionAvailable(false);
            Assert.False(gone.CanCaptureSelection);
            Assert.False(gone.CanMonitorDoubleCopy);
            Assert.False(gone.CanSynthesizeInput);

            // Real data-control keeps working without the extension, and survives its disappearance.
            LinuxSession.SetBackgroundClipboardCapability(WaylandClipboardCapability.AvailableExtDataControl);
            LinuxSession.SetShellExtensionAvailable(true);
            var both = LinuxSession.SetShellExtensionAvailable(false);
            Assert.True(both.CanCaptureSelection);
            Assert.True(both.CanMonitorDoubleCopy);
            Assert.False(both.CanSynthesizeInput);

            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k == "XDG_SESSION_TYPE" ? "x11" : k == "DISPLAY" ? ":0" : null);
            var x11 = LinuxSession.SetShellExtensionAvailable(true);
            Assert.False(x11.IsNativeWayland);
            Assert.False(x11.CanMonitorDoubleCopy);
            Assert.False(x11.CanSynthesizeInput);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    sealed class EchoProviderStub : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(
            string text,
            string from,
            string to,
            TranslationOptions options,
            QualityTier tier,
            [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null,
            Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return $"[{from}->{to}] {text}";
        }
    }

    sealed class NoopProvider : StubTranslationProvider
    {
    }

    [AvaloniaFact]
    public async Task QuickPopup_OnNativeWayland_PlacesNearPointerOnce_AndPinnedReuseDoesNotReplace()
    {
        var bridge = new FakeShellBridge();
        var settings = new AppSettings { PersistenceDisabled = true, OnboardingCompleted = true };
        var settingsService = new SettingsService(settings);
        var history = new History();
        using var translationCoord = new TranslationCoordinator(new NoopProvider(), settings, history);
        using var hotkeyService = new GlobalHotkeyService(settingsService, isNativeWaylandOverride: () => true);
        var clipHost = new Window();
        clipHost.Show();
        var clipboard = clipHost.Clipboard!;
        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history))
            {
                ShellBridge = bridge,
            },
            () => clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _, _, _, _, _) => { },
            openSettings: _ => { },
            isNativeWaylandOverride: () => true);
        try
        {
            // Tray path: new popup -> exactly one placement request after Opened.
            await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
            Assert.NotNull(coord.QuickPopup);
            Assert.True(await WaitUntilAsync(() => bridge.PlaceCalls.Count == 1), "popup was not placed via shell");
            Assert.Equal((coord.QuickPopup!.Title ?? "", 12, 18), bridge.PlaceCalls[0]);

            // Pinned popup is reused where it is: no new placement.
            ((QuickTranslateViewModel)coord.QuickPopup.DataContext!).IsPinned = true;
            await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Single(bridge.PlaceCalls);

            // Hotkey path with a pinned popup: also reused, not re-placed.
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false));
            Pump(2);
            Assert.Single(bridge.PlaceCalls);

            // Unpinned: a fresh popup is placed again.
            ((QuickTranslateViewModel)coord.QuickPopup!.DataContext!).IsPinned = false;
            await coord.HandleTrayQuickTranslateAsync(fromClipboard: false);
            Assert.True(await WaitUntilAsync(() => bridge.PlaceCalls.Count == 2), "second popup was not placed");
        }
        finally
        {
            coord.CloseAll();
            clipHost.Close();
        }
    }
}
