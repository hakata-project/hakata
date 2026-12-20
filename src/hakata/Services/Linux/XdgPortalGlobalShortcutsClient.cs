using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>Shortcut metadata returned by <c>org.freedesktop.portal.GlobalShortcuts</c>.</summary>
public sealed record PortalShortcutInfo(string Id, string? Description = null, string? TriggerDescription = null);

/// <summary>Transport abstraction over <c>org.freedesktop.portal.GlobalShortcuts</c> for deterministic testing.</summary>
public interface IXdgGlobalShortcutsTransport : IAsyncDisposable
{
    Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default);
    Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct = default);
    Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> ListShortcutsAsync(
        ObjectPath sessionHandle,
        string handleToken,
        CancellationToken ct = default);
    Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
        ObjectPath sessionHandle,
        string shortcutId,
        string description,
        string preferredTrigger,
        string parentWindow,
        string handleToken,
        CancellationToken ct = default);
    Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default);

    event Action<ObjectPath, string, string?>? ShortcutActivated;
    event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;
}

/// <summary>
/// Original XDG Desktop Portal GlobalShortcuts D-Bus client built on <see cref="DBusConnection"/>
/// (<c>Tmds.DBus.Protocol</c>). Supports availability probing, session creation, <c>ListShortcuts</c>
/// deduplication, <c>BindShortcuts</c>, <c>ShortcutsChanged</c>, and <c>Activated</c> tokens.
/// </summary>
public sealed class XdgPortalGlobalShortcutsClient : IAsyncDisposable, IDisposable
{
    const string DBusServiceName = "org.freedesktop.DBus";
    const string DBusObjectPath = "/org/freedesktop/DBus";
    const string DBusInterface = "org.freedesktop.DBus";
    public const string PortalBusName = "org.freedesktop.portal.Desktop";
    public const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    public const string PortalGlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    public const string PortalRequestInterface = "org.freedesktop.portal.Request";
    public const string PortalSessionInterface = "org.freedesktop.portal.Session";
    public const string QuickTranslateShortcutId = "quick_translate";

    static readonly Dictionary<uint, string> NamedVirtualKeysToXkb = new()
    {
        [0x20] = "space",
        [0x0D] = "Return",
        [0x09] = "Tab",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x24] = "Home",
        [0x23] = "End",
        [0x21] = "Prior",
        [0x22] = "Next",
        [0x26] = "Up",
        [0x28] = "Down",
        [0x25] = "Left",
        [0x27] = "Right",
        [0xBA] = "semicolon",
        [0xBB] = "equal",
        [0xBC] = "comma",
        [0xBD] = "minus",
        [0xBE] = "period",
        [0xBF] = "slash",
        [0xC0] = "grave",
    };

    static long tokenSequence;

    readonly IXdgGlobalShortcutsTransport transport;
    readonly bool ownsTransport;
    readonly Action<bool> supportedCallback;
    readonly SemaphoreSlim opGate = new(1, 1);
    readonly CancellationTokenSource disposeCts = new();

    ObjectPath? currentSessionHandle;
    string? boundCanonical;
    int disposedFlag;

    bool disposed => Volatile.Read(ref disposedFlag) != 0;

    public XdgPortalGlobalShortcutsClient(
        IXdgGlobalShortcutsTransport? transport = null,
        Action<bool>? supportedCallback = null)
    {
        if (transport is null)
        {
            this.transport = new DbusXdgGlobalShortcutsTransport();
            ownsTransport = true;
        }
        else
        {
            this.transport = transport;
            ownsTransport = false;
        }

        this.supportedCallback = supportedCallback ?? (supported => _ = LinuxSession.SetGlobalShortcutsSupported(supported));
        this.transport.ShortcutActivated += OnTransportShortcutActivated;
        this.transport.ShortcutsChanged += OnTransportShortcutsChanged;
    }

    public bool IsSupported { get; private set; }
    public bool IsBound { get; private set; }
    public string? RegistrationError { get; private set; }
    public ObjectPath? SessionHandle => currentSessionHandle;
    public IReadOnlyList<PortalShortcutInfo> ActiveShortcuts { get; private set; } = [];

    public event Action<string?>? Activated;
    public event Action<IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;
    public event Action<string?>? RegistrationStatusChanged;

    public static string? TryFormatXdgTrigger(GlobalHotkeyBinding? binding) =>
        TryFormatXdgTrigger(binding, out var trigger) ? trigger : null;

    public static bool TryFormatXdgTrigger(GlobalHotkeyBinding? binding, out string trigger)
    {
        trigger = "";
        if (binding is null || binding.Modifiers == HotkeyModifiers.None)
            return false;

        if (!TryMapVirtualKeyToXkb(binding.VirtualKey, out var keysym))
            return false;

        var parts = new List<string>(5);
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("CTRL");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("ALT");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("SHIFT");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("LOGO");
        parts.Add(keysym);

        trigger = string.Join('+', parts);
        return true;
    }

    public static string SanitizeSenderName(string? senderUniqueName)
    {
        if (string.IsNullOrWhiteSpace(senderUniqueName))
            return "";

        var chars = senderUniqueName.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (!((ch >= 'a' && ch <= 'z') ||
                  (ch >= 'A' && ch <= 'Z') ||
                  (ch >= '0' && ch <= '9') ||
                  ch == '_'))
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    public static string BuildRequestObjectPath(string senderUniqueName, string handleToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handleToken);
        var sanitized = SanitizeSenderName(senderUniqueName);
        return $"/org/freedesktop/portal/desktop/request/{sanitized}/{handleToken}";
    }

    public static (string HandleToken, string SessionHandleToken) CreateDistinctTokens()
    {
        var seq = Interlocked.Increment(ref tokenSequence);
        var pid = Environment.ProcessId;
        return ($"hakata_req_{pid}_{seq}", $"hakata_sess_{pid}_{seq}");
    }

    public static bool TryExtractSessionHandle(
        IReadOnlyDictionary<string, VariantValue>? results,
        out ObjectPath sessionHandle)
    {
        sessionHandle = default;
        if (results is null || !results.TryGetValue("session_handle", out var value))
            return false;

        string? pathString = value.Type switch
        {
            VariantValueType.String => value.GetString(),
            VariantValueType.ObjectPath => value.GetObjectPathAsString(),
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(pathString) || !pathString.StartsWith('/'))
            return false;

        sessionHandle = new ObjectPath(pathString);
        return true;
    }

    public static IReadOnlyList<PortalShortcutInfo> ParseShortcuts(VariantValue shortcutsVariant)
    {
        if (shortcutsVariant.Type != VariantValueType.Array)
            return [];

        var count = shortcutsVariant.Count;
        if (count <= 0)
            return [];

        var list = new List<PortalShortcutInfo>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = shortcutsVariant.GetItem(i);
            if (entry.Type != VariantValueType.Struct || entry.Count < 2)
                continue;

            var idItem = entry.GetItem(0);
            if (idItem.Type != VariantValueType.String)
                continue;

            var id = idItem.GetString();
            var propsItem = entry.GetItem(1);
            string? desc = null;
            string? triggerDesc = null;

            if (propsItem.Type == VariantValueType.Dictionary)
            {
                var props = propsItem.GetDictionary<string, VariantValue>();
                if (props.TryGetValue("description", out var d) && d.Type == VariantValueType.String)
                    desc = d.GetString();
                if (props.TryGetValue("trigger_description", out var t) && t.Type == VariantValueType.String)
                    triggerDesc = t.GetString();
            }

            list.Add(new PortalShortcutInfo(id, desc, triggerDesc));
        }

        return list;
    }

    public static bool HasShortcutBound(
        IReadOnlyDictionary<string, VariantValue>? results,
        string shortcutId = QuickTranslateShortcutId)
    {
        if (results is null || !results.TryGetValue("shortcuts", out var shortcutsVal))
            return false;
        return HasShortcutBound(shortcutsVal, shortcutId);
    }

    public static bool HasShortcutBound(
        VariantValue? shortcutsVariant,
        string shortcutId = QuickTranslateShortcutId) =>
        shortcutsVariant is { } v && HasShortcutBound(ParseShortcuts(v), shortcutId);

    public static bool HasShortcutBound(
        IEnumerable<PortalShortcutInfo>? shortcuts,
        string shortcutId = QuickTranslateShortcutId)
    {
        if (shortcuts is null || string.IsNullOrEmpty(shortcutId))
            return false;

        foreach (var item in shortcuts)
        {
            if (string.Equals(item.Id, shortcutId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool HasShortcutBound(
        IEnumerable<string>? shortcutIds,
        string shortcutId = QuickTranslateShortcutId)
    {
        if (shortcutIds is null || string.IsNullOrEmpty(shortcutId))
            return false;

        foreach (var id in shortcutIds)
        {
            if (string.Equals(id, shortcutId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public async Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default)
    {
        if (disposed)
            return false;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await opGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                return await ProbeAvailabilityLockedAsync(linkedCt).ConfigureAwait(false);
            }
            finally
            {
                opGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            linked?.Dispose();
        }
    }

    public async Task<bool> EnsureRegisteredAsync(
        GlobalHotkeyBinding? binding,
        bool forceRebind = false,
        string? description = null,
        string parentWindow = "",
        CancellationToken ct = default)
    {
        if (disposed)
            return false;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await opGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (disposed)
                    return false;

                var supported = await ProbeAvailabilityLockedAsync(linkedCt).ConfigureAwait(false);
                if (!supported)
                {
                    IsBound = false;
                    SetRegistrationError(null);
                    return false;
                }

                if (binding is null || !TryFormatXdgTrigger(binding, out var xdgTrigger))
                {
                    IsBound = false;
                    SetRegistrationError(Loc.T("Services_Hotkey_RegisterFailed", binding?.Canonical ?? ""));
                    return false;
                }

                var needsNewSession = currentSessionHandle is null ||
                    (forceRebind && !string.Equals(boundCanonical, binding.Canonical, StringComparison.Ordinal));

                if (needsNewSession && currentSessionHandle is { } oldSession)
                {
                    await CloseSessionLockedAsync(oldSession, linkedCt).ConfigureAwait(false);
                }

                if (currentSessionHandle is null)
                {
                    var (handleToken, sessionToken) = CreateDistinctTokens();
                    var created = await transport.CreateSessionAsync(handleToken, sessionToken, linkedCt).ConfigureAwait(false);
                    if (created is null)
                    {
                        IsBound = false;
                        SetRegistrationError(Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
                        return false;
                    }
                    currentSessionHandle = created;
                }

                var session = currentSessionHandle.Value;
                var (listToken, _) = CreateDistinctTokens();
                var (listResp, existingShortcuts) = await transport.ListShortcutsAsync(session, listToken, linkedCt).ConfigureAwait(false);

                if (listResp == 0 && !forceRebind && HasShortcutBound(existingShortcuts, QuickTranslateShortcutId))
                {
                    ActiveShortcuts = existingShortcuts;
                    IsBound = true;
                    boundCanonical = binding.Canonical;
                    SetRegistrationError(null);
                    return true;
                }

                var (bindToken, _) = CreateDistinctTokens();
                var effectiveDesc = string.IsNullOrWhiteSpace(description) ? "Quick Translate" : description;
                var (bindResp, boundShortcuts) = await transport.BindShortcutsAsync(
                    session,
                    QuickTranslateShortcutId,
                    effectiveDesc,
                    xdgTrigger,
                    parentWindow ?? "",
                    bindToken,
                    linkedCt).ConfigureAwait(false);

                if (bindResp == 0)
                {
                    ActiveShortcuts = boundShortcuts.Count > 0
                        ? boundShortcuts
                        : [new PortalShortcutInfo(QuickTranslateShortcutId, effectiveDesc, xdgTrigger)];
                    IsBound = true;
                    boundCanonical = binding.Canonical;
                    SetRegistrationError(null);
                    return true;
                }

                IsBound = false;
                if (bindResp == 1)
                    SetRegistrationError(Loc.T("Services_Hotkey_WaylandBindCancelled"));
                else
                    SetRegistrationError(Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                IsBound = false;
                return false;
            }
            catch (Exception)
            {
                IsBound = false;
                if (IsSupported)
                    SetRegistrationError(Loc.T("Services_Hotkey_RegisterFailed", binding?.Canonical ?? ""));
                else
                    SetRegistrationError(null);
                return false;
            }
            finally
            {
                opGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            linked?.Dispose();
        }
    }

    public async Task CloseSessionAsync(CancellationToken ct = default)
    {
        if (disposed)
            return;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await opGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (currentSessionHandle is { } session)
                    await CloseSessionLockedAsync(session, linkedCt).ConfigureAwait(false);
                IsBound = false;
                boundCanonical = null;
                ActiveShortcuts = [];
                SetRegistrationError(null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            finally
            {
                opGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        finally
        {
            linked?.Dispose();
        }
    }

    async Task<bool> ProbeAvailabilityLockedAsync(CancellationToken ct)
    {
        bool available;
        try
        {
            available = await transport.ProbeAvailabilityAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            IsBound = false;
            return false;
        }
        catch (Exception)
        {
            available = false;
        }

        IsSupported = available;
        supportedCallback(available);
        return available;
    }

    async Task CloseSessionLockedAsync(ObjectPath session, CancellationToken ct)
    {
        currentSessionHandle = null;
        try
        {
            await transport.CloseSessionAsync(session, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort session close on disconnect or shutdown.
        }
    }

    void OnTransportShortcutActivated(ObjectPath sessionHandle, string shortcutId, string? activationToken)
    {
        if (disposed)
            return;
        if (currentSessionHandle is not { } active ||
            !string.Equals(active.ToString(), sessionHandle.ToString(), StringComparison.Ordinal))
            return;
        if (!string.Equals(shortcutId, QuickTranslateShortcutId, StringComparison.Ordinal))
            return;

        Activated?.Invoke(activationToken);
    }

    void OnTransportShortcutsChanged(ObjectPath sessionHandle, IReadOnlyList<PortalShortcutInfo> shortcuts)
    {
        if (disposed)
            return;
        if (currentSessionHandle is not { } active ||
            !string.Equals(active.ToString(), sessionHandle.ToString(), StringComparison.Ordinal))
            return;

        ActiveShortcuts = shortcuts;
        IsBound = HasShortcutBound(shortcuts, QuickTranslateShortcutId);
        ShortcutsChanged?.Invoke(shortcuts);
    }

    void SetRegistrationError(string? error)
    {
        if (string.Equals(RegistrationError, error, StringComparison.Ordinal))
            return;
        RegistrationError = error;
        RegistrationStatusChanged?.Invoke(error);
    }

    static bool TryMapVirtualKeyToXkb(uint vk, out string keysym)
    {
        if (vk is >= 'A' and <= 'Z')
        {
            keysym = ((char)(vk + 32)).ToString();
            return true;
        }

        if (vk is >= '0' and <= '9')
        {
            keysym = ((char)vk).ToString();
            return true;
        }

        if (vk is >= 0x70 and <= 0x87)
        {
            keysym = $"F{vk - 0x6F}";
            return true;
        }

        if (NamedVirtualKeysToXkb.TryGetValue(vk, out var mapped))
        {
            keysym = mapped;
            return true;
        }

        keysym = "";
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
            return;

        try { disposeCts.Cancel(); } catch (Exception) { }
        transport.ShortcutActivated -= OnTransportShortcutActivated;
        transport.ShortcutsChanged -= OnTransportShortcutsChanged;

        var sessionToClose = currentSessionHandle;
        currentSessionHandle = null;
        if (sessionToClose is { } session)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await transport.CloseSessionAsync(session, closeCts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(1))
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (ownsTransport)
            await transport.DisposeAsync().ConfigureAwait(false);

        await opGate.WaitAsync().ConfigureAwait(false);
        opGate.Release();

        opGate.Dispose();
        disposeCts.Dispose();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    sealed class DbusXdgGlobalShortcutsTransport : IXdgGlobalShortcutsTransport
    {
        static readonly TimeSpan ShortCallTimeout = TimeSpan.FromSeconds(5);

        readonly SemaphoreSlim connGate = new(1, 1);
        DBusConnection? connection;
        IDisposable? activatedSub;
        IDisposable? shortcutsChangedSub;
        bool disposed;

        public event Action<ObjectPath, string, string?>? ShortcutActivated;
        public event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;

        public async Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default)
        {
            if (disposed || !OperatingSystem.IsLinux())
                return false;

            var conn = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (conn is null)
                return false;

            try
            {
                MessageBuffer nameMsg;
                using (var nameWriter = conn.GetMessageWriter())
                {
                    nameWriter.WriteMethodCallHeader(
                        destination: DBusServiceName,
                        path: DBusObjectPath,
                        @interface: DBusInterface,
                        member: "NameHasOwner",
                        signature: "s",
                        flags: MessageFlags.None);
                    nameWriter.WriteString(PortalBusName);
                    nameMsg = nameWriter.CreateMessage();
                }

                var hasOwner = await conn.CallMethodAsync(
                    nameMsg,
                    static (msg, _) => msg.GetBodyReader().ReadBool(),
                    null).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);

                if (!hasOwner)
                    return false;

                MessageBuffer propMsg;
                using (var propWriter = conn.GetMessageWriter())
                {
                    propWriter.WriteMethodCallHeader(
                        destination: PortalBusName,
                        path: PortalObjectPath,
                        @interface: "org.freedesktop.DBus.Properties",
                        member: "Get",
                        signature: "ss",
                        flags: MessageFlags.None);
                    propWriter.WriteString(PortalGlobalShortcutsInterface);
                    propWriter.WriteString("version");
                    propMsg = propWriter.CreateMessage();
                }

                var versionVal = await conn.CallMethodAsync(
                    propMsg,
                    static (msg, _) => msg.GetBodyReader().ReadVariantValue(),
                    null).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);

                var version = versionVal.Type switch
                {
                    VariantValueType.UInt32 => versionVal.GetUInt32(),
                    VariantValueType.Int32 => (uint)Math.Max(0, versionVal.GetInt32()),
                    _ => 0u,
                };
                return version >= 1;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public async Task<ObjectPath?> CreateSessionAsync(
            string handleToken,
            string sessionHandleToken,
            CancellationToken ct = default)
        {
            if (string.Equals(handleToken, sessionHandleToken, StringComparison.Ordinal))
                throw new ArgumentException("handle_token and session_handle_token must be distinct.");

            var conn = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (conn is null)
                return null;

            await EnsureSignalSubscriptionsAsync(conn).ConfigureAwait(false);

            var response = await InvokePortalRequestAsync(
                conn,
                handleToken,
                writer =>
                {
                    writer.WriteMethodCallHeader(
                        destination: PortalBusName,
                        path: PortalObjectPath,
                        @interface: PortalGlobalShortcutsInterface,
                        member: "CreateSession",
                        signature: "a{sv}",
                        flags: MessageFlags.None);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(handleToken),
                        ["session_handle_token"] = VariantValue.String(sessionHandleToken),
                    });
                },
                ShortCallTimeout,
                ct).ConfigureAwait(false);

            if (response.Response != 0)
                return null;

            if (TryExtractSessionHandle(response.Results, out var sessionHandle))
                return sessionHandle;
            return null;
        }

        public async Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> ListShortcutsAsync(
            ObjectPath sessionHandle,
            string handleToken,
            CancellationToken ct = default)
        {
            var conn = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (conn is null)
                return (2u, []);

            await EnsureSignalSubscriptionsAsync(conn).ConfigureAwait(false);

            var response = await InvokePortalRequestAsync(
                conn,
                handleToken,
                writer =>
                {
                    writer.WriteMethodCallHeader(
                        destination: PortalBusName,
                        path: PortalObjectPath,
                        @interface: PortalGlobalShortcutsInterface,
                        member: "ListShortcuts",
                        signature: "oa{sv}",
                        flags: MessageFlags.None);
                    writer.WriteObjectPath(sessionHandle);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(handleToken),
                    });
                },
                ShortCallTimeout,
                ct).ConfigureAwait(false);

            var shortcuts = response.Results.TryGetValue("shortcuts", out var val)
                ? ParseShortcuts(val)
                : [];
            return (response.Response, shortcuts);
        }

        public async Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
            ObjectPath sessionHandle,
            string shortcutId,
            string description,
            string preferredTrigger,
            string parentWindow,
            string handleToken,
            CancellationToken ct = default)
        {
            var conn = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (conn is null)
                return (2u, []);

            await EnsureSignalSubscriptionsAsync(conn).ConfigureAwait(false);

            // Interactive portal confirmation dialog: no 5s timeout, bound only by caller CancellationToken.
            var response = await InvokePortalRequestAsync(
                conn,
                handleToken,
                writer =>
                {
                    writer.WriteMethodCallHeader(
                        destination: PortalBusName,
                        path: PortalObjectPath,
                        @interface: PortalGlobalShortcutsInterface,
                        member: "BindShortcuts",
                        signature: "oa(sa{sv})sa{sv}",
                        flags: MessageFlags.None);
                    writer.WriteObjectPath(sessionHandle);
                    var arr = writer.WriteArrayStart(DBusType.Struct);
                    writer.WriteStructureStart();
                    writer.WriteString(shortcutId);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["description"] = VariantValue.String(description),
                        ["preferred_trigger"] = VariantValue.String(preferredTrigger),
                    });
                    writer.WriteArrayEnd(arr);
                    writer.WriteString(parentWindow);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(handleToken),
                    });
                },
                Timeout.InfiniteTimeSpan,
                ct).ConfigureAwait(false);

            var shortcuts = response.Results.TryGetValue("shortcuts", out var val)
                ? ParseShortcuts(val)
                : [];
            return (response.Response, shortcuts);
        }

        public async Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default)
        {
            var conn = connection;
            if (conn is null || disposed)
                return;

            try
            {
                MessageBuffer closeMsg;
                using (var writer = conn.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: PortalBusName,
                        path: sessionHandle.ToString(),
                        @interface: PortalSessionInterface,
                        member: "Close",
                        signature: null,
                        flags: MessageFlags.None);
                    closeMsg = writer.CreateMessage();
                }
                await conn.CallMethodAsync(closeMsg).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        async Task<(uint Response, Dictionary<string, VariantValue> Results)> InvokePortalRequestAsync(
            DBusConnection conn,
            string handleToken,
            Action<MessageWriter> writeCall,
            TimeSpan responseTimeout,
            CancellationToken ct)
        {
            var uniqueName = conn.UniqueName ?? "";
            var xdgSender = uniqueName.TrimStart(':').Replace('.', '_');
            var expectedXdgPath = $"/org/freedesktop/portal/desktop/request/{xdgSender}/{handleToken}";
            var expectedSanitizedPath = BuildRequestObjectPath(uniqueName, handleToken);
            string? returnedRequestPath = null;

            var tcs = new TaskCompletionSource<(uint Response, Dictionary<string, VariantValue> Results)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Interface = PortalRequestInterface,
                Member = "Response",
                PathNamespace = "/org/freedesktop/portal/desktop/request",
            };

            // Subscribe BEFORE invoking the portal method to avoid missing fast Response signals.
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
                        var returned = Volatile.Read(ref returnedRequestPath);
                        if (string.Equals(path, expectedXdgPath, StringComparison.Ordinal) ||
                            string.Equals(path, expectedSanitizedPath, StringComparison.Ordinal) ||
                            (returned is not null && string.Equals(path, returned, StringComparison.Ordinal)))
                        {
                            tcs.TrySetResult((resp, results));
                        }
                    }
                    catch (Exception)
                    {
                        // Tmds.DBus.Protocol disconnects if an observer callback throws.
                    }
                },
                emitOnCapturedContext: false,
                ObserverFlags.None).AsTask().WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);

            MessageBuffer callMsg;
            using (var writer = conn.GetMessageWriter())
            {
                writeCall(writer);
                callMsg = writer.CreateMessage();
            }
            var reqPath = await conn.CallMethodAsync(
                callMsg,
                static (msg, _) => msg.GetBodyReader().ReadObjectPathAsString(),
                null).ConfigureAwait(false);

            Volatile.Write(ref returnedRequestPath, reqPath);

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            if (responseTimeout == Timeout.InfiniteTimeSpan)
                return await tcs.Task.ConfigureAwait(false);

            return await tcs.Task.WaitAsync(responseTimeout, ct).ConfigureAwait(false);
        }

        async Task EnsureSignalSubscriptionsAsync(DBusConnection conn)
        {
            if (activatedSub is null)
            {
                activatedSub = await conn.WatchSignalAsync(
                    sender: PortalBusName,
                    path: PortalObjectPath,
                    @interface: PortalGlobalShortcutsInterface,
                    signal: "Activated",
                    static (Message msg, object? _) =>
                    {
                        var reader = msg.GetBodyReader();
                        var session = reader.ReadObjectPath();
                        var id = reader.ReadString();
                        _ = reader.ReadUInt64();
                        var options = reader.ReadDictionaryOfStringToVariantValue();
                        string? token = null;
                        if (options.TryGetValue("activation_token", out var tok) &&
                            tok.Type == VariantValueType.String)
                        {
                            token = tok.GetString();
                        }
                        return (session, id, token);
                    },
                    notification =>
                    {
                        try
                        {
                            if (notification.HasValue)
                            {
                                var (session, id, token) = notification.Value;
                                ShortcutActivated?.Invoke(session, id, token);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    },
                    ObserverFlags.None,
                    emitOnCapturedContext: false).ConfigureAwait(false);
            }

            if (shortcutsChangedSub is null)
            {
                shortcutsChangedSub = await conn.WatchSignalAsync(
                    sender: PortalBusName,
                    path: PortalObjectPath,
                    @interface: PortalGlobalShortcutsInterface,
                    signal: "ShortcutsChanged",
                    static (Message msg, object? _) =>
                    {
                        var reader = msg.GetBodyReader();
                        var session = reader.ReadObjectPath();
                        var list = new List<PortalShortcutInfo>();
                        var end = reader.ReadArrayStart(DBusType.Struct);
                        while (reader.HasNext(end))
                        {
                            reader.AlignStruct();
                            var id = reader.ReadString();
                            var props = reader.ReadDictionaryOfStringToVariantValue();
                            var desc = props.TryGetValue("description", out var d) && d.Type == VariantValueType.String
                                ? d.GetString()
                                : null;
                            var trig = props.TryGetValue("trigger_description", out var t) && t.Type == VariantValueType.String
                                ? t.GetString()
                                : null;
                            list.Add(new PortalShortcutInfo(id, desc, trig));
                        }
                        return (session, (IReadOnlyList<PortalShortcutInfo>)list);
                    },
                    notification =>
                    {
                        try
                        {
                            if (notification.HasValue)
                            {
                                var (session, list) = notification.Value;
                                ShortcutsChanged?.Invoke(session, list);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    },
                    ObserverFlags.None,
                    emitOnCapturedContext: false).ConfigureAwait(false);
            }
        }

        async Task<DBusConnection?> EnsureConnectedAsync(CancellationToken ct)
        {
            await connGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (disposed)
                    return null;

                if (connection is not null)
                    return connection;

                var address = DBusAddress.Session;
                if (string.IsNullOrWhiteSpace(address))
                    return null;

                var conn = new DBusConnection(address);
                try
                {
                    await conn.ConnectAsync().AsTask().WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);
                    connection = conn;
                    return conn;
                }
                catch (Exception)
                {
                    conn.Dispose();
                    return null;
                }
            }
            finally
            {
                connGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed)
                return;
            disposed = true;

            activatedSub?.Dispose();
            activatedSub = null;
            shortcutsChangedSub?.Dispose();
            shortcutsChangedSub = null;

            await connGate.WaitAsync().ConfigureAwait(false);
            try
            {
                connection?.Dispose();
                connection = null;
            }
            finally
            {
                connGate.Release();
                connGate.Dispose();
            }
        }
    }
}
