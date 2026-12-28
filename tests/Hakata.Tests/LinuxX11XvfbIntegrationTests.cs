using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>
/// Opt-in integration run of the real <see cref="X11Backend"/> against a throw-away Xvfb server. Never runs in a normal
/// test run and refuses to run unless the opt-in variable names exactly the DISPLAY of the process, so it cannot touch a live
/// desktop session by accident:
/// <code>
/// Xvfb :97 -screen 0 800x600x24 &amp;
/// DISPLAY=:97 WAYLAND_DISPLAY= HAKATA_X11_XVFB_TEST=:97 dotnet test tests/Hakata.Tests --filter LinuxX11XvfbIntegrationTests
/// </code>
/// </summary>
public sealed class LinuxX11XvfbIntegrationTests
{
    static void RequireXvfb()
    {
        var optIn = Environment.GetEnvironmentVariable("HAKATA_X11_XVFB_TEST");
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        Assert.SkipUnless(
            OperatingSystem.IsLinux() && !string.IsNullOrEmpty(optIn) && optIn == display,
            "Set DISPLAY to a throw-away Xvfb display and HAKATA_X11_XVFB_TEST to the same value to run this test.");
    }

    static GlobalHotkeyBinding Binding(string spec)
    {
        Assert.True(GlobalHotkeyParser.TryParse(spec, out var binding, out _));
        return binding!;
    }

    /// <summary>
    /// Serves <paramref name="text"/> from a foreground xclip and returns once <paramref name="reader"/> can read it.
    /// <c>-quiet</c> keeps xclip in the foreground until it loses the selection, so its exit must not be awaited here; a
    /// backgrounded xclip would instead outlive the test while holding the inherited stdout open. The caller kills it.
    /// </summary>
    static async Task SetSelectionWithXclipAsync(
        List<Process> owners, X11Backend reader, bool primary, string text, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("xclip", $"-quiet -selection {(primary ? "primary" : "clipboard")} -i")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false,
        };
        var process = Process.Start(psi)!;
        owners.Add(process);
        await process.StandardInput.WriteAsync(text.AsMemory(), ct);
        process.StandardInput.Close();

        var waited = Stopwatch.StartNew();
        while (await reader.ReadSelectionTextAsync(primary, ct) != text)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5), "xclip did not take over the selection within 5 seconds");
            await Task.Delay(20, ct);
        }
    }

    static async Task SetLayoutAsync(string layout, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("setxkbmap", ["-layout", layout]) { UseShellExecute = false })!;
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
    }

    static void StopAll(List<Process> owners)
    {
        foreach (var process in owners)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { /* already exited after losing the selection */ }
            process.Dispose();
        }
    }

    static void SetKey(IntPtr display, nuint keysym, bool down)
    {
        _ = X11Native.XTestFakeKeyEvent(display, X11Native.XKeysymToKeycode(display, keysym), down ? 1 : 0, X11Native.CurrentTime);
        _ = X11Native.XSync(display, 0);
    }

    [Fact]
    public async Task HeldKeys_FireTheHotkeyOnce_AndCountAsOneCopy()
    {
        RequireXvfb();
        var ct = TestContext.Current.CancellationToken;
        var owners = new List<Process>();
        using var a = X11Backend.TryCreate();
        Assert.NotNull(a);
        var keys = X11Native.XOpenDisplay(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, keys);
        try
        {
            var presses = 0;
            a.HotkeyPressed += () => Interlocked.Increment(ref presses);
            Assert.True(a.TryGrabHotkey(Binding("Ctrl+Alt+T")));
            for (var round = 1; round <= 2; round++) // the second round proves the release re-arms it
            {
                SetKey(keys, X11Native.XK_Control_L, true);
                SetKey(keys, 0xffe9 /* Alt_L */, true);
                SetKey(keys, 't', true);
                await Task.Delay(100, ct);
                Assert.NotEqual(X11Native.CurrentTime, a.PrimaryRequestTime); // ICCCM: the press that triggers the read
                if (round == 2)
                    _ = await a.ReadSelectionTextAsync(primary: true, ct);
                await Task.Delay(1100, ct); // past the auto-repeat delay
                if (round == 2)
                    Assert.Equal(X11Native.CurrentTime, a.PrimaryRequestTime); // repeats must not bring an old time back
                Assert.True(a.AreHotkeyKeysHeld());
                SetKey(keys, 't', false);
                SetKey(keys, 0xffe9, false);
                SetKey(keys, X11Native.XK_Control_L, false);
                await Task.Delay(100, ct);
                Assert.False(a.AreHotkeyKeysHeld());
                Assert.Equal(round, presses);
                Assert.Equal(X11Native.CurrentTime, a.PrimaryRequestTime); // round 1 never read: nothing stale may remain
            }

            var copies = 0;
            a.ClipboardChanged += (_, _) => Interlocked.Increment(ref copies);
            a.MonitorClipboard = true;
            for (var round = 1; round <= 2; round++)
            {
                SetKey(keys, X11Native.XK_c, true);
                for (var repeat = 0; repeat < 3; repeat++)
                {
                    await SetSelectionWithXclipAsync(owners, a, primary: false, $"{round}/{repeat}", ct);
                    await Task.Delay(250, ct);
                }
                SetKey(keys, X11Native.XK_c, false);
                await Task.Delay(60, ct);
                Assert.Equal(round, copies);
            }
        }
        finally
        {
            foreach (var keysym in new nuint[] { 't', X11Native.XK_c, 0xffe9, X11Native.XK_Control_L })
                SetKey(keys, keysym, false);
            _ = X11Native.XCloseDisplay(keys);
            StopAll(owners);
        }
    }

    /// <summary>The Quick Translate hotkey and the context one live in two backends side by side.</summary>
    [Fact]
    public async Task TwoBackends_EachGetOnlyTheirOwnHotkey_AndReadTheSelection()
    {
        RequireXvfb();
        var ct = TestContext.Current.CancellationToken;
        var owners = new List<Process>();
        using var main = X11Backend.TryCreate();
        using var context = X11Backend.TryCreate();
        Assert.True(main is not null && context is not null);
        var keys = X11Native.XOpenDisplay(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, keys);
        try
        {
            var (mainPresses, contextPresses) = (0, 0);
            main.HotkeyPressed += () => Interlocked.Increment(ref mainPresses);
            context.HotkeyPressed += () => Interlocked.Increment(ref contextPresses);
            Assert.True(main.TryGrabHotkey(Binding("Ctrl+Alt+T")));
            Assert.True(context.TryGrabHotkey(Binding("Ctrl+Alt+K")));
            await SetSelectionWithXclipAsync(owners, main, primary: true, "a whole chat", ct);

            async Task PressAsync(nuint keysym)
            {
                SetKey(keys, X11Native.XK_Control_L, true);
                SetKey(keys, 0xffe9 /* Alt_L */, true);
                SetKey(keys, keysym, true);
                SetKey(keys, keysym, false);
                await Task.Delay(100, ct);
                SetKey(keys, 0xffe9, false);
                SetKey(keys, X11Native.XK_Control_L, false);
                await Task.Delay(100, ct);
            }

            await PressAsync('k');
            Assert.Equal((0, 1), (mainPresses, contextPresses));
            Assert.Equal("a whole chat", await context.ReadSelectionTextAsync(primary: true, ct));
            await PressAsync('t');
            Assert.Equal((1, 1), (mainPresses, contextPresses));
            Assert.Equal("a whole chat", await main.ReadSelectionTextAsync(primary: true, ct));
        }
        finally
        {
            foreach (var keysym in new nuint[] { 't', 'k', 0xffe9, X11Native.XK_Control_L })
                SetKey(keys, keysym, false);
            _ = X11Native.XCloseDisplay(keys);
            StopAll(owners);
        }
    }

    [Fact]
    public async Task ClipboardChange_TellsWhetherCWasPressedAgain()
    {
        RequireXvfb();
        var ct = TestContext.Current.CancellationToken;
        var owners = new List<Process>();
        using var a = X11Backend.TryCreate();
        Assert.NotNull(a);
        var keys = X11Native.XOpenDisplay(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, keys);
        try
        {
            var changes = new ConcurrentQueue<(DateTimeOffset At, DateTimeOffset? PressedAt)>();
            a.ClipboardChanged += (at, pressedAt) => changes.Enqueue((at, pressedAt));
            a.MonitorClipboard = true;

            async Task<(DateTimeOffset At, DateTimeOffset? PressedAt)> CopyAsync(string text, nuint? pressed = null)
            {
                if (pressed is { } keysym)
                {
                    SetKey(keys, keysym, true);
                    await Task.Delay(50, ct);
                    SetKey(keys, keysym, false); // before the copy: a slow app must not hide the press
                }
                await SetSelectionWithXclipAsync(owners, a, primary: false, text, ct);
                await Task.Delay(50, ct);
                Assert.True(changes.TryDequeue(out var change));
                Assert.Empty(changes);
                return change;
            }

            var first = await CopyAsync("1", X11Native.XK_c);
            var writtenByTheApp = await CopyAsync("2");
            var pressedAgain = await CopyAsync("3", X11Native.XK_c);
            Assert.True(first.PressedAt <= first.At);
            Assert.Equal(first.PressedAt, writtenByTheApp.PressedAt);
            Assert.True(pressedAgain.PressedAt > writtenByTheApp.At);
            var withInsert = await CopyAsync("3+", X11Native.XK_Insert);
            Assert.True(withInsert.PressedAt > pressedAgain.At);

            await SetLayoutAsync("us,us(dvorak)", ct);
            await Task.Delay(300, ct);
            first = await CopyAsync("4");
            pressedAgain = await CopyAsync("5", 'i'); // C of the second layout is where the first one has I
            Assert.True(pressedAgain.PressedAt > first.At);
        }
        finally
        {
            await SetLayoutAsync("us", ct);
            SetKey(keys, X11Native.XK_c, false);
            SetKey(keys, 'i', false);
            SetKey(keys, X11Native.XK_Insert, false);
            _ = X11Native.XCloseDisplay(keys);
            StopAll(owners);
        }
    }

    [Fact]
    public async Task RealBackend_GrabsHotkeys_WatchesClipboard_ReadsSelections_AndSurvivesBadWindows()
    {
        RequireXvfb();
        var owners = new List<Process>();
        try { await RunAsync(owners, TestContext.Current.CancellationToken); }
        finally { StopAll(owners); }
    }

    static async Task RunAsync(List<Process> owners, CancellationToken ct)
    {
        using var a = X11Backend.TryCreate();
        Assert.NotNull(a);
        Assert.True(a.CanSynthesizeInput);
        Assert.True(a.HasClipboardMonitoring);

        // --- hotkey: grab, conflict detection, delivery through XTest, release ---
        Assert.True(a.TryGrabHotkey(Binding("Ctrl+V")));
        using (var b = X11Backend.TryCreate())
        {
            Assert.NotNull(b);
            Assert.False(b.TryGrabHotkey(Binding("Ctrl+V")), "second grab of the same combination must report BadAccess as failure");
            Assert.True(b.TryGrabHotkey(Binding("Ctrl+Alt+T")), "backend must stay usable after a rejected grab");
        }

        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.HotkeyPressed += () => pressed.TrySetResult();
        using (var injector = X11Backend.TryCreate())
        {
            Assert.NotNull(injector);
            Assert.True(injector.SendPasteShortcut());
        }
        await pressed.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // --- clipboard owner changes + CLIPBOARD / PRIMARY reads ---
        Assert.Null(await a.ReadSelectionTextAsync(primary: false, ct)); // nobody owns it yet
        var changed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.ClipboardChanged += (at, _) => changed.TrySetResult(at);
        a.MonitorClipboard = true;

        const string text = "Hello Xvfb — ünïcödé 日本語";
        await SetSelectionWithXclipAsync(owners, a, primary: false, text, ct);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(text, await a.ReadSelectionTextAsync(primary: false, ct));

        await SetSelectionWithXclipAsync(owners, a, primary: true, "primary only", ct);
        Assert.Equal("primary only", await a.ReadSelectionTextAsync(primary: true, ct));
        Assert.Equal(text, await a.ReadSelectionTextAsync(primary: false, ct));

        // Monitoring off: a new owner must not raise the event any more.
        a.MonitorClipboard = false;
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.ClipboardChanged += (_, _) => late.TrySetResult();
        await SetSelectionWithXclipAsync(owners, a, primary: false, "after off", ct);
        await Task.Delay(300, ct);
        Assert.False(late.Task.IsCompleted);

        // --- windows: bogus ids are errors the backend absorbs, never a process exit ---
        const nint bogus = 0x7ffffff;
        Assert.False(a.IsWindowAlive(bogus));
        Assert.Equal(0u, a.GetWindowPid(bogus));
        _ = a.ActivateWindow(bogus); // no window manager on bare Xvfb; only crash-safety matters
        Assert.Equal(0, a.GetActiveWindow().Id); // bare Xvfb has no EWMH window manager
        var pointer = a.GetPointerPosition();
        Assert.InRange(pointer.X, 0, 800);
        Assert.InRange(pointer.Y, 0, 600);
        Assert.True(a.TryGrabHotkey(Binding("Ctrl+Shift+Y")));

        // --- layout change: the grab follows the key symbol to its new keycode ---
        await SetLayoutAsync("de", ct); // QWERTZ: Y and Z trade keycodes
        try
        {
            await Task.Delay(300, ct);
            using var other = X11Backend.TryCreate(); // reads the new layout on connect
            Assert.NotNull(other);
            Assert.False(other.TryGrabHotkey(Binding("Ctrl+Shift+Y")), "the grab must have moved to the new Y keycode");
            Assert.True(other.TryGrabHotkey(Binding("Ctrl+Shift+Z")), "the old Y keycode must have been released");
        }
        finally { await SetLayoutAsync("us", ct); }
        await Task.Delay(300, ct);

        // --- dispose releases the grabs ---
        a.Dispose();
        using var c = X11Backend.TryCreate();
        Assert.NotNull(c);
        Assert.True(c.TryGrabHotkey(Binding("Ctrl+Shift+Y")));
    }
}
