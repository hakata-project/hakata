using System;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>
/// Optional client for the Hakata GNOME Shell extension (<c>integrations/gnome-shell-extension</c>).
/// Every member is a silent no-op (false / null) when the extension is not available.
/// </summary>
internal interface IHakataShellBridge
{
    /// <summary>Pins (<c>make_above</c>) or unpins the Hakata window with this exact title. False if not done.</summary>
    Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default);

    /// <summary>Global pointer position in logical pixels, or null if unavailable.</summary>
    Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default);

    /// <summary>Moves the Hakata window with this exact title. False if not done.</summary>
    Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default);

    /// <summary>
    /// Waits (inside the extension) until the Hakata window with this exact title has been mapped, then moves it to
    /// pointer + (dx, dy), clamped to the work area. False when unavailable, ambiguous or timed out (stay where Mutter put it).
    /// </summary>
    Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default);

    /// <summary>Text of the "clipboard" or "primary" selection, or null if the extension is unavailable.</summary>
    Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default);

    /// <summary>Synthesizes Ctrl+V in the focused window. False if not done (absent, rate limited, failed).</summary>
    Task<bool> SendPasteAsync(CancellationToken ct = default);

    /// <summary>
    /// The window the user is working in. Null when the desktop integration cannot tell
    /// (no extension, extension older than version 3, KWin script not found).
    /// </summary>
    Task<ShellWindow?> GetActiveWindowAsync(CancellationToken ct = default) =>
        Task.FromResult<ShellWindow?>(null);

    /// <summary>Puts the text on the clipboard and presses Ctrl+V in exactly the requested window.</summary>
    Task<ShellPasteResult> PasteTextAsync(ShellPasteRequest request, CancellationToken ct = default) =>
        Task.FromResult(ShellPasteResult.Unsupported);

    /// <summary>
    /// True when the integration manages windows but cannot press keys itself (KWin): Ctrl+V then has to go through
    /// the RemoteDesktop portal, after <see cref="FocusWindowAsync"/> has confirmed the window that receives it.
    /// </summary>
    bool PastesThroughPortal => false;

    /// <summary>Gives the focus back to a window. True when that window has it afterwards.</summary>
    /// <param name="activateWindow">Bring the window back even if the user has moved on; otherwise the focus is only
    /// taken from Hakata's own status toast.</param>
    Task<bool> FocusWindowAsync(ulong windowId, bool activateWindow, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Shows a status text above the user's fullscreen window, where the status toast is hidden (KWin).
    /// False when it was not needed or not possible.
    /// </summary>
    Task<bool> ShowOverFullScreenAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>True when the extension currently owns its bus name (re-probed lazily after a failure).</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>
    /// Starts watching the extension's <c>SelectionChanged</c> signal (argument: "clipboard" | "primary").
    /// Re-subscribes when the extension appears, vanishes or the bus connection is lost; silent while absent.
    /// <paramref name="onAvailabilityChanged"/> reports the extension appearing/disappearing. Dispose to stop.
    /// Callbacks run on arbitrary threads.
    /// </summary>
    IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null);
}

/// <summary>Raw D-Bus transport for <see cref="HakataShellBridgeClient"/>. Throws on any failure.</summary>
internal interface IHakataShellTransport : IDisposable
{
    Task<bool> NameHasOwnerAsync(CancellationToken ct);
    Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct);
    Task<(int X, int Y)> GetPointerPositionAsync(CancellationToken ct);
    Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct);
    Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct);
    Task<string> GetSelectionTextAsync(string selection, CancellationToken ct);
    Task<bool> SendPasteAsync(CancellationToken ct);

    Task<uint> GetVersionAsync(CancellationToken ct);
    Task<ShellWindow> GetActiveWindowAsync(CancellationToken ct);
    Task<bool> PasteTextAsync(ShellPasteRequest request, CancellationToken ct);

    /// <summary>Subscribes to SelectionChanged; disposing the result removes the match.</summary>
    Task<IDisposable> SubscribeSelectionChangedAsync(Action<string> onChanged, CancellationToken ct);
}

internal static class HakataShellBridge
{
    static IHakataShellBridge? instance;

    /// <summary>Process-wide bridge. Selects KWin scripting on KDE Plasma Wayland, otherwise the GNOME Shell extension client. Tests may replace it.</summary>
    internal static IHakataShellBridge Default
    {
        get => instance ??= CreateDefault();
        set => instance = value;
    }

    static IHakataShellBridge CreateDefault() =>
        KWinScriptBridge.IsKdeDesktop()
            ? new KWinScriptBridge(
                static () => new LiveKWinScriptingTransport(),
                static () => LinuxSession.IsNativeWayland,
                popupRule: new KWinPopupRule())
            : new HakataShellBridgeClient(static () => new LiveHakataShellTransport(), static () => LinuxSession.IsNativeWayland);
}

/// <summary>
/// Gating + caching layer. Only active on native Wayland; when the bus name is absent or a call fails
/// the bridge is considered unavailable for <see cref="UnavailableCacheDuration"/> and all calls return false/null
/// without touching the bus.
/// </summary>
internal sealed class HakataShellBridgeClient(
    Func<IHakataShellTransport> transportFactory,
    Func<bool> isNativeWayland,
    Func<DateTime>? utcNow = null) : IHakataShellBridge
{
    internal static readonly TimeSpan UnavailableCacheDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    // The extension waits up to 1.5 s for the window to be mapped before answering.
    internal static readonly TimeSpan PlaceCallTimeout = TimeSpan.FromSeconds(3);

    // First extension version with GetActiveWindow and PasteText.
    const uint TargetedPasteVersion = 3;

    readonly Func<DateTime> now = utcNow ?? (static () => DateTime.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);
    IHakataShellTransport? transport;
    uint? extensionVersion;
    DateTime unavailableUntil = DateTime.MinValue;
    int transportGeneration;

    public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default) =>
        CallAsync((t, c) => t.SetAboveAsync(title, above, c), false, ct);

    public async Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default) =>
        await CallAsync(async (t, c) => ((int X, int Y)?)await t.GetPointerPositionAsync(c).ConfigureAwait(false), null, ct)
            .ConfigureAwait(false);

    public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default) =>
        CallAsync((t, c) => t.MoveWindowAsync(title, x, y, c), false, ct);

    public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default) =>
        CallAsync((t, c) => t.PlaceNearPointerAsync(title, dx, dy, c), false, ct, PlaceCallTimeout);

    public async Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default) =>
        await CallAsync(async (t, c) => (string?)await t.GetSelectionTextAsync(selection, c).ConfigureAwait(false), null, ct)
            .ConfigureAwait(false);

    public Task<bool> SendPasteAsync(CancellationToken ct = default) =>
        CallAsync((t, c) => t.SendPasteAsync(c), false, ct);

    public Task<ShellWindow?> GetActiveWindowAsync(CancellationToken ct = default) =>
        CallAsync(GetActiveWindowCoreAsync, null, ct);

    async Task<ShellWindow?> GetActiveWindowCoreAsync(IHakataShellTransport shell, CancellationToken ct)
    {
        if (!await SupportsTargetedPasteAsync(shell, ct).ConfigureAwait(false))
            return null;

        return await shell.GetActiveWindowAsync(ct).ConfigureAwait(false);
    }

    public Task<ShellPasteResult> PasteTextAsync(ShellPasteRequest request, CancellationToken ct = default) =>
        CallAsync((t, c) => PasteTextCoreAsync(t, request, c), ShellPasteResult.Unsupported, ct, PlaceCallTimeout);

    async Task<ShellPasteResult> PasteTextCoreAsync(
        IHakataShellTransport shell,
        ShellPasteRequest request,
        CancellationToken ct)
    {
        if (!await SupportsTargetedPasteAsync(shell, ct).ConfigureAwait(false))
            return ShellPasteResult.Unsupported;

        try
        {
            var pasted = await shell.PasteTextAsync(request, ct).ConfigureAwait(false);
            return pasted ? ShellPasteResult.Pasted : ShellPasteResult.NotPasted;
        }
        catch (Exception)
        {
            // The reply may have been lost after the paste. "Unsupported" would make the caller paste a second time.
            return ShellPasteResult.NotPasted;
        }
    }

    async Task<bool> SupportsTargetedPasteAsync(IHakataShellTransport shell, CancellationToken ct)
    {
        extensionVersion ??= await shell.GetVersionAsync(ct).ConfigureAwait(false);
        return extensionVersion >= TargetedPasteVersion;
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        CallAsync(static (_, _) => Task.FromResult(true), false, ct);

    public IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null) =>
        new ShellSelectionMonitor(this, onChanged, onAvailabilityChanged).Start();

    /// <summary>Subscribes through the gated transport; returns the subscription and the transport generation it belongs to.</summary>
    internal async Task<(IDisposable? Subscription, int Generation)> SubscribeAsync(Action<string> onChanged, CancellationToken ct) =>
        await CallAsync(
            async (t, c) => ((IDisposable?)await t.SubscribeSelectionChangedAsync(onChanged, c).ConfigureAwait(false),
                Volatile.Read(ref transportGeneration)),
            ((IDisposable?)null, -1), ct).ConfigureAwait(false);

    internal int TransportGeneration => Volatile.Read(ref transportGeneration);

    async Task<T> CallAsync<T>(Func<IHakataShellTransport, CancellationToken, Task<T>> call, T fallback, CancellationToken ct,
        TimeSpan? callTimeout = null)
    {
        bool wayland;
        try { wayland = isNativeWayland(); }
        catch (Exception) { return fallback; }
        if (!wayland || now() < unavailableUntil)
            return fallback;

        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return fallback;
        }

        try
        {
            if (now() < unavailableUntil)
                return fallback;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(callTimeout ?? CallTimeout);
            var extensionFound = false;
            try
            {
                transport ??= transportFactory();
                if (!await transport.NameHasOwnerAsync(timeout.Token).ConfigureAwait(false))
                {
                    MarkUnavailable();
                    return fallback;
                }
                extensionFound = true;
                return await call(transport, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (extensionFound || ct.IsCancellationRequested)
            {
                // The caller gave up, or one answer was slow (e.g. the app that owns the clipboard is busy).
                // Neither means that the extension is gone.
                return fallback;
            }
            catch (Exception)
            {
                // Extension missing/disabled mid-call, bus gone, timeout: stay silent and back off.
                MarkUnavailable();
                return fallback;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    void MarkUnavailable()
    {
        unavailableUntil = now() + UnavailableCacheDuration;
        Interlocked.Increment(ref transportGeneration);
        extensionVersion = null;
        var old = transport;
        transport = null;
        try { old?.Dispose(); }
        catch (Exception) { /* best effort */ }
    }
}

/// <summary>
/// Keeps a <c>SelectionChanged</c> subscription alive across extension enable/disable and bus reconnects.
/// Polls cheaply (NameHasOwner) because a dead subscription is otherwise undetectable.
/// </summary>
internal sealed class ShellSelectionMonitor(
    HakataShellBridgeClient client,
    Action<string> onChanged,
    Action<bool>? onAvailabilityChanged,
    TimeSpan? interval = null) : IDisposable
{
    readonly CancellationTokenSource cts = new();
    readonly TimeSpan pollInterval = interval ?? TimeSpan.FromSeconds(5);
    IDisposable? subscription;
    int subscribedGeneration = -1;
    bool? lastAvailable;
    int disposed;

    public ShellSelectionMonitor Start()
    {
        _ = Task.Run(LoopAsync);
        return this;
    }

    async Task LoopAsync()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await TickAsync(cts.Token).ConfigureAwait(false);
                await Task.Delay(pollInterval, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Optional integration: never surface.
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        var available = await client.IsAvailableAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref disposed) != 0)
            return;

        if (subscription is not null && (!available || subscribedGeneration != client.TransportGeneration))
            DropSubscription();

        if (available && subscription is null)
        {
            var (sub, gen) = await client.SubscribeAsync(Forward, ct).ConfigureAwait(false);
            if (sub is not null)
            {
                if (Volatile.Read(ref disposed) != 0)
                    sub.Dispose();
                else
                {
                    subscription = sub;
                    subscribedGeneration = gen;
                }
            }
            else
            {
                available = false; // probe passed but subscribing failed: treat as absent until the next tick
            }
        }

        if (lastAvailable != available)
        {
            lastAvailable = available;
            try { onAvailabilityChanged?.Invoke(available); }
            catch (Exception) { /* callback must not break the loop */ }
        }
    }

    void Forward(string selection)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;
        try { onChanged(selection); }
        catch (Exception) { /* never let a callback fault the D-Bus reader */ }
    }

    void DropSubscription()
    {
        var sub = subscription;
        subscription = null;
        subscribedGeneration = -1;
        try { sub?.Dispose(); }
        catch (Exception) { /* connection may already be gone */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try { cts.Cancel(); }
        catch (Exception) { }
        DropSubscription();
        if (lastAvailable == true)
        {
            lastAvailable = false;
            try { onAvailabilityChanged?.Invoke(false); }
            catch (Exception) { }
        }
    }
}

sealed class LiveHakataShellTransport : IHakataShellTransport
{
    const string BusName = "io.github.regularentropy.Hakata.Shell";
    const string ObjectPath = "/io/github/regularentropy/Hakata/Shell";
    const string Interface = "io.github.regularentropy.Hakata.Shell";

    DBusConnection? connection;

    async Task<DBusConnection> ConnectAsync(CancellationToken ct)
    {
        if (connection is { } existing)
            return existing;
        var address = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(address))
            throw new InvalidOperationException("No session bus.");
        var conn = new DBusConnection(address);
        try
        {
            await conn.ConnectAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
        connection = conn;
        return conn;
    }

    public async Task<bool> NameHasOwnerAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "NameHasOwner",
                signature: "s",
                flags: MessageFlags.None);
            writer.WriteString(BusName);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "SetAbove", "sb", MessageFlags.None);
            writer.WriteString(title);
            writer.WriteBool(above);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<(int X, int Y)> GetPointerPositionAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "GetPointerPosition", null, MessageFlags.None);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var x = reader.ReadInt32();
            var y = reader.ReadInt32();
            return (x, y);
        }, null).WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "MoveWindow", "sii", MessageFlags.None);
            writer.WriteString(title);
            writer.WriteInt32(x);
            writer.WriteInt32(y);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "PlaceNearPointer", "sii", MessageFlags.None);
            writer.WriteString(title);
            writer.WriteInt32(dx);
            writer.WriteInt32(dy);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> GetSelectionTextAsync(string selection, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "GetSelectionText", "s", MessageFlags.None);
            writer.WriteString(selection);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadString(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> SendPasteAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "SendPaste", null, MessageFlags.None);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<uint> GetVersionAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
            writer.WriteString(Interface);
            writer.WriteString("Version");
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadVariantValue().GetUInt32(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ShellWindow> GetActiveWindowAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "GetActiveWindow", null, MessageFlags.None);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var id = reader.ReadUInt64();
            var isHakata = reader.ReadBool();
            var hasAppId = m.SignatureAsString == "tbs"; // since version 4 of the extension
            return new ShellWindow(id, isHakata, hasAppId ? reader.ReadString() : "");
        }, null).WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> PasteTextAsync(ShellPasteRequest request, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, ObjectPath, Interface, "PasteText", "stbb", MessageFlags.None);
            writer.WriteString(request.Text);
            writer.WriteUInt64(request.WindowId);
            writer.WriteBool(request.ActivateWindow);
            writer.WriteBool(request.IsSensitive);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IDisposable> SubscribeSelectionChangedAsync(Action<string> onChanged, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = BusName,
            Path = ObjectPath,
            Interface = Interface,
            Member = "SelectionChanged",
        };
        return await conn.AddMatchAsync(
            rule,
            static (Message msg, object? _) => (msg.GetBodyReader().ReadString(), true),
            notification =>
            {
                try
                {
                    if (notification.HasValue)
                        onChanged(notification.Value.Item1);
                }
                catch (Exception)
                {
                    // Tmds.DBus.Protocol disconnects if an observer callback throws.
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        connection?.Dispose();
        connection = null;
    }
}

/// <summary>Moves a Hakata window that was just shown next to the pointer.</summary>
internal static class ShellPlacement
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(1500);
    static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// The bridge answers false while the compositor does not know the window yet (not mapped, title not set),
    /// so this retries briefly.
    /// </summary>
    internal static async Task PlaceNearPointerAsync(
        IHakataShellBridge bridge,
        Func<string> getTitle,
        Func<bool> isClosed,
        CancellationToken ct = default)
    {
        if (!await bridge.IsAvailableAsync(ct))
            return;

        var deadline = DateTime.UtcNow + Deadline;
        while (!isClosed())
        {
            if (await bridge.PlaceNearPointerAsync(getTitle(), 12, 18, ct))
                return;
            if (DateTime.UtcNow >= deadline)
                return;
            await Task.Delay(RetryDelay, ct);
        }
    }
}

/// <summary>Keeps the Quick Translate window above others through the Shell bridge while pinned.</summary>
internal sealed class ShellPinSynchronizer(
    Func<IHakataShellBridge> getBridge,
    Func<string> getTitle,
    Func<TimeSpan, Task>? delay = null)
{
    static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);
    const int Attempts = 3;

    readonly Func<TimeSpan, Task> wait = delay ?? (static t => Task.Delay(t));
    int generation;

    /// <summary>Pin toggled by the user.</summary>
    public Task OnPinChangedAsync(bool pinned) => ApplyAsync(pinned, retryWhileUnmatched: pinned);

    /// <summary>Window (re)shown: re-apply only while pinned.</summary>
    public Task OnShownAsync(bool pinned) => pinned ? ApplyAsync(true, retryWhileUnmatched: true) : Task.CompletedTask;

    /// <summary>Window closing: drop the above state if it was pinned.</summary>
    public Task OnClosingAsync(bool pinned) => pinned ? ApplyAsync(false, retryWhileUnmatched: false) : Task.CompletedTask;

    async Task ApplyAsync(bool above, bool retryWhileUnmatched)
    {
        var gen = Interlocked.Increment(ref generation);
        try
        {
            var bridge = getBridge();
            for (var i = 0; i < Attempts; i++)
            {
                if (gen != Volatile.Read(ref generation))
                    return; // superseded by a newer pin/unpin
                if (await bridge.SetAboveAsync(getTitle(), above) || !retryWhileUnmatched)
                    return;
                // Right after Show() the compositor may not know the window yet; unavailable bridge returns
                // false too but is cached, so retries are cheap.
                await wait(RetryDelay);
            }
        }
        catch (Exception)
        {
            // Optional integration: never surface.
        }
    }
}
