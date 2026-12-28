using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

/// <summary>
/// Gating and flow logic for the desktop integrations: the optional GNOME Shell extension (selection capture, double
/// copy, paste) and KDE, where a KWin script moves the focus and the RemoteDesktop portal presses Ctrl+V.
/// </summary>
public sealed class HakataShellFlowTests : SelfTestBase
{
    internal sealed class FakeShellBridge : IHakataShellBridge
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
            if (!Available || PastesThroughPortal)
                return Task.FromResult(false);
            PasteCalls++;
            return Task.FromResult(PasteResult);
        }

        public bool PastesThroughPortal { get; init; } // true = KDE
        public bool FocusResult = true;
        public Action? Focusing;
        public readonly List<(ulong WindowId, bool ActivateWindow)> FocusCalls = [];

        public TaskCompletionSource? FocusAnswer; // set = the compositor takes its time, answers on a background thread

        public async Task<bool> FocusWindowAsync(ulong windowId, bool activateWindow, CancellationToken ct = default)
        {
            Focusing?.Invoke();
            FocusCalls.Add((windowId, activateWindow));
            if (FocusAnswer is not null)
                await FocusAnswer.Task.WaitAsync(ct).ConfigureAwait(false);
            return FocusResult;
        }

        public readonly List<string> FullScreenMessages = [];
        public bool FullScreenAnswer = true;

        public Task<bool> ShowOverFullScreenAsync(string text, CancellationToken ct = default)
        {
            FullScreenMessages.Add(text);
            return Task.FromResult(FullScreenAnswer);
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
        public int PlaceFailuresLeft; // the compositor does not know the window yet

        public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default)
        {
            PlaceCalls.Add((title, dx, dy));
            if (PlaceFailuresLeft == 0)
                return Task.FromResult(true);

            PlaceFailuresLeft--;
            return Task.FromResult(false);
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

    Rig CreateRig(bool doubleCopy, bool nativeWayland = true, bool attach = true,
        FakeShellBridge? shellBridge = null, XdgPortalRemoteDesktopClient? remoteDesktop = null,
        LinuxWaylandTests.FakeWaylandTransport? wayland = null)
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            DoubleCopyEnabled = doubleCopy,
        };
        var bridge = shellBridge ?? new FakeShellBridge();
        var host = new Window { Width = 200, Height = 120, ShowActivated = false };
        host.Show();
        Pump(4);
        Assert.False(host.IsActive, "test host must not look like the active Hakata window");
        var service = new GlobalHotkeyService(
            new SettingsService(settings),
            macOsPermissions: null,
            isNativeWaylandOverride: () => nativeWayland,
            createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, wayland ?? new LinuxWaylandTests.FakeWaylandTransport(), _ => { }),
            createPortalClient: () => new XdgPortalGlobalShortcutsClient(new LinuxWaylandTests.FakeXdgShortcutsTransport { Available = false }, _ => { }),
            desktopIntegration: null,
            shellBridge: bridge,
            remoteDesktop: remoteDesktop);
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
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "GNOME Shell bridge; macOS uses a shorter repeat window");
        using var rig = CreateRig(doubleCopy: true);
        rig.Bridge.Active = new ShellWindow(42, IsHakata: false, AppId: "test-app");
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
        var trigger = Assert.Single(rig.Triggers);
        Assert.Equal(42ul, trigger.ShellWindowId);
        Assert.Equal("test-app", trigger.ShellAppName);
    }

    [AvaloniaTheory]
    [InlineData(42ul, false, "selected", 42ul)]
    [InlineData(43ul, true, "", 0ul)] // pressed inside Hakata: what is selected elsewhere is not meant
    [InlineData(0ul, false, "selected", 0ul)]
    public async Task HotkeyCapture_RemembersActiveWindow(ulong id, bool isHakata, string expectedText, ulong expectedTarget)
    {
        using var rig = CreateRig(doubleCopy: false);
        rig.Bridge.Primary = "selected";
        rig.Bridge.Active = new ShellWindow(id, isHakata, "test-app");

        SingleInstanceBridge.RequestQuickTranslate("tok");

        Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "trigger not raised");
        Assert.Equal(expectedText, rig.Triggers[0].Text);
        Assert.Equal(expectedTarget, rig.Triggers[0].ShellWindowId);
        Assert.Equal(expectedTarget == 0 ? null : "test-app", rig.Triggers[0].ShellAppName);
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

    const string FakeSecret = "sk-proj-" + "abcdefghijklmnopqrstuvwxyz0123456789ABCD"; // split, or GitHub blocks the push as a leaked key

    static XdgPortalRemoteDesktopClient CreateKdePortal(LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport transport) =>
        new(() => transport, () => true, new LinuxKdeAndRemoteDesktopTests.InMemoryTokenStore(), sendVAsKeycode: true);

    static QuickTranslateTrigger TriggerFrom(ulong? windowId, string text = "hello world") =>
        new(text, IntPtr.Zero, default, FromDoubleCopy: false, ShellWindowId: windowId);

    /// <summary>Quick translate set to "paste the result".</summary>
    static QuickTranslateCoordinator CreatePasteResultCoordinator(Rig rig) =>
        CreateCoordinator(rig, QuickTranslateAction.PasteResult);

    static QuickTranslateCoordinator CreateCoordinator(
        Rig rig, QuickTranslateAction action, TimeSpan translationTime = default, string? answer = null)
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            QuickTranslateAction = action,
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "sk-provider", Model = "m" }],
            SourceLang = "en",
            TargetLang = "de",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var translationCoord = new TranslationCoordinator(
            new EchoProviderStub { TranslationTime = translationTime, Answer = answer }, settings, history);
        return new QuickTranslateCoordinator(
            settingsService,
            rig.Service,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)) { ShellBridge = rig.Bridge },
            () => rig.Host.Clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _, _, _, _, _) => { },
            openSettings: _ => { },
            isNativeWaylandOverride: () => true);
    }

    /// <summary>Translates and pastes on a simulated KDE desktop. True when the popup was shown instead.</summary>
    static async Task<bool> TranslateAndPasteOnKdeAsync(Rig rig, ulong? windowId)
    {
        var coord = CreatePasteResultCoordinator(rig);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(windowId));
            await coord.WhenIdleAsync();
            return coord.QuickPopup is not null;
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaFact]
    public async Task Kde_PasteResult_PastesOnceIntoTheOriginalWindow()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);

        var popupShown = await TranslateAndPasteOnKdeAsync(rig, windowId: 42);

        Assert.False(popupShown);
        Assert.Equal(4, transport.KeyEvents.Count);
        Assert.NotEmpty(rig.Bridge.FocusCalls);
        Assert.All(rig.Bridge.FocusCalls, call => Assert.Equal((42ul, false), call));
        Assert.Contains("hello world", await rig.Host.Clipboard!.TryGetTextAsync());
        // A fullscreen window covers the toast, so KWin gets both of its texts too.
        Assert.Equal([Loc.T("Quick_ToastTranslating"), Loc.T("Quick_ToastPasted")], rig.Bridge.FullScreenMessages);
    }

    [AvaloniaFact]
    public async Task Kde_PasteResult_WarnsAboutATooShortTranslation()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);
        var coord = CreateCoordinator(rig, QuickTranslateAction.PasteResult, answer: "Hallo.");
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42, string.Concat(Enumerable.Repeat("hello world ", 40))));
            await coord.WhenIdleAsync();
        }
        finally
        {
            coord.CloseAll();
        }

        Assert.Equal(Loc.T("Quick_ToastPasted") + "\n" + Loc.T("VM_Quick_TooShort"), rig.Bridge.FullScreenMessages[^1]);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)] // no fullscreen window yet: the user may still switch to one
    public async Task Kde_BusyToast_StaysOverAFullScreenWindow_WithItsCurrentText(bool isCoveredAtFirst)
    {
        var bridge = new FakeShellBridge { PastesThroughPortal = true, FullScreenAnswer = isCoveredAtFirst };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge);
        string? busyText = "Translating";

        rig.Service.KeepOverFullScreenViaShell(Task.CompletedTask, () => busyText);
        await WaitUntilAsync(() => bridge.FullScreenMessages.Count > 0, ms: 3000);
        busyText = "Translating 2/3";
        await Task.Delay(1700, TestContext.Current.CancellationToken);
        Assert.Equal(["Translating", "Translating 2/3"], bridge.FullScreenMessages);

        busyText = null; // done
        await Task.Delay(1700, TestContext.Current.CancellationToken);
        Assert.Equal(2, bridge.FullScreenMessages.Count);
    }

    [AvaloniaFact]
    public async Task Kde_SlowTranslation_KeepsItsMessageOverAFullScreenWindow()
    {
        using var portal = CreateKdePortal(new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport());
        var bridge = new FakeShellBridge { PastesThroughPortal = true };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        var coord = CreateCoordinator(rig, QuickTranslateAction.PasteResult, translationTime: TimeSpan.FromSeconds(2.2));
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42));
            await Task.Delay(1600, TestContext.Current.CancellationToken); // nothing may follow "Pasted"

            var translating = Loc.T("Quick_ToastTranslating");
            Assert.Equal([translating, translating, Loc.T("Quick_ToastPasted")], bridge.FullScreenMessages);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaFact]
    public async Task Kde_WaitingForPermission_DoesNotSayTranslating()
    {
        using var portal = CreateKdePortal(new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport
        {
            OpenDialog = new TaskCompletionSource(),
        });
        var bridge = new FakeShellBridge { PastesThroughPortal = true };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        var coord = CreateCoordinator(rig, QuickTranslateAction.PasteResult);
        try
        {
            var handling = coord.HandleQuickTranslateAsync(TriggerFrom(42));
            var pasting = Loc.T("VM_Quick_Pasting");
            Assert.True(await WaitUntilAsync(() => bridge.FullScreenMessages.Contains(pasting)), "still says that it translates");

            Assert.Equal([Loc.T("Quick_ToastTranslating"), pasting], bridge.FullScreenMessages.Distinct());
            coord.CloseAll();
            await handling;
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaFact]
    public async Task Kde_PasteTip_NamesTheTargetApp_AndForgetsItForAnUnknownWindow()
    {
        using var rig = CreateRig(doubleCopy: false);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42) with { ShellAppName = "Kate" });
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            Assert.Equal(Loc.T("VM_Quick_PasteIntoApp", "Kate"), vm.PasteTip);

            vm.IsPinned = true; // the popup is reused for the next window
            await coord.HandleQuickTranslateAsync(TriggerFrom(null));
            Assert.Equal(Loc.T("VM_Quick_PasteIntoActive"), vm.PasteTip);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    /// <summary>The context hotkey with nothing selected goes on to a reply for the app it was pressed in.</summary>
    [AvaloniaTheory]
    [InlineData(43ul, "Kate")]
    [InlineData(0ul, "Chat")] // pressed in another window of Hakata
    public async Task Kde_ContextHotkey_WithNothingSelected_PastesIntoTheCurrentApp(ulong window, string expectedApp)
    {
        using var rig = CreateRig(doubleCopy: false);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42) with { ShellAppName = "Chat", AsContext = true });
            var popup = coord.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            // The headless platform never takes the activation away from a window by itself.
            typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);

            await coord.HandleQuickTranslateAsync(
                TriggerFrom(window, text: "") with { ShellAppName = window == 0 ? null : "Kate", AsContext = true });
            Assert.Equal(Loc.T("VM_Quick_PasteIntoApp", expectedApp), vm.PasteTip);
            Assert.Equal("hello world", vm.ContextText);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaFact]
    public async Task Kde_PasteResult_ShowsTheResultInstead_WhenTheUserMovedOn()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true, FocusResult = false };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        await rig.Host.Clipboard!.SetTextAsync("untouched");

        var popupShown = await TranslateAndPasteOnKdeAsync(rig, windowId: 42);

        Assert.True(popupShown);
        Assert.Empty(transport.KeyEvents);
        Assert.Equal("untouched", await rig.Host.Clipboard!.TryGetTextAsync());
        // The window the user has moved on to may be fullscreen and cover the toast.
        Assert.Contains(Loc.T("Quick_ToastTranslating"), bridge.FullScreenMessages);
    }

    [AvaloniaFact]
    public async Task Kde_PasteResult_WaitsUntilTheToastIsPlaced()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true, PlaceFailuresLeft = 3 };
        var focusedTooEarly = false;
        bridge.Focusing = () => focusedTooEarly |= bridge.PlaceFailuresLeft > 0;
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);

        await TranslateAndPasteOnKdeAsync(rig, windowId: 42);

        Assert.Equal(4, transport.KeyEvents.Count);
        Assert.False(focusedTooEarly);
    }

    [AvaloniaFact]
    public async Task Kde_NewTrigger_StopsThePasteThatWaitsForPermission()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport { OpenDialog = new TaskCompletionSource() };
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);
        var coord = CreatePasteResultCoordinator(rig);
        try
        {
            var first = coord.HandleQuickTranslateAsync(TriggerFrom(42, "first text"));
            Assert.True(await WaitUntilAsync(() => transport.Calls.Contains("Start")), "the dialog was not opened");

            transport.OpenDialog = null; // the user allows the second request
            await WithTimeout(coord.HandleQuickTranslateAsync(TriggerFrom(42, "second text")), "second trigger");
            await WithTimeout(first, "first trigger");
            await WithTimeout(coord.WhenIdleAsync(), "idle");

            Assert.Equal(4, transport.KeyEvents.Count);
            Assert.Contains("second text", await rig.Host.Clipboard!.TryGetTextAsync());
            Assert.Null(coord.QuickPopup);
        }
        finally
        {
            coord.CloseAll();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseAll_StopsEveryPasteThatWaitsForPermission(bool isKde)
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport { OpenDialog = new TaskCompletionSource() };
        using var portal = CreateKdePortal(transport);
        // Not KDE = GNOME without the extension, or wlroots.
        var bridge = new FakeShellBridge { PastesThroughPortal = isKde, Available = isKde };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        var coord = CreatePasteResultCoordinator(rig);

        var translation = coord.HandleQuickTranslateAsync(TriggerFrom(isKde ? 42 : null));
        Assert.True(await WaitUntilAsync(() => transport.Calls.Contains("Start")), "the dialog was not opened");
        await rig.Host.Clipboard!.SetTextAsync("untouched");
        coord.CloseAll();
        var idle = coord.WhenIdleAsync();

        Assert.True(await WaitUntilAsync(() => idle.IsCompleted && translation.IsCompleted), "still waiting for the dialog");
        Assert.Empty(transport.KeyEvents);
        Assert.Contains("Close", transport.Calls);
        Assert.Equal("untouched", await rig.Host.Clipboard!.TryGetTextAsync());
    }

    [AvaloniaFact]
    public async Task Kde_FailedPasteFromTheClosedPopup_SaysThatTheTextWasCopied()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true, FocusResult = false };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetRemoteDesktopPortalAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);

            Assert.False(await vm.InsertAsync!(IntPtr.Zero, "translation"));

            Assert.True(await WaitUntilAsync(
                () => bridge.PlaceCalls.Any(call => call.Title == QuickStatusToastWindow.WindowTitle)), "no toast");
            Assert.Equal("translation", await rig.Host.Clipboard!.TryGetTextAsync());
            Assert.Empty(transport.KeyEvents);
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaTheory]
    [InlineData(42ul, FakeSecret, true, "")]
    [InlineData(null, FakeSecret, true, "")] // unknown window: Ctrl+V goes to whatever has the focus
    [InlineData(42ul, "translation", true, "translation")]
    [InlineData(42ul, FakeSecret, false, FakeSecret)] // not pasted, so the user still needs it
    public async Task Kde_PastedSecret_LeavesTheClipboard(ulong? windowId, string text, bool pasted, string expected)
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true, FocusResult = pasted };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetRemoteDesktopPortalAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(windowId));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);

            Assert.Equal(pasted, await vm.InsertAsync!(IntPtr.Zero, text));
            Assert.Equal(text, await rig.Host.Clipboard!.TryGetTextAsync()); // the target app may still be reading it

            await Task.Delay(1500, TestContext.Current.CancellationToken);
            Assert.Equal(expected, await rig.Host.Clipboard!.TryGetTextAsync() ?? "");
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    /// <summary>A compositor with data-control, as KWin and wlroots have it.</summary>
    static LinuxWaylandTests.FakeWaylandTransport CreateDataControlTransport()
    {
        var wayland = new LinuxWaylandTests.FakeWaylandTransport();
        wayland.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
        wayland.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);
        return wayland;
    }

    /// <summary>Clipboard owners set through data-control, oldest first; 0 means that the clipboard was emptied.</summary>
    static List<uint> SelectionSourceIds(LinuxWaylandTests.FakeWaylandTransport wayland) => wayland.SentMessages
        .Where(m => m.Header.ObjectId == wayland.ObservedDeviceId &&
                    m.Header.Opcode == WaylandDataControlClient.DeviceSetSelectionOpcode)
        .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
        .ToList();

    [AvaloniaTheory]
    [InlineData(42ul)]
    [InlineData(null)] // for example a popup opened from the tray
    public async Task Kde_SecretPastedFromTheActivePopup_LeavesTheClipboard(ulong? windowId)
    {
        using var wayland = CreateDataControlTransport();
        // Otherwise the client looks for the socket of a real compositor, which CI does not have.
        await wayland.ConnectAsync("wayland-0", TestContext.Current.CancellationToken);
        using var portal = CreateKdePortal(new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport());
        var bridge = new FakeShellBridge { PastesThroughPortal = true, FocusResult = true };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal, wayland: wayland);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetRemoteDesktopPortalAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            Assert.True(await WaitUntilAsync(() => wayland.ObservedDeviceId != 0), "data-control is not connected");
            await coord.HandleQuickTranslateAsync(TriggerFrom(windowId));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);

            // Stands for the popup: the service sees other Hakata windows only through the desktop lifetime.
            rig.Host.Activate();
            Pump(2);
            Assert.True(rig.Host.IsActive);

            Assert.True(await vm.InsertAsync!(IntPtr.Zero, FakeSecret));
            Assert.NotEqual(0u, SelectionSourceIds(wayland).LastOrDefault());

            await Task.Delay(1500, TestContext.Current.CancellationToken);
            Assert.Equal(0u, SelectionSourceIds(wayland).Last());
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Kde_CloseAll_StopsAPasteFromThePopup(bool pinned, bool waitsForPermission)
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true };
        if (waitsForPermission)
            transport.OpenDialog = new TaskCompletionSource();
        else
            bridge.FocusAnswer = new TaskCompletionSource();
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetRemoteDesktopPortalAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            vm.IsPinned = pinned;

            var paste = vm.InsertAsync!(IntPtr.Zero, "translation");
            Assert.True(await WaitUntilAsync(() => waitsForPermission
                ? transport.Calls.Contains("Start")
                : bridge.FocusCalls.Count > 0), "the paste does not wait");
            if (pinned)
                Assert.True(coord.QuickPopup!.IsVisible, "KWin would show it again in another place");
            coord.CloseAll();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithTimeout(paste, "cancelled paste"));
            Assert.Empty(transport.KeyEvents);
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    /// <param name="isExtensionBack">False = right after the screen was unlocked: GNOME turns extensions off while it is
    /// locked. Then Ctrl+V goes to the focused window, and that must not be the popup.</param>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gnome_PasteFromAPinnedPopup_HidesItOnlyWhenNeeded(bool isExtensionBack)
    {
        var bridge = new FakeShellBridge
        {
            PasteTextResult = isExtensionBack ? ShellPasteResult.Pasted : ShellPasteResult.Unsupported,
        };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetShellExtensionAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42));
            var popup = coord.QuickPopup!;
            var vm = Assert.IsType<QuickTranslateViewModel>(popup.DataContext);
            vm.IsPinned = true;
            var wasHidden = false;
            popup.PropertyChanged += (_, e) => wasHidden |= e.Property == Visual.IsVisibleProperty && !popup.IsVisible;

            Assert.True(await vm.InsertAsync!(IntPtr.Zero, "translation"));

            Assert.Equal(!isExtensionBack, wasHidden); // GNOME shows a hidden popup again in another place
            Assert.Equal(isExtensionBack ? 0 : 1, bridge.PasteCalls);
            var paste = Assert.Single(bridge.PasteTextCalls);
            Assert.Equal((42ul, true), (paste.WindowId, paste.ActivateWindow));
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleClickOnPaste_InAPinnedPopup_PastesOnce()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: key => key == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        LinuxSession.SetRemoteDesktopPortalAvailable(true);
        var coord = CreateCoordinator(rig, QuickTranslateAction.ShowPopup);
        try
        {
            await coord.HandleQuickTranslateAsync(TriggerFrom(42));
            var vm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            vm.IsPinned = true;
            Assert.True(await WaitUntilAsync(() => vm.CanInsert), "nothing to paste");
            const int EventsPerPaste = 4; // Ctrl and V, down and up

            await vm.InsertCommand.ExecuteAsync(null);
            await Task.Delay(100, TestContext.Current.CancellationToken); // far below the limit: a busy machine takes longer
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Equal(EventsPerPaste, transport.KeyEvents.Count);
            Assert.Equal(Loc.T("Quick_ToastPasted"), vm.Status);

            await Task.Delay(500, TestContext.Current.CancellationToken);
            await vm.InsertCommand.ExecuteAsync(null); // on purpose
            Assert.Equal(2 * EventsPerPaste, transport.KeyEvents.Count);
        }
        finally
        {
            coord.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Kde_PasteIntoWindow_AsksForPermissionFirst_ThenActivatesTheWindow()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true };
        var stateWhenFocused = "";
        bridge.Focusing = () => stateWhenFocused = $"started: {transport.Calls.Contains("Start")}, keys: {transport.KeyEvents.Count}";
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);

        var result = await rig.Service.TryPasteIntoShellWindowAsync("new", 42, activateWindow: true, sensitive: false, TestContext.Current.CancellationToken);

        Assert.Equal(ShellPasteResult.Pasted, result);
        Assert.Equal((42ul, true), Assert.Single(bridge.FocusCalls));
        Assert.Equal("started: True, keys: 0", stateWhenFocused);
        Assert.Equal(4, transport.KeyEvents.Count);
        Assert.Equal("new", await rig.Host.Clipboard!.TryGetTextAsync());
    }

    [AvaloniaTheory]
    [InlineData(null, 0u)] // the KWin script did not answer, so the window is unknown
    [InlineData(42ul, 1u)] // the user refused the portal's permission dialog
    public async Task Kde_PasteResult_OnlyCopies_WhenItCannotPasteSafely(ulong? windowId, uint portalResponse)
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport { StartResponse = portalResponse };
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);

        var popupShown = await TranslateAndPasteOnKdeAsync(rig, windowId);

        Assert.False(popupShown);
        Assert.Empty(transport.KeyEvents);
        Assert.Contains("hello world", await rig.Host.Clipboard!.TryGetTextAsync());
    }

    [AvaloniaFact]
    public async Task Kde_PreparePaste_OpensThePortalSession_EvenThoughTheBridgeIsAvailable()
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        using var rig = CreateRig(doubleCopy: false, shellBridge: new FakeShellBridge { PastesThroughPortal = true }, remoteDesktop: portal);

        Assert.True(await rig.Service.PreparePasteViaShellAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Start", transport.Calls);
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, false)] // Hakata never pastes into itself
    public async Task Kde_SendPaste_GoesToTheFocusedWindow_ButNeverToHakata(bool hakataIsActive, bool expected)
    {
        var transport = new LinuxKdeAndRemoteDesktopTests.FakeRemoteDesktopTransport();
        using var portal = CreateKdePortal(transport);
        var bridge = new FakeShellBridge { PastesThroughPortal = true, Active = new ShellWindow(42, hakataIsActive) };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge, remoteDesktop: portal);

        Assert.Equal(expected, await rig.Service.TrySendPasteViaShellAsync(TestContext.Current.CancellationToken));

        Assert.Equal(expected ? 4 : 0, transport.KeyEvents.Count);
    }

    [AvaloniaFact]
    public async Task Toast_PlacementIsRetried_AndTheFocusGoesBackToTheUsersWindow()
    {
        var bridge = new FakeShellBridge { PastesThroughPortal = true, PlaceFailuresLeft = 2 };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge);

        rig.Service.PlaceToastViaShell("Hakata status", "Translating", userWindowId: 42, isToastClosed: () => false);

        Assert.True(await WaitUntilAsync(() => bridge.FocusCalls.Count > 0), "focus was not given back");
        Assert.Equal(3, bridge.PlaceCalls.Count);
        Assert.Equal((42ul, false), Assert.Single(bridge.FocusCalls));
    }

    [AvaloniaFact]
    public async Task Toast_PlacementStops_WhenTheToastIsClosed()
    {
        var bridge = new FakeShellBridge { PastesThroughPortal = true, PlaceFailuresLeft = 100 };
        using var rig = CreateRig(doubleCopy: false, shellBridge: bridge);

        rig.Service.PlaceToastViaShell("Hakata status", "Translating", userWindowId: 42, isToastClosed: () => bridge.PlaceCalls.Count >= 2);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Equal(2, bridge.PlaceCalls.Count);
        Assert.Empty(bridge.FocusCalls);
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
        public TimeSpan TranslationTime;
        public string? Answer;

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
            await Task.Delay(TranslationTime, ct);
            yield return Answer ?? $"[{from}->{to}] {text}";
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
