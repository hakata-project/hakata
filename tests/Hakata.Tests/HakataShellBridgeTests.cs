using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Services;
using Xunit;

namespace Hakata;

public sealed class HakataShellBridgeTests
{
    sealed class FakeTransport : IHakataShellTransport
    {
        public bool NameOwned = true;
        public bool Throw;
        public bool SetAboveResult = true;
        public int NameChecks;
        public Action? OnNameCheck;
        public int Disposed;
        public readonly List<(string Title, bool Above)> SetAboveCalls = [];
        public readonly List<(string Title, int X, int Y)> MoveCalls = [];

        public Task<bool> NameHasOwnerAsync(CancellationToken ct)
        {
            NameChecks++;
            OnNameCheck?.Invoke();
            if (Throw) throw new InvalidOperationException("bus");
            return Task.FromResult(NameOwned);
        }

        public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct)
        {
            SetAboveCalls.Add((title, above));
            return Task.FromResult(SetAboveResult);
        }

        public Task<(int X, int Y)> GetPointerPositionAsync(CancellationToken ct) => Task.FromResult((100, 200));

        public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct)
        {
            MoveCalls.Add((title, x, y));
            return Task.FromResult(true);
        }

        public bool PlaceResult = true;
        public readonly List<(string Title, int Dx, int Dy)> PlaceCalls = [];

        public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct)
        {
            PlaceCalls.Add((title, dx, dy));
            return Task.FromResult(PlaceResult);
        }

        public string SelectionText = "";
        public bool SelectionHangs;
        public uint Version = 2;
        public bool ThrowOnPaste;
        public readonly List<ShellPasteRequest> PasteTextCalls = [];

        public Task<uint> GetVersionAsync(CancellationToken ct) => Task.FromResult(Version);

        public Task<ShellWindow> GetActiveWindowAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ShellWindow(7, IsHakata: false));
        }

        public Task<bool> PasteTextAsync(ShellPasteRequest request, CancellationToken ct)
        {
            PasteTextCalls.Add(request);
            if (ThrowOnPaste) throw new TimeoutException();
            return Task.FromResult(PasteResult);
        }

        public bool PasteResult = true;
        public int PasteCalls;
        public int SubscribeCalls;
        public int Unsubscribed;
        public readonly List<string> SelectionRequests = [];
        public Action<string>? Handler;

        public Task<string> GetSelectionTextAsync(string selection, CancellationToken ct)
        {
            SelectionRequests.Add(selection);
            return SelectionHangs ? HangAsync(ct) : Task.FromResult(SelectionText);
        }

        static async Task<string> HangAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }

        public Task<bool> SendPasteAsync(CancellationToken ct)
        {
            PasteCalls++;
            return Task.FromResult(PasteResult);
        }

        public Task<IDisposable> SubscribeSelectionChangedAsync(Action<string> onChanged, CancellationToken ct)
        {
            SubscribeCalls++;
            Handler = onChanged;
            return Task.FromResult<IDisposable>(new Unsub(this));
        }

        sealed class Unsub(FakeTransport owner) : IDisposable
        {
            public void Dispose() => owner.Unsubscribed++;
        }

        public void Dispose() => Disposed++;
    }

    sealed class FakeBridge : IHakataShellBridge
    {
        public Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> SendPasteAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

        public IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null) =>
            new NoopDisposable();

        sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
        public readonly List<(string Title, bool Above)> Calls = [];
        public bool Result = true;

        public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default)
        {
            Calls.Add((title, above));
            return Task.FromResult(Result);
        }

        public Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default) =>
            Task.FromResult<(int X, int Y)?>(null);

        public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    static (HakataShellBridgeClient Client, FakeTransport Transport, int[] Created, DateTime[] Clock) Make(bool wayland)
    {
        var transport = new FakeTransport();
        var created = new int[1];
        var clock = new[] { new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var client = new HakataShellBridgeClient(
            () => { created[0]++; return transport; },
            () => wayland,
            () => clock[0]);
        return (client, transport, created, clock);
    }

    [Fact]
    public async Task NonWayland_NeverTouchesTransport()
    {
        var (client, transport, created, _) = Make(wayland: false);

        Assert.False(await client.SetAboveAsync("Quick Translate", true, ct: TestContext.Current.CancellationToken));
        Assert.Null(await client.GetPointerPositionAsync(TestContext.Current.CancellationToken));
        Assert.False(await client.MoveWindowAsync("Quick Translate", 1, 2, ct: TestContext.Current.CancellationToken));

        Assert.Equal(0, created[0]);
        Assert.Equal(0, transport.NameChecks);
        Assert.Empty(transport.SetAboveCalls);
    }

    [Fact]
    public async Task TargetedPaste_NeedsExtensionVersion3_AndNeverLooksUnsupportedAfterAnAttempt()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new ShellPasteRequest("x", 7, ActivateWindow: true, IsSensitive: true);
        var (old, oldTransport, _, _) = Make(wayland: true);
        Assert.Null(await old.GetActiveWindowAsync(ct));
        Assert.Equal(ShellPasteResult.Unsupported, await old.PasteTextAsync(request, ct));
        Assert.Empty(oldTransport.PasteTextCalls);
        Assert.True(await old.IsAvailableAsync(ct)); // everything version 2 offers keeps working

        var (client, transport, _, _) = Make(wayland: true);
        transport.Version = 3;
        Assert.Equal(new ShellWindow(7, IsHakata: false), await client.GetActiveWindowAsync(ct));
        Assert.Equal(ShellPasteResult.Pasted, await client.PasteTextAsync(request, ct));
        Assert.Equal(request, Assert.Single(transport.PasteTextCalls));

        // Reply lost: it may have been pasted, so callers must not try another way.
        transport.ThrowOnPaste = true;
        Assert.Equal(ShellPasteResult.NotPasted, await client.PasteTextAsync(request, ct));
    }

    [Fact]
    public async Task SlowClipboardOwner_DoesNotDisableTheExtension()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, transport, _, _) = Make(wayland: true);
        transport.SelectionHangs = true;
        Assert.Null(await client.GetSelectionTextAsync("clipboard", ct));

        Assert.True(await client.SendPasteAsync(ct));
        Assert.Equal(0, transport.Disposed);
    }

    [Fact]
    public async Task CancelledCall_DoesNotMarkExtensionUnavailable()
    {
        var (client, transport, _, _) = Make(wayland: true);
        transport.Version = 3;
        using var cts = new CancellationTokenSource();
        transport.OnNameCheck = cts.Cancel;
        Assert.Null(await client.GetActiveWindowAsync(cts.Token));
        transport.OnNameCheck = null;

        Assert.True(await client.IsAvailableAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.Disposed);
    }

    [Fact]
    public async Task PlaceNearPointer_GatedForwardedAndFailureIsFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        var (x11, x11Transport, x11Created, _) = Make(wayland: false);
        Assert.False(await x11.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.Equal(0, x11Created[0]);
        Assert.Empty(x11Transport.PlaceCalls);

        var (client, transport, _, _) = Make(wayland: true);
        Assert.True(await client.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.Equal([("Quick Translate", 12, 18)], transport.PlaceCalls);

        transport.PlaceResult = false; // ambiguous / timed out inside the extension: plain false, no back-off
        Assert.False(await client.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.True(await client.SetAboveAsync("Quick Translate", true, ct: ct));

        var (missing, missingTransport, _, _) = Make(wayland: true);
        missingTransport.NameOwned = false;
        Assert.False(await missing.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.Empty(missingTransport.PlaceCalls);
    }

    [Fact]
    public async Task ExtensionMissing_ReturnsFalse_AndCachesFailure()
    {
        var (client, transport, _, clock) = Make(wayland: true);
        transport.NameOwned = false;

        Assert.False(await client.SetAboveAsync("T", true, ct: TestContext.Current.CancellationToken));
        Assert.Null(await client.GetPointerPositionAsync(TestContext.Current.CancellationToken));
        Assert.False(await client.MoveWindowAsync("T", 1, 2, ct: TestContext.Current.CancellationToken));
        Assert.Equal(1, transport.NameChecks);
        Assert.Empty(transport.SetAboveCalls);

        // After the cache expires the bus is probed again and picks up a newly enabled extension.
        clock[0] += HakataShellBridgeClient.UnavailableCacheDuration + TimeSpan.FromSeconds(1);
        transport.NameOwned = true;
        Assert.True(await client.SetAboveAsync("T", true, ct: TestContext.Current.CancellationToken));
        Assert.Equal(2, transport.NameChecks);
        Assert.Single(transport.SetAboveCalls);
    }

    [Fact]
    public async Task BusError_IsSwallowed_AndBacksOff()
    {
        var (client, transport, _, _) = Make(wayland: true);
        transport.Throw = true;

        Assert.False(await client.SetAboveAsync("T", true, ct: TestContext.Current.CancellationToken));
        Assert.False(await client.SetAboveAsync("T", false, ct: TestContext.Current.CancellationToken));
        Assert.Equal(1, transport.NameChecks);
        Assert.Equal(1, transport.Disposed);
    }

    [Fact]
    public async Task ExtensionPresent_ForwardsCalls()
    {
        var (client, transport, _, _) = Make(wayland: true);

        Assert.True(await client.SetAboveAsync("Quick Translate", true, ct: TestContext.Current.CancellationToken));
        Assert.Equal((100, 200), await client.GetPointerPositionAsync(TestContext.Current.CancellationToken));
        Assert.True(await client.MoveWindowAsync("Quick Translate", 5, 6, ct: TestContext.Current.CancellationToken));

        Assert.Equal([("Quick Translate", true)], transport.SetAboveCalls);
        Assert.Equal([("Quick Translate", 5, 6)], transport.MoveCalls);
    }

    [Fact]
    public async Task Synchronizer_PinUnpinShowClose()
    {
        var bridge = new FakeBridge();
        var sync = new ShellPinSynchronizer(() => bridge, () => "Quick Translate", _ => Task.CompletedTask);

        await sync.OnPinChangedAsync(true);
        await sync.OnPinChangedAsync(false);
        await sync.OnShownAsync(false); // not pinned: nothing
        await sync.OnShownAsync(true);
        await sync.OnClosingAsync(false); // not pinned: nothing
        await sync.OnClosingAsync(true);

        Assert.Equal(
            [("Quick Translate", true), ("Quick Translate", false), ("Quick Translate", true), ("Quick Translate", false)],
            bridge.Calls);
    }

    [Fact]
    public async Task Synchronizer_RetriesWhenWindowNotYetMatched_ThenGivesUp()
    {
        var bridge = new FakeBridge { Result = false };
        var sync = new ShellPinSynchronizer(() => bridge, () => "T", _ => Task.CompletedTask);

        await sync.OnPinChangedAsync(true);
        Assert.Equal(3, bridge.Calls.Count);

        bridge.Calls.Clear();
        await sync.OnPinChangedAsync(false); // unpin never retries
        Assert.Single(bridge.Calls);
    }

    [Fact]
    public async Task Synchronizer_NonWaylandBridge_DoesNotReachTransport()
    {
        var (client, transport, created, _) = Make(wayland: false);
        var sync = new ShellPinSynchronizer(() => client, () => "T", _ => Task.CompletedTask);

        await sync.OnPinChangedAsync(true);
        await sync.OnShownAsync(true);
        await sync.OnClosingAsync(true);

        Assert.Equal(0, created[0]);
        Assert.Empty(transport.SetAboveCalls);
    }

    [Fact]
    public async Task SelectionAndPaste_ForwardedWhenPresent_NullFalseWhenAbsentOrNonWayland()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, transport, _, _) = Make(wayland: true);
        transport.SelectionText = "hello";
        Assert.Equal("hello", await client.GetSelectionTextAsync("primary", ct));
        Assert.True(await client.SendPasteAsync(ct));
        Assert.Equal(["primary"], transport.SelectionRequests);
        Assert.Equal(1, transport.PasteCalls);

        var (absent, absentTransport, _, _) = Make(wayland: true);
        absentTransport.NameOwned = false;
        Assert.Null(await absent.GetSelectionTextAsync("clipboard", ct));
        Assert.False(await absent.SendPasteAsync(ct));
        Assert.False(await absent.IsAvailableAsync(ct));
        Assert.Empty(absentTransport.SelectionRequests);
        Assert.Equal(0, absentTransport.PasteCalls);

        var (nonWayland, nwTransport, created, _) = Make(wayland: false);
        Assert.Null(await nonWayland.GetSelectionTextAsync("clipboard", ct));
        Assert.False(await nonWayland.SendPasteAsync(ct));
        Assert.Equal(0, created[0]);
        Assert.Empty(nwTransport.SelectionRequests);
    }

    [Fact]
    public async Task Monitor_SilentWhileAbsent_SubscribesWhenExtensionAppears_AndResubscribesAfterLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, transport, _, clock) = Make(wayland: true);
        var availability = new List<bool>();
        var seen = new List<string>();
        transport.NameOwned = false;
        using var monitor = new ShellSelectionMonitor(client, seen.Add, availability.Add, TimeSpan.FromHours(1));

        await monitor.TickAsync(ct);
        Assert.Equal(0, transport.SubscribeCalls);
        Assert.Equal([false], availability);

        // Extension enabled later: after the failure cache expires it is picked up lazily.
        clock[0] += HakataShellBridgeClient.UnavailableCacheDuration + TimeSpan.FromSeconds(1);
        transport.NameOwned = true;
        await monitor.TickAsync(ct);
        Assert.Equal(1, transport.SubscribeCalls);
        Assert.Equal([false, true], availability);
        transport.Handler!("clipboard");
        Assert.Equal(["clipboard"], seen);

        // Steady state: no duplicate subscription.
        await monitor.TickAsync(ct);
        Assert.Equal(1, transport.SubscribeCalls);

        // Extension disabled: subscription dropped, availability reported.
        transport.NameOwned = false;
        await monitor.TickAsync(ct);
        Assert.Equal(1, transport.Unsubscribed);
        Assert.Equal([false, true, false], availability);

        // Bus error path then recovery re-subscribes.
        clock[0] += HakataShellBridgeClient.UnavailableCacheDuration + TimeSpan.FromSeconds(1);
        transport.NameOwned = true;
        await monitor.TickAsync(ct);
        Assert.Equal(2, transport.SubscribeCalls);
        Assert.Equal([false, true, false, true], availability);
    }

    [Fact]
    public async Task Monitor_NonWayland_NeverTouchesBus_AndDisposeStopsDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, transport, created, _) = Make(wayland: false);
        var seen = new List<string>();
        var monitor = new ShellSelectionMonitor(client, seen.Add, null, TimeSpan.FromHours(1));
        await monitor.TickAsync(ct);
        Assert.Equal(0, created[0]);

        var (wl, wlTransport, _, _) = Make(wayland: true);
        var m2 = new ShellSelectionMonitor(wl, seen.Add, null, TimeSpan.FromHours(1));
        await m2.TickAsync(ct);
        m2.Dispose();
        Assert.Equal(1, wlTransport.Unsubscribed);
        wlTransport.Handler!("clipboard");
        Assert.Empty(seen);
        Assert.Equal(0, transport.SubscribeCalls);
    }
}
