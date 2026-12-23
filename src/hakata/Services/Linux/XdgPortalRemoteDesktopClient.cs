using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>Raw D-Bus transport for <see cref="XdgPortalRemoteDesktopClient"/>. Throws on any failure.</summary>
internal interface IRemoteDesktopPortalTransport : IDisposable
{
    Task<bool> ProbeAvailabilityAsync(CancellationToken ct);
    Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct);
    Task<uint> SelectKeyboardDeviceAsync(ObjectPath sessionHandle, string handleToken, string? restoreToken, CancellationToken ct);
    Task<(uint Response, string? RestoreToken)> StartSessionAsync(ObjectPath sessionHandle, string parentWindow, string handleToken, CancellationToken ct);
    Task NotifyKeyboardKeysymAsync(ObjectPath sessionHandle, int keysym, uint state, CancellationToken ct);
    Task NotifyKeyboardKeycodeAsync(ObjectPath sessionHandle, int keycode, uint state, CancellationToken ct);
    Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct);
}

/// <summary>Persists the single-use <c>restore_token</c> returned by <c>org.freedesktop.portal.RemoteDesktop</c>.</summary>
internal interface IRemoteDesktopTokenStore
{
    string? Read();
    void Write(string token);
    void Clear();
}

internal sealed class FileRemoteDesktopTokenStore : IRemoteDesktopTokenStore
{
    const long MaxTokenBytes = 4096;
    readonly string path;

    public FileRemoteDesktopTokenStore(string? filePath = null)
    {
        path = filePath ?? Path.Combine(AppSettings.Dir, "remote-desktop.token");
    }

    public string? Read()
    {
        try
        {
            if (!File.Exists(path) || StoreFile.IsSymlink(path))
                return null;
            var token = StoreFile.ReadAllTextCapped(path, MaxTokenBytes).Trim();
            return string.IsNullOrEmpty(token) ? null : token;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Write(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return;
        try
        {
            StoreFile.EnsurePrivateDir(Path.GetDirectoryName(path)!);
            StoreFile.WriteAtomicRestrictedText(path, token.Trim());
        }
        catch (Exception ex)
        {
            // Best-effort token persistence; next launch will prompt once again.
            Log.Warn("saving the desktop permission to paste failed", ex);
        }
    }

    public void Clear()
    {
        try
        {
            StoreFile.DeleteQuietly(path);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// Lazy client for <c>org.freedesktop.portal.RemoteDesktop</c> (keyboard <c>Ctrl+V</c> synthesis on Wayland).
/// Never opens a permission dialog on startup: a persistent session (<c>persist_mode = 2</c>) is created only
/// when the caller explicitly invokes <see cref="SendPasteAsync"/>.
/// </summary>
internal sealed class XdgPortalRemoteDesktopClient(
    Func<IRemoteDesktopPortalTransport> transportFactory,
    Func<bool> isNativeWayland,
    IRemoteDesktopTokenStore? tokenStore = null,
    Func<DateTime>? utcNow = null,
    bool sendVAsKeycode = false) : IDisposable
{
    public const int KeysymControlL = 0xffe3;
    public const int KeysymLowerV = 0x0076;
    public const int KeycodeV = 47; // KEY_V in linux/input-event-codes.h
    public const uint KeyStateReleased = 0;
    public const uint KeyStatePressed = 1;

    internal static readonly TimeSpan UnavailableCacheDuration = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan CancelledCooldown = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan PasteMinInterval = TimeSpan.FromMilliseconds(250);

    readonly IRemoteDesktopTokenStore store = tokenStore ?? new FileRemoteDesktopTokenStore();
    readonly Func<DateTime> now = utcNow ?? (static () => DateTime.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);

    IRemoteDesktopPortalTransport? transport;
    ObjectPath? sessionHandle;
    DateTime blockedUntil = DateTime.MinValue;
    DateTime lastPasteUtc = DateTime.MinValue;
    int tokenCounter;
    bool disposed;

    static XdgPortalRemoteDesktopClient? defaultInstance;

    internal static XdgPortalRemoteDesktopClient Default
    {
        get => defaultInstance ??= new XdgPortalRemoteDesktopClient(
            static () => new DbusRemoteDesktopPortalTransport(),
            static () => LinuxSession.IsNativeWayland,
            sendVAsKeycode: KWinScriptBridge.IsKdeDesktop());
        set => defaultInstance = value;
    }

    /// <summary>True when the RemoteDesktop portal exists. Never opens a permission dialog.</summary>
    public async Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested)
            return false;

        bool wayland;
        try { wayland = isNativeWayland(); }
        catch (Exception) { return false; }
        if (!wayland)
            return false;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }

        try
        {
            if (disposed)
                return false;
            transport ??= transportFactory();
            return await transport.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Creates (or reuses) the persistent keyboard session. The first call may show the portal's one-time permission
    /// dialog, so callers should invoke it while the user is still looking at Hakata, before the actual paste.
    /// </summary>
    public async Task<bool> EnsureSessionAsync(string parentWindow = "", CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested)
            return false;

        bool wayland;
        try { wayland = isNativeWayland(); }
        catch (Exception) { return false; }
        if (!wayland || now() < blockedUntil)
            return false;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }

        try
        {
            if (disposed || now() < blockedUntil)
                return false;
            transport ??= transportFactory();
            return sessionHandle is not null ||
                   await EnsureSessionLockedAsync(parentWindow, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("the RemoteDesktop portal failed", ex);
            blockedUntil = now() + UnavailableCacheDuration;
            await CloseSessionLockedAsync(CancellationToken.None).ConfigureAwait(false);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> SendPasteAsync(string parentWindow = "", CancellationToken ct = default)
    {
        if (disposed || ct.IsCancellationRequested)
            return false;

        bool wayland;
        try { wayland = isNativeWayland(); }
        catch (Exception) { return false; }
        if (!wayland || now() < blockedUntil)
            return false;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }

        try
        {
            if (disposed || now() < blockedUntil)
                return false;

            var stamp = now();
            if (stamp - lastPasteUtc < PasteMinInterval)
                return false;

            transport ??= transportFactory();
            if (sessionHandle is null)
            {
                if (!await EnsureSessionLockedAsync(parentWindow, ct).ConfigureAwait(false))
                    return false;
            }

            ct.ThrowIfCancellationRequested();
            var session = sessionHandle!.Value;
            try
            {
                // Not cancellable: stopping between key press and release would leave Ctrl pressed.
                await SendCtrlVAsync(transport, session, CancellationToken.None).ConfigureAwait(false);
                lastPasteUtc = now();
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("sending the paste keys failed", ex);
                // Session may have been revoked or closed by the compositor; drop it and fail cleanly.
                await CloseSessionLockedAsync(CancellationToken.None).ConfigureAwait(false);
                blockedUntil = now() + UnavailableCacheDuration;
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("the RemoteDesktop portal failed", ex);
            blockedUntil = now() + UnavailableCacheDuration;
            await CloseSessionLockedAsync(CancellationToken.None).ConfigureAwait(false);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<bool> EnsureSessionLockedAsync(string parentWindow, CancellationToken ct)
    {
        if (!await transport!.ProbeAvailabilityAsync(ct).ConfigureAwait(false))
        {
            blockedUntil = now() + UnavailableCacheDuration;
            return false;
        }

        var c1 = Interlocked.Increment(ref tokenCounter);
        var pid = Environment.ProcessId;
        var created = await transport.CreateSessionAsync($"hkt_rd_{pid}_{c1}", $"hkt_rds_{pid}_{c1}", ct).ConfigureAwait(false);
        if (created is null)
        {
            blockedUntil = now() + UnavailableCacheDuration;
            return false;
        }

        var session = created.Value;
        try
        {
            return await StartKeyboardSessionLockedAsync(session, parentWindow, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await SafeCloseAsync(session).ConfigureAwait(false);
            throw;
        }
    }

    async Task<bool> StartKeyboardSessionLockedAsync(ObjectPath session, string parentWindow, CancellationToken ct)
    {
        var pid = Environment.ProcessId;
        var savedToken = store.Read();
        var c2 = Interlocked.Increment(ref tokenCounter);
        var selectResp = await transport!.SelectKeyboardDeviceAsync(session, $"hkt_rd_{pid}_{c2}", savedToken, ct).ConfigureAwait(false);
        if (selectResp != 0)
        {
            Log.Warn($"the desktop refused keyboard access, answer {selectResp}");
            await SafeCloseAsync(session).ConfigureAwait(false);
            blockedUntil = now() + UnavailableCacheDuration;
            return false;
        }

        var c3 = Interlocked.Increment(ref tokenCounter);
        var (startResp, newToken) = await transport.StartSessionAsync(session, parentWindow ?? "", $"hkt_rd_{pid}_{c3}", ct).ConfigureAwait(false);
        if (startResp != 0)
        {
            Log.Warn($"the desktop did not allow pasting, answer {startResp}{(startResp == 1 ? " (cancelled by the user)" : "")}");
            await SafeCloseAsync(session).ConfigureAwait(false);
            if (startResp == 1)
            {
                // User cancelled/denied the permission dialog: back off so we don't spam prompts.
                blockedUntil = now() + CancelledCooldown;
            }
            else
            {
                if (!string.IsNullOrEmpty(savedToken))
                    store.Clear();
                blockedUntil = now() + UnavailableCacheDuration;
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(newToken))
            store.Write(newToken);

        sessionHandle = session;
        return true;
    }

    async Task SendCtrlVAsync(IRemoteDesktopPortalTransport t, ObjectPath session, CancellationToken ct)
    {
        await t.NotifyKeyboardKeysymAsync(session, KeysymControlL, KeyStatePressed, ct).ConfigureAwait(false);
        await NotifyVAsync(t, session, KeyStatePressed, ct).ConfigureAwait(false);
        await NotifyVAsync(t, session, KeyStateReleased, ct).ConfigureAwait(false);
        await t.NotifyKeyboardKeysymAsync(session, KeysymControlL, KeyStateReleased, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// KDE looks a keysym up in a single keyboard layout and silently drops it when that layout has no "v" (Russian, for
    /// example). A keycode is the physical key, so it works with any layout that has V in its usual place.
    /// Ctrl stays a keysym: it does not depend on the layout, and the user may have moved it to another key (Caps Lock, for
    /// example).
    /// </summary>
    Task NotifyVAsync(IRemoteDesktopPortalTransport t, ObjectPath session, uint state, CancellationToken ct) =>
        sendVAsKeycode
            ? t.NotifyKeyboardKeycodeAsync(session, KeycodeV, state, ct)
            : t.NotifyKeyboardKeysymAsync(session, KeysymLowerV, state, ct);

    async Task SafeCloseAsync(ObjectPath session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await transport!.CloseSessionAsync(session, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    async Task CloseSessionLockedAsync(CancellationToken ct)
    {
        var sh = sessionHandle;
        sessionHandle = null;
        if (sh is not null && transport is not null)
        {
            try { await transport.CloseSessionAsync(sh.Value, ct).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        var sh = sessionHandle;
        sessionHandle = null;
        var t = transport;
        transport = null;
        if (sh is not null && t is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                t.CloseSessionAsync(sh.Value, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }
        try { t?.Dispose(); }
        catch (Exception) { }
        gate.Dispose();
    }
}

/// <summary>Live <c>Tmds.DBus.Protocol</c> transport for <c>org.freedesktop.portal.RemoteDesktop</c>.</summary>
internal sealed class DbusRemoteDesktopPortalTransport : IRemoteDesktopPortalTransport
{
    const string PortalBusName = "org.freedesktop.portal.Desktop";
    const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    const string PortalRemoteDesktopInterface = "org.freedesktop.portal.RemoteDesktop";
    const string PortalRequestInterface = "org.freedesktop.portal.Request";
    const string PortalSessionInterface = "org.freedesktop.portal.Session";
    const string PortalRegistryInterface = "org.freedesktop.host.portal.Registry";

    static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(3);
    DBusConnection? connection;
    bool registryAttempted;

    async Task<DBusConnection> ConnectAsync(CancellationToken ct)
    {
        if (connection is { } existing)
            return existing;

        var addr = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(addr))
            throw new InvalidOperationException("No D-Bus session address.");
        var conn = new DBusConnection(addr);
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

    async Task TryRegisterAppIdAsync(DBusConnection conn, CancellationToken ct)
    {
        if (registryAttempted)
            return;
        registryAttempted = true;
        try
        {
            MessageBuffer msg;
            using (var writer = conn.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, PortalRegistryInterface, "Register", "sa{sv}", MessageFlags.None);
                writer.WriteString(LinuxDesktopMetadata.AppId);
                writer.WriteDictionary(new Dictionary<string, VariantValue>());
                msg = writer.CreateMessage();
            }
            await conn.CallMethodAsync(msg).WaitAsync(ShortTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Optional (portal < 1.20 or launched inside a snap/sandbox).
        }
    }

    public async Task<bool> ProbeAvailabilityAsync(CancellationToken ct)
    {
        try
        {
            var conn = await ConnectAsync(ct).ConfigureAwait(false);
            MessageBuffer msg;
            using (var writer = conn.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
                writer.WriteString(PortalRemoteDesktopInterface);
                writer.WriteString("version");
                msg = writer.CreateMessage();
            }
            var version = await conn.CallMethodAsync(msg, static (m, _) =>
            {
                var v = m.GetBodyReader().ReadVariantValue();
                return v.Type == VariantValueType.UInt32 ? v.GetUInt32() : 0u;
            }, null).WaitAsync(ShortTimeout).ConfigureAwait(false); // giving up would look like a missing portal
            return version >= 1;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        await TryRegisterAppIdAsync(conn, ct).ConfigureAwait(false);

        var (resp, results) = await InvokeRequestAsync(
            conn,
            handleToken,
            () =>
            {
                using var writer = conn.GetMessageWriter();
                writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, PortalRemoteDesktopInterface, "CreateSession", "a{sv}", MessageFlags.None);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(handleToken),
                    ["session_handle_token"] = VariantValue.String(sessionHandleToken),
                });
                return writer.CreateMessage();
            },
            ShortTimeout,
            ct).ConfigureAwait(false);

        if (resp != 0 || !results.TryGetValue("session_handle", out var val) || val.Type != VariantValueType.String)
            return null;

        var path = val.GetString();
        return string.IsNullOrEmpty(path) ? (ObjectPath?)null : new ObjectPath(path);
    }

    public async Task<uint> SelectKeyboardDeviceAsync(ObjectPath sessionHandle, string handleToken, string? restoreToken, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        var (resp, _) = await InvokeRequestAsync(
            conn,
            handleToken,
            () =>
            {
                using var writer = conn.GetMessageWriter();
                writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, PortalRemoteDesktopInterface, "SelectDevices", "oa{sv}", MessageFlags.None);
                writer.WriteObjectPath(sessionHandle);
                var opts = new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(handleToken),
                    ["types"] = VariantValue.UInt32(1u),        // Keyboard
                    ["persist_mode"] = VariantValue.UInt32(2u), // Persist until revoked
                };
                if (!string.IsNullOrWhiteSpace(restoreToken))
                    opts["restore_token"] = VariantValue.String(restoreToken!);
                writer.WriteDictionary(opts);
                return writer.CreateMessage();
            },
            ShortTimeout,
            ct).ConfigureAwait(false);
        return resp;
    }

    public async Task<(uint Response, string? RestoreToken)> StartSessionAsync(
        ObjectPath sessionHandle,
        string parentWindow,
        string handleToken,
        CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        // Interactive consent dialog: no short timeout, bounded only by caller CancellationToken.
        var (resp, results) = await InvokeRequestAsync(
            conn,
            handleToken,
            () =>
            {
                using var writer = conn.GetMessageWriter();
                writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, PortalRemoteDesktopInterface, "Start", "osa{sv}", MessageFlags.None);
                writer.WriteObjectPath(sessionHandle);
                writer.WriteString(parentWindow ?? "");
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["handle_token"] = VariantValue.String(handleToken),
                });
                return writer.CreateMessage();
            },
            Timeout.InfiniteTimeSpan,
            ct).ConfigureAwait(false);

        string? newToken = null;
        if (results.TryGetValue("restore_token", out var val) && val.Type == VariantValueType.String)
            newToken = val.GetString();
        return (resp, newToken);
    }

    public Task NotifyKeyboardKeysymAsync(ObjectPath sessionHandle, int keysym, uint state, CancellationToken ct) =>
        NotifyKeyboardAsync("NotifyKeyboardKeysym", sessionHandle, keysym, state, ct);

    public Task NotifyKeyboardKeycodeAsync(ObjectPath sessionHandle, int keycode, uint state, CancellationToken ct) =>
        NotifyKeyboardAsync("NotifyKeyboardKeycode", sessionHandle, keycode, state, ct);

    async Task NotifyKeyboardAsync(string method, ObjectPath sessionHandle, int key, uint state, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(PortalBusName, PortalObjectPath, PortalRemoteDesktopInterface, method, "oa{sv}iu", MessageFlags.None);
            writer.WriteObjectPath(sessionHandle);
            writer.WriteDictionary(new Dictionary<string, VariantValue>());
            writer.WriteInt32(key);
            writer.WriteUInt32(state);
            msg = writer.CreateMessage();
        }
        await conn.CallMethodAsync(msg).WaitAsync(ShortTimeout, ct).ConfigureAwait(false);
    }

    public async Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(PortalBusName, sessionHandle.ToString(), PortalSessionInterface, "Close", null, MessageFlags.None);
            msg = writer.CreateMessage();
        }
        await conn.CallMethodAsync(msg).WaitAsync(ShortTimeout, ct).ConfigureAwait(false);
    }

    static async Task<(uint Response, Dictionary<string, VariantValue> Results)> InvokeRequestAsync(
        DBusConnection conn,
        string handleToken,
        Func<MessageBuffer> createCallMessage,
        TimeSpan responseTimeout,
        CancellationToken ct)
    {
        var uniqueName = conn.UniqueName ?? "";
        var sender = uniqueName.TrimStart(':').Replace('.', '_');
        var expectedPath = $"/org/freedesktop/portal/desktop/request/{sender}/{handleToken}";
        string? returnedPath = null;

        var tcs = new TaskCompletionSource<(uint Response, Dictionary<string, VariantValue> Results)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = PortalBusName,
            Interface = PortalRequestInterface,
            Member = "Response",
        };

        using var sub = await conn.AddMatchAsync(
            rule,
            static (Message msg, object? _) =>
            {
                var reader = msg.GetBodyReader();
                var resp = reader.ReadUInt32();
                var results = reader.ReadDictionaryOfStringToVariantValue();
                return (msg.PathAsString, resp, results);
            },
            notification =>
            {
                try
                {
                    if (!notification.HasValue)
                        return;
                    var (path, resp, results) = notification.Value;
                    var returned = Volatile.Read(ref returnedPath);
                    if (string.Equals(path, expectedPath, StringComparison.Ordinal) ||
                        (returned is not null && string.Equals(path, returned, StringComparison.Ordinal)))
                    {
                        tcs.TrySetResult((resp, results));
                    }
                }
                catch (Exception)
                {
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(ShortTimeout, ct).ConfigureAwait(false);

        var reqPath = await conn.CallMethodAsync(
            createCallMessage(),
            static (msg, _) => msg.GetBodyReader().ReadObjectPathAsString(),
            null).WaitAsync(ShortTimeout, ct).ConfigureAwait(false);

        Volatile.Write(ref returnedPath, reqPath);

        return await tcs.Task.WaitAsync(responseTimeout, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        connection?.Dispose();
        connection = null;
    }
}
