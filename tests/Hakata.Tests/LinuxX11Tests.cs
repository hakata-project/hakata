using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>X11 backend logic with fakes only: no test in this class ever opens a real X connection.</summary>
public sealed class LinuxX11Tests : SelfTestBase
{
    internal sealed class FakeX11Backend : IX11Backend
    {
        public event Action? HotkeyPressed;
        public event Action<DateTimeOffset, DateTimeOffset?>? ClipboardChanged;

        public bool HasClipboardMonitoring { get; set; } = true;
        public bool CanSynthesizeInput { get; set; } = true;
        public bool MonitorClipboard { get; set; }

        public bool GrabResult = true;
        public volatile bool KeysHeld;
        public bool AreHotkeyKeysHeld() => KeysHeld;
        public GlobalHotkeyBinding? Grabbed;
        public int GrabCalls;
        public int UngrabCalls;
        public string? Primary;
        public string? Clipboard;
        public readonly List<bool> Reads = [];
        public X11WindowInfo Active = new(0x400001, 4242);
        public readonly Dictionary<nint, uint> WindowPids = new() { [0x400001] = 4242, [0x500002] = 777 };
        public readonly HashSet<nint> DeadWindows = [];
        public PixelPoint Pointer = new(120, 340);
        public int ActivateCalls;
        public int PasteCalls;
        public bool PasteResult = true;
        public bool Disposed;

        public bool TryGrabHotkey(GlobalHotkeyBinding binding)
        {
            GrabCalls++;
            if (!GrabResult)
                return false;
            Grabbed = binding;
            return true;
        }

        public void UngrabHotkey()
        {
            UngrabCalls++;
            Grabbed = null;
        }

        public Task<string?> ReadSelectionTextAsync(bool primary, CancellationToken ct = default)
        {
            Reads.Add(primary);
            return Task.FromResult(primary ? Primary : Clipboard);
        }

        public X11WindowInfo GetActiveWindow() => Active;
        public uint GetWindowPid(nint window) => WindowPids.GetValueOrDefault(window);
        public PixelPoint GetPointerPosition() => Pointer;
        public bool IsWindowAlive(nint window) => !DeadWindows.Contains(window);

        public bool ActivateWindow(nint window)
        {
            ActivateCalls++;
            Active = new X11WindowInfo(window, GetWindowPid(window));
            return true;
        }

        public bool SendPasteShortcut()
        {
            PasteCalls++;
            return PasteResult;
        }

        public void RaiseHotkey() => HotkeyPressed?.Invoke();
        public void RaiseClipboard(DateTimeOffset at, DateTimeOffset? copyKeyPressedAt = null) => ClipboardChanged?.Invoke(at, copyKeyPressedAt);
        public void Dispose() => Disposed = true;
    }

    sealed class Rig : IDisposable
    {
        public required GlobalHotkeyService Service;
        public required Window Host;
        public required FakeX11Backend? Backend;
        public FakeX11Backend ContextBackend = new();
        public required AppSettings Settings;
        public readonly List<QuickTranslateTrigger> Triggers = [];

        public void Dispose()
        {
            Service.Detach();
            Service.Dispose();
            Host.Close();
        }
    }

    static void UseX11Session() =>
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: k => k == "XDG_SESSION_TYPE" ? "x11" : k == "DISPLAY" ? ":0" : null);

    Rig CreateRig(
        FakeX11Backend? backend,
        bool doubleCopy = true,
        bool hotkeyEnabled = true,
        string hotkey = "Ctrl+Alt+T",
        bool attach = true,
        string contextHotkey = "")
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "X11 paths are Linux-only");
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            DoubleCopyEnabled = doubleCopy,
            GlobalHotkeyEnabled = hotkeyEnabled,
            GlobalHotkey = hotkey,
            ContextHotkey = contextHotkey,
        };
        var host = new Window { Width = 200, Height = 120, ShowActivated = false };
        host.Show();
        Pump(4);
        Assert.False(host.IsActive, "test host must not look like the active Hakata window");
        Rig? rig = null;
        var created = 0;
        var service = new GlobalHotkeyService(
            new SettingsService(settings),
            macOsPermissions: null,
            isNativeWaylandOverride: () => false,
            createWaylandDataControl: null,
            createPortalClient: null,
            desktopIntegration: null,
            shellBridge: null,
            createX11Backend: () => created++ == 0 ? backend : rig!.ContextBackend,
            isX11Override: () => true);
        rig = new Rig { Service = service, Host = host, Backend = backend, Settings = settings };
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

    // ---- pure mapping ----

    [Theory]
    [InlineData("Ctrl+Alt+T", 0x74u, (uint)(X11Native.ControlMask | X11Native.Mod1Mask))]
    [InlineData("Win+Shift+F5", 0xffc2u, (uint)(X11Native.Mod4Mask | X11Native.ShiftMask))]
    [InlineData("Ctrl+Space", 0x20u, (uint)X11Native.ControlMask)]
    [InlineData("Ctrl+PageUp", 0xff55u, (uint)X11Native.ControlMask)]
    [InlineData("Alt+Delete", 0xffffu, (uint)X11Native.Mod1Mask)]
    [InlineData("Ctrl+7", 0x37u, (uint)X11Native.ControlMask)]
    [InlineData("Ctrl+/", 0x2fu, (uint)X11Native.ControlMask)]
    public void X11KeyMap_TranslatesParsedBindingsToKeysymsAndMasks(string spec, uint expectedKeysym, uint expectedMask)
    {
        Assert.True(GlobalHotkeyParser.TryParse(spec, out var binding, out _));
        Assert.True(X11KeyMap.TryGetKeysym(binding!.VirtualKey, out var keysym));
        Assert.Equal(expectedKeysym, (uint)keysym);
        Assert.Equal(expectedMask, X11KeyMap.ToX11Modifiers(binding.Modifiers));
    }

    [Fact]
    public void X11KeyMap_UnknownVirtualKey_IsRejected()
    {
        Assert.False(X11KeyMap.TryGetKeysym(0xFF, out _));
        Assert.False(X11KeyMap.TryGetKeysym(0, out _));
    }

    [Fact]
    public void X11KeyMap_LockCombinations_CoverEveryLockStateOnce()
    {
        const int Mod5Mask = 1 << 7;
        var combos = X11KeyMap.LockCombinations(X11Native.Mod2Mask, Mod5Mask);
        Assert.Equal(8, combos.Length);
        Assert.Equal(8, new HashSet<uint>(combos).Count);
        Assert.Contains(0u, combos);
        Assert.Contains((uint)(X11Native.LockMask | X11Native.Mod2Mask | Mod5Mask), combos);

        // Missing/duplicate lock modifiers must not create duplicate grabs (a duplicate XGrabKey is harmless but wasteful).
        var noScroll = X11KeyMap.LockCombinations(X11Native.Mod2Mask, 0);
        Assert.Equal(4, noScroll.Length);
        var sameAsNum = X11KeyMap.LockCombinations(X11Native.Mod2Mask, X11Native.Mod2Mask);
        Assert.Equal(4, sameAsNum.Length);
    }

    // ---- capabilities ----

    // On the UI thread: session changes notify any settings view model an earlier UI test left alive.
    [AvaloniaFact]
    public void Capabilities_X11StartsUnavailable_AndSetterOnlyAppliesToX11()
    {
        try
        {
            UseX11Session();
            var before = LinuxSession.CurrentCapabilities;
            Assert.Equal(LinuxDisplayServer.X11, before.DisplayServer);
            Assert.False(before.GlobalShortcutsSupported);
            Assert.False(before.CanCaptureSelection);
            Assert.False(before.CanMonitorDoubleCopy);
            Assert.False(before.CanSynthesizeInput);

            var on = LinuxSession.SetX11InputCapabilities(true, true, true, true);
            Assert.True(on.GlobalShortcutsSupported && on.CanCaptureSelection && on.CanMonitorDoubleCopy && on.CanSynthesizeInput);
            Assert.False(on.IsNativeWayland);

            var partial = LinuxSession.SetX11InputCapabilities(true, true, false, false);
            Assert.True(partial.GlobalShortcutsSupported);
            Assert.False(partial.CanMonitorDoubleCopy);
            Assert.False(partial.CanSynthesizeInput);

            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k == "WAYLAND_DISPLAY" ? "wayland-0" : null);
            var wayland = LinuxSession.SetX11InputCapabilities(true, true, true, true);
            Assert.True(wayland.IsNativeWayland);
            Assert.False(wayland.GlobalShortcutsSupported);

            LinuxSession.RefreshFromEnvironment(isLinuxOverride: () => true, getEnv: _ => null);
            var headless = LinuxSession.SetX11InputCapabilities(true, true, true, true);
            Assert.Equal(LinuxDisplayServer.Headless, headless.DisplayServer);
            Assert.False(headless.GlobalShortcutsSupported);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void Attach_WithBackend_PublishesCapabilitiesGrabsHotkeyAndDetachRevokes()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            var caps = LinuxSession.CurrentCapabilities;
            Assert.True(caps.GlobalShortcutsSupported);
            Assert.True(caps.CanCaptureSelection);
            Assert.True(caps.CanMonitorDoubleCopy);
            Assert.True(caps.CanSynthesizeInput);
            Assert.Equal("Ctrl+Alt+T", backend.Grabbed?.Canonical);
            Assert.True(backend.MonitorClipboard);
            Assert.Null(rig.Service.RegistrationError);

            rig.Service.Detach();
            Assert.True(backend.Disposed);
            Assert.Null(backend.Grabbed);
            var after = LinuxSession.CurrentCapabilities;
            Assert.False(after.GlobalShortcutsSupported);
            Assert.False(after.CanSynthesizeInput);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void Attach_WithoutBackend_DegradesSilently()
    {
        try
        {
            UseX11Session();
            using var rig = CreateRig(backend: null);

            var caps = LinuxSession.CurrentCapabilities;
            Assert.False(caps.GlobalShortcutsSupported);
            Assert.False(caps.CanCaptureSelection);
            Assert.False(caps.CanMonitorDoubleCopy);
            Assert.False(caps.CanSynthesizeInput);
            Assert.Null(rig.Service.RegistrationError);
            Assert.False(rig.Service.IsX11BackendActive);

            rig.Service.ApplySettings(); // must be a no-op, not a throw
            rig.Service.SuspendHotkey();
            rig.Service.ResumeHotkey();
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void Attach_PartialBackend_ReportsOnlyWhatIsAvailable()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { HasClipboardMonitoring = false, CanSynthesizeInput = false };
            using var rig = CreateRig(backend);
            var caps = LinuxSession.CurrentCapabilities;
            Assert.True(caps.GlobalShortcutsSupported);
            Assert.False(caps.CanMonitorDoubleCopy);
            Assert.False(caps.CanSynthesizeInput);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    // ---- hotkey registration ----

    [AvaloniaFact]
    public async Task ContextHotkey_CapturesAsContext_AndItsConflictLeavesTheMainOne()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend, contextHotkey: "Ctrl+Alt+K");
            var context = rig.ContextBackend;
            Assert.Equal(("Ctrl+Alt+T", "Ctrl+Alt+K"), (backend.Grabbed?.Canonical, context.Grabbed?.Canonical));

            context.Primary = "a whole chat";
            context.RaiseHotkey();
            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count == 1));
            Assert.Equal(("a whole chat", true), (rig.Triggers[0].Text, rig.Triggers[0].AsContext));

            backend.Primary = "a phrase";
            backend.RaiseHotkey();
            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count == 2));
            Assert.Equal(("a phrase", false), (rig.Triggers[1].Text, rig.Triggers[1].AsContext));

            context.GrabResult = false;
            rig.Service.ApplySettings();
            Assert.Equal(Loc.T("Services_Hotkey_ContextRegisterFailed", "Ctrl+Alt+K"), rig.Service.RegistrationError);
            Assert.Equal("Ctrl+Alt+T", backend.Grabbed?.Canonical);

            context.GrabResult = true;
            rig.Settings.GlobalHotkeyEnabled = false;
            rig.Service.ApplySettings();
            Assert.True(context.Disposed);

            rig.ContextBackend = new FakeX11Backend();
            rig.Settings.GlobalHotkeyEnabled = true;
            rig.Service.ApplySettings();
            Assert.Equal("Ctrl+Alt+K", rig.ContextBackend.Grabbed?.Canonical);

            rig.Settings.ContextHotkey = "";
            rig.Service.ApplySettings();
            Assert.Null(rig.Service.RegistrationError);
            Assert.True(rig.ContextBackend.Disposed);

            rig.Service.Detach();
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void Hotkey_GrabConflict_ReportsRegisterFailedError_AndSettingChangeRegrabs()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { GrabResult = false };
            using var rig = CreateRig(backend);

            Assert.Equal(Loc.T("Services_Hotkey_RegisterFailed", "Ctrl+Alt+T"), rig.Service.RegistrationError);
            Assert.Null(backend.Grabbed);

            backend.GrabResult = true;
            rig.Settings.GlobalHotkey = "Ctrl+Shift+Y";
            rig.Service.ApplySettings();
            Assert.Null(rig.Service.RegistrationError);
            Assert.Equal("Ctrl+Shift+Y", backend.Grabbed?.Canonical);

            rig.Settings.GlobalHotkeyEnabled = false;
            rig.Service.ApplySettings();
            Assert.Null(backend.Grabbed);
            Assert.Null(rig.Service.RegistrationError);

            rig.Settings.GlobalHotkeyEnabled = true;
            rig.Settings.GlobalHotkey = "NotAKey";
            rig.Service.ApplySettings();
            Assert.Null(backend.Grabbed);
            Assert.False(string.IsNullOrEmpty(rig.Service.RegistrationError));
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void Hotkey_SuspendReleasesGrab_ResumeRestoresIt()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            Assert.NotNull(backend.Grabbed);

            rig.Service.SuspendHotkey();
            Assert.Null(backend.Grabbed);

            rig.Service.ResumeHotkey();
            Assert.Equal("Ctrl+Alt+T", backend.Grabbed?.Canonical);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void DoubleCopySettingOff_StopsClipboardMonitoring()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend, doubleCopy: false);
            Assert.False(backend.MonitorClipboard);

            rig.Settings.DoubleCopyEnabled = true;
            rig.Service.ApplySettings();
            Assert.True(backend.MonitorClipboard);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    // ---- hotkey capture ----

    [AvaloniaFact]
    public async Task HotkeyPress_CapturesPrimarySelection_AndTargetsActiveWindow()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { Primary = "  highlighted text \n" };
            using var rig = CreateRig(backend);

            backend.RaiseHotkey();

            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "hotkey did not produce a trigger");
            var trigger = Assert.Single(rig.Triggers);
            Assert.Equal("highlighted text", trigger.Text);
            Assert.False(trigger.FromDoubleCopy);
            Assert.Equal(new IntPtr(0x400001), trigger.TargetWindow);
            Assert.Equal(4242u, trigger.TargetPid);
            Assert.Equal(new PixelPoint(120, 340), trigger.CursorPosition);
            Assert.Equal([true], backend.Reads); // PRIMARY only; the clipboard is never touched
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task HotkeyPress_EmptyPrimary_FallsBackToEmptyCapture()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { Primary = null };
            using var rig = CreateRig(backend);

            backend.RaiseHotkey();

            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0));
            Assert.Equal("", Assert.Single(rig.Triggers).Text);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task HotkeyPress_OwnWindowFocused_DoesNotReadSelectionOrTargetItself()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { Primary = "should not be read" };
            backend.Active = new X11WindowInfo(0x600003, (uint)Environment.ProcessId);
            using var rig = CreateRig(backend);

            backend.RaiseHotkey();

            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0));
            var trigger = Assert.Single(rig.Triggers);
            Assert.Equal("", trigger.Text);
            Assert.Equal(IntPtr.Zero, trigger.TargetWindow);
            Assert.Empty(backend.Reads);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task HotkeyPress_WhileDisabledOrSuspended_IsIgnored()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { Primary = "x" };
            using var rig = CreateRig(backend);

            rig.Service.SuspendHotkey();
            backend.RaiseHotkey();
            rig.Settings.GlobalHotkeyEnabled = false;
            rig.Service.ResumeHotkey();
            backend.RaiseHotkey();

            await Task.Delay(150, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    // ---- double Ctrl+C ----

    async Task CopyTwiceAsync(FakeX11Backend backend, string text, int gapMs = 150, bool pressAgain = true)
    {
        backend.Clipboard = text;
        var firstPress = DateTimeOffset.UtcNow;
        backend.RaiseClipboard(DateTimeOffset.UtcNow, firstPress);
        await Task.Delay(gapMs, TestContext.Current.CancellationToken);
        backend.RaiseClipboard(DateTimeOffset.UtcNow, pressAgain ? DateTimeOffset.UtcNow : firstPress);
    }

    [AvaloniaFact]
    public async Task DoubleCopy_AppWritesTheSameTextTwice_NeedsANewPress()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            await CopyTwiceAsync(backend, "hello", pressAgain: false);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);

            backend.RaiseClipboard(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "the real second press was not detected");
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_SameTextTwice_OpensQuickTranslateForTheCopyingWindow()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            await CopyTwiceAsync(backend, "  hello world ");

            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0), "double copy was not detected");
            var trigger = Assert.Single(rig.Triggers);
            Assert.Equal("hello world", trigger.Text);
            Assert.True(trigger.FromDoubleCopy);
            Assert.Equal(new IntPtr(0x400001), trigger.TargetWindow);
            Assert.Equal(4242u, trigger.TargetPid);
            Assert.All(backend.Reads, primary => Assert.False(primary)); // only CLIPBOARD feeds the detector
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_SingleCopyOrDifferentTexts_DoNotTrigger()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            backend.Clipboard = "a";
            backend.RaiseClipboard(DateTimeOffset.UtcNow);
            await Task.Delay(150, TestContext.Current.CancellationToken);
            backend.Clipboard = "b";
            backend.RaiseClipboard(DateTimeOffset.UtcNow);

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_OwnClipboardWrite_IsSuppressed()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            rig.Service.SuppressClipboardMonitoring();
            await CopyTwiceAsync(backend, "own translation");

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_SettingOff_NeverReadsClipboard()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend, doubleCopy: false);

            await CopyTwiceAsync(backend, "hello");

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
            Assert.Empty(backend.Reads);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_SecretLikeText_IsIgnored()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            rig.Settings.SecretProtectionLevel = SecretProtectionLevel.Strict;

            await CopyTwiceAsync(backend, "AKIAIOSFODNN7EXAMPLE");

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_OversizedText_IsIgnored()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            await CopyTwiceAsync(backend, new string('x', WaylandDataControlClient.MaxClipboardReadBytes / 4 + 1));

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_CopyFromHakataItself_IsIgnored()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            backend.Active = new X11WindowInfo(0x600003, (uint)Environment.ProcessId);
            using var rig = CreateRig(backend);

            await CopyTwiceAsync(backend, "copied inside hakata");

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
            Assert.Empty(backend.Reads);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task DoubleCopy_AfterDetach_NothingHappens()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            rig.Service.Detach();

            await CopyTwiceAsync(backend, "late");
            backend.RaiseHotkey();

            await Task.Delay(300, TestContext.Current.CancellationToken);
            Pump(2);
            Assert.Empty(rig.Triggers);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    // ---- paste ----

    [AvaloniaFact]
    public async Task Paste_ToActiveTargetWindow_WritesClipboardAndSendsCtrlV()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            var ct = TestContext.Current.CancellationToken;

            var ok = await rig.Service.PasteToWindowAsync(new IntPtr(0x400001), "translated", rig.Host.Clipboard,
                expectedPid: 4242, ct: ct);

            Assert.True(ok);
            Assert.Equal(1, backend.PasteCalls);
            Assert.Equal(0, backend.ActivateCalls); // already focused
            Assert.Equal("translated", await rig.Host.Clipboard!.TryGetTextAsync());
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_ToBackgroundWindow_ActivatesItFirst()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            var ok = await rig.Service.PasteToWindowAsync(new IntPtr(0x500002), "text", rig.Host.Clipboard,
                expectedPid: 777, ct: TestContext.Current.CancellationToken);

            Assert.True(ok);
            Assert.True(backend.ActivateCalls >= 1);
            Assert.Equal(new nint(0x500002), backend.Active.Id);
            Assert.Equal(1, backend.PasteCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_RejectsDeadWrongPidAndMovedOnWindows_WithoutTouchingTheClipboard()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            var ct = TestContext.Current.CancellationToken;
            await rig.Host.Clipboard!.SetTextAsync("untouched");

            backend.DeadWindows.Add(0x500002);
            Assert.False(await rig.Service.PasteToWindowAsync(new IntPtr(0x500002), "x", rig.Host.Clipboard, expectedPid: 777, ct: ct));

            // Window id was recycled by a different process.
            Assert.False(await rig.Service.PasteToWindowAsync(new IntPtr(0x400001), "x", rig.Host.Clipboard, expectedPid: 999, ct: ct));

            // Background PasteResult mode: the user already switched to another window.
            Assert.False(await rig.Service.PasteToWindowAsync(new IntPtr(0x500002 + 0), "x", rig.Host.Clipboard,
                expectedPid: 777, requireForeground: true, ct: ct));

            Assert.Equal(0, backend.PasteCalls);
            Assert.Equal(0, backend.ActivateCalls);
            Assert.Equal("untouched", await rig.Host.Clipboard!.TryGetTextAsync());
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_RequireForeground_SendsOnlyWhenTargetIsStillActive()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);

            var ok = await rig.Service.PasteToWindowAsync(new IntPtr(0x400001), "text", rig.Host.Clipboard,
                expectedPid: 4242, requireForeground: true, ct: TestContext.Current.CancellationToken);

            Assert.True(ok);
            Assert.Equal(1, backend.PasteCalls);
            Assert.Equal(0, backend.ActivateCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_FailedKeySynthesis_ReportsFailure()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { PasteResult = false };
            using var rig = CreateRig(backend);

            Assert.False(await rig.Service.PasteToWindowAsync(new IntPtr(0x400001), "text", rig.Host.Clipboard,
                expectedPid: 4242, ct: TestContext.Current.CancellationToken));
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_WithoutTarget_OnlyWritesClipboard_AndShellPasteUsesXTest()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            var ct = TestContext.Current.CancellationToken;

            Assert.True(await rig.Service.PreparePasteViaShellAsync(ct));
            Assert.True(await rig.Service.PasteToWindowAsync(IntPtr.Zero, "no target", rig.Host.Clipboard, ct: ct));
            Assert.Equal(0, backend.PasteCalls);
            Assert.Equal("no target", await rig.Host.Clipboard!.TryGetTextAsync());

            Assert.True(await rig.Service.TrySendPasteViaShellAsync(ct));
            Assert.Equal(1, backend.PasteCalls);

            backend.PasteResult = false;
            Assert.False(await rig.Service.TrySendPasteViaShellAsync(ct));
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_WithoutXTest_IsUnavailable()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { CanSynthesizeInput = false };
            using var rig = CreateRig(backend);
            var ct = TestContext.Current.CancellationToken;

            Assert.False(await rig.Service.PreparePasteViaShellAsync(ct));
            Assert.False(await rig.Service.TrySendPasteViaShellAsync(ct));
            Assert.Equal(0, backend.PasteCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_WaitsUntilHeldKeysAreReleased()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { KeysHeld = true };
            using var rig = CreateRig(backend);
            var ct = TestContext.Current.CancellationToken;

            var toWindow = rig.Service.PasteToWindowAsync(new IntPtr(0x400001), "text", rig.Host.Clipboard, expectedPid: 4242, ct: ct);
            var toFocused = rig.Service.TrySendPasteViaShellAsync(ct);
            await Task.Delay(200, ct);
            Pump(1);
            Assert.Equal(0, backend.PasteCalls); // would arrive as Ctrl+Alt+V

            backend.KeysHeld = false;
            Assert.True(await toWindow);
            Assert.True(await toFocused);
            Assert.Equal(2, backend.PasteCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_KeysNeverReleased_GivesUpWithoutTyping()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { KeysHeld = true };
            using var rig = CreateRig(backend);

            Assert.False(await rig.Service.TrySendPasteViaShellAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, backend.PasteCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task Paste_FocusReturnedToHakata_DoesNotPasteIntoItself()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend();
            using var rig = CreateRig(backend);
            backend.Active = new X11WindowInfo(0x700001, (uint)Environment.ProcessId);

            Assert.False(await rig.Service.TrySendPasteViaShellAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, backend.PasteCalls);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public async Task CommandLineTrigger_CapturesSelectionWindowAndPointer_LikeTheHotkey()
    {
        try
        {
            UseX11Session();
            var backend = new FakeX11Backend { Primary = " selected " };
            using var rig = CreateRig(backend, hotkeyEnabled: false);

            SingleInstanceBridge.RequestQuickTranslate("token");

            Assert.True(await WaitUntilAsync(() => rig.Triggers.Count > 0));
            var trigger = Assert.Single(rig.Triggers);
            Assert.Equal("selected", trigger.Text);
            Assert.Equal(new IntPtr(0x400001), trigger.TargetWindow);
            Assert.Equal(4242u, trigger.TargetPid);
            Assert.Equal(backend.GetPointerPosition(), trigger.CursorPosition);
            Assert.Equal(backend.GetPointerPosition(), rig.Service.GetX11PointerPosition()); // what the tray popup uses
            Assert.NotEqual(default, trigger.CursorPosition);
            Assert.Equal("token", trigger.ActivationToken);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [Theory]
    [InlineData(false, "x11", false)]
    [InlineData(true, "x11", false)] // WAYLAND_DISPLAY merely inherited: still a real X server
    [InlineData(true, "wayland", true)]
    [InlineData(true, null, true)]
    public void XWayland_IsOnlyAssumedOutsideExplicitX11Sessions(bool hasWaylandSocket, string? sessionType, bool expected) =>
        Assert.Equal(expected, GlobalHotkeyService.IsXWayland(hasWaylandSocket, sessionType));

    // ---- UI gating ----

    sealed class NoopProvider : StubTranslationProvider
    {
    }

    [AvaloniaFact]
    public void QuickTranslate_PasteButton_VisibleButDisabledUntilTranslationExists_OnX11()
    {
        try
        {
            UseX11Session();
            LinuxSession.SetX11InputCapabilities(true, true, true, true);
            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new NoopProvider(), settingsService.Settings, history);
            using var vm = new QuickTranslateViewModel(settingsService, coordinator, history);

            Assert.True(vm.ShowPasteButton);
            Assert.False(vm.CanInsert);

            vm.OutputText = "translated";
            Assert.True(vm.ShowPasteButton);
            Assert.True(vm.CanInsert);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    [AvaloniaFact]
    public void QuickTranslate_PasteButton_HiddenOnX11WithoutXTestAndWithoutTarget()
    {
        try
        {
            UseX11Session();
            LinuxSession.SetX11InputCapabilities(true, true, true, false);
            var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new NoopProvider(), settingsService.Settings, history);
            using var vm = new QuickTranslateViewModel(settingsService, coordinator, history);

            Assert.False(vm.ShowPasteButton);

            vm.TargetWindow = new IntPtr(0x400001);
            Assert.True(vm.ShowPasteButton);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }

    // ---- settings notice ----

    [Fact]
    public void SettingsNotice_X11_ShownOnlyWhenSomethingIsUnavailable_AndNoLongerClaimsWaylandIsRequired()
    {
        var unavailable = LinuxSession.CreateCapabilities(
            isLinuxOverride: () => true,
            getEnv: k => k == "XDG_SESSION_TYPE" ? "x11" : k == "DISPLAY" ? ":0" : null);
        Assert.True(SettingsViewModel.ComputeShowPlatformHotkeyNotice(unavailable));
        var text = SettingsViewModel.ResolvePlatformHotkeyNoticeText(unavailable);
        Assert.Contains("X11", text, StringComparison.Ordinal);
        Assert.DoesNotContain("require a native Wayland", text, StringComparison.Ordinal);

        var available = unavailable with
        {
            GlobalShortcutsSupported = true,
            CanCaptureSelection = true,
            CanMonitorDoubleCopy = true,
            CanSynthesizeInput = true,
        };
        Assert.False(SettingsViewModel.ComputeShowPlatformHotkeyNotice(available));
        Assert.Equal("", SettingsViewModel.ResolvePlatformHotkeyNoticeText(available));

        var headless = LinuxSession.CreateCapabilities(isLinuxOverride: () => true, getEnv: _ => null);
        Assert.Equal(LinuxDisplayServer.Headless, headless.DisplayServer);
        Assert.True(SettingsViewModel.ComputeShowPlatformHotkeyNotice(headless));
    }

    [AvaloniaFact]
    public void DualHotkeyFailure_JoinsBothErrors_AndFailedOrInvalidContextDetachesX11ContextBackend()
    {
        try
        {
            UseX11Session();
            var mainBackend = new FakeX11Backend { GrabResult = false };
            using var rig = CreateRig(mainBackend, hotkey: "Ctrl+Alt+T", contextHotkey: "Ctrl+Alt+J", attach: false);
            rig.ContextBackend.GrabResult = false;
            rig.Service.Attach(rig.Host);

            // Both main and context failed to grab -> RegistrationError must include both messages, not hide contextError.
            Assert.NotNull(rig.Service.RegistrationError);
            Assert.Contains("Ctrl+Alt+T", rig.Service.RegistrationError);
            Assert.Contains("Ctrl+Alt+J", rig.Service.RegistrationError);
            // Failed context grab must detach/dispose the second X11 display connection instead of leaking its polling thread.
            Assert.True(rig.ContextBackend.Disposed);

            // Valid grab keeps context backend alive; switching to an invalid ContextHotkey detaches/disposes it cleanly.
            var main2 = new FakeX11Backend { GrabResult = true };
            using var rig2 = CreateRig(main2, hotkey: "Ctrl+Alt+T", contextHotkey: "Ctrl+Alt+J");
            Assert.False(rig2.ContextBackend.Disposed);
            rig2.Settings.ContextHotkey = "NotAValidShortcut";
            rig2.Service.ApplySettings();
            Assert.True(rig2.ContextBackend.Disposed);
            Assert.False(string.IsNullOrWhiteSpace(rig2.Service.RegistrationError));
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }
}
