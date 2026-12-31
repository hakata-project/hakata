using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>Shortcut metadata returned by <c>org.freedesktop.portal.GlobalShortcuts</c>.</summary>
public sealed record PortalShortcutInfo(string Id, string? Description = null, string? TriggerDescription = null);

public enum PortalRegistrationFailureKind
{
    None,
    PortalUnavailable,
    MissingDesktopIntegration,
    CancelledByUser,
    ShortcutConflictOrFailed,
    DesktopKeptExistingShortcut,
}

/// <summary>Transport abstraction over <c>org.freedesktop.portal.GlobalShortcuts</c> for deterministic testing.</summary>
public interface IXdgGlobalShortcutsTransport : IAsyncDisposable
{
    uint PortalVersion => 1;
    Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default);
    Task EnsureAppRegisteredAsync(bool force = false, CancellationToken ct = default) => Task.CompletedTask;
    Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct = default);
    Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> ListShortcutsAsync(
        ObjectPath sessionHandle,
        string handleToken,
        CancellationToken ct = default);
    /// <param name="shortcuts">Every shortcut of the app; <see cref="PortalShortcutInfo.TriggerDescription"/> is the preferred trigger.</param>
    Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
        ObjectPath sessionHandle,
        IReadOnlyList<PortalShortcutInfo> shortcuts,
        string parentWindow,
        string handleToken,
        CancellationToken ct = default);
    Task<bool> ConfigureShortcutsAsync(
        ObjectPath sessionHandle,
        string parentWindow,
        CancellationToken ct = default) => Task.FromResult(false);
    /// <summary>True when the most recent <see cref="BindShortcutsAsync"/> response explicitly included a <c>shortcuts</c> results entry (even if empty).</summary>
    bool LastBindIncludedShortcutsMetadata => false;
    Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default);

    event Action<ObjectPath, string, string?>? ShortcutActivated;
    event Action<ObjectPath, string>? ShortcutDeactivated;
    event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;
}

internal interface ILinuxGnomeGlobalShortcutsRebinder
{
    Task<string?> TryUpdateExistingShortcutAsync(
        string appId,
        string shortcutId,
        string gtkAccelerator,
        CancellationToken ct);
    Task TryRestoreShortcutsAsync(
        string appId,
        string originalGVariant,
        CancellationToken ct);
}

internal interface IXdgPortalDbusChannel : IAsyncDisposable
{
    object ConnectionIdentity { get; }
    Task<bool> NameHasOwnerAsync(string name, CancellationToken ct);
    Task<uint?> GetPortalGlobalShortcutsVersionAsync(CancellationToken ct);
    Task CallRegistryRegisterAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string signature,
        string appId,
        IReadOnlyDictionary<string, VariantValue> options,
        CancellationToken ct);
    Task<(uint Response, Dictionary<string, VariantValue> Results)> CreateSessionRequestAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string signature,
        string handleToken,
        string sessionHandleToken,
        TimeSpan responseTimeout,
        CancellationToken ct);
    Task<(uint Response, Dictionary<string, VariantValue> Results)> ListShortcutsRequestAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string signature,
        ObjectPath sessionHandle,
        string handleToken,
        TimeSpan responseTimeout,
        CancellationToken ct);
    Task<(uint Response, Dictionary<string, VariantValue> Results)> BindShortcutsRequestAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string signature,
        ObjectPath sessionHandle,
        IReadOnlyList<PortalShortcutInfo> shortcuts,
        string parentWindow,
        string handleToken,
        TimeSpan responseTimeout,
        CancellationToken ct);
    Task CloseSessionAsync(
        string destination,
        string path,
        string @interface,
        string member,
        CancellationToken ct);
    Task ConfigureShortcutsAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string signature,
        ObjectPath sessionHandle,
        string parentWindow,
        CancellationToken ct) => Task.CompletedTask;
    Task EnsureSignalSubscriptionsAsync(
        Action<ObjectPath, string, string?> onShortcutActivated,
        Action<ObjectPath, string> onShortcutDeactivated,
        Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>> onShortcutsChanged);
}

/// <summary>
/// Original XDG Desktop Portal GlobalShortcuts D-Bus client built on <see cref="DBusConnection"/>
/// (<c>Tmds.DBus.Protocol</c>). Supports availability probing, portal app ID registration,
/// session creation, <c>ListShortcuts</c> deduplication, <c>BindShortcuts</c>, <c>ShortcutsChanged</c>,
/// and <c>Activated</c> tokens.
/// </summary>
public sealed class XdgPortalGlobalShortcutsClient : IAsyncDisposable, IDisposable
{
    const string DBusServiceName = "org.freedesktop.DBus";
    const string DBusObjectPath = "/org/freedesktop/DBus";
    const string DBusInterface = "org.freedesktop.DBus";
    public const string PortalBusName = "org.freedesktop.portal.Desktop";
    public const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    public const string PortalRegistryInterface = "org.freedesktop.host.portal.Registry";
    public const string PortalGlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    public const string PortalRequestInterface = "org.freedesktop.portal.Request";
    public const string PortalSessionInterface = "org.freedesktop.portal.Session";
    public const string QuickTranslateShortcutId = "quick_translate";
    public const string ContextShortcutId = "quick_translate_context";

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

    static readonly Dictionary<string, string> XkbKeysymToParserKey = new(StringComparer.OrdinalIgnoreCase)
    {
        ["space"] = "Space",
        ["Return"] = "Enter",
        ["KP_Enter"] = "Enter",
        ["Enter"] = "Enter",
        ["Tab"] = "Tab",
        ["ISO_Left_Tab"] = "Tab",
        ["Backtab"] = "Tab",
        ["Insert"] = "Insert",
        ["Delete"] = "Delete",
        ["Home"] = "Home",
        ["End"] = "End",
        ["Prior"] = "PageUp",
        ["Page_Up"] = "PageUp",
        ["PgUp"] = "PageUp",
        ["Next"] = "PageDown",
        ["Page_Down"] = "PageDown",
        ["PgDown"] = "PageDown",
        ["PgDn"] = "PageDown",
        ["Up"] = "Up",
        ["Down"] = "Down",
        ["Left"] = "Left",
        ["Right"] = "Right",
        ["semicolon"] = ";",
        ["equal"] = "=",
        ["comma"] = ",",
        ["minus"] = "-",
        ["period"] = ".",
        ["slash"] = "/",
        ["grave"] = "`",
        ["asciitilde"] = "`",
    };

    static readonly TimeSpan HeldShortcutTimeout = TimeSpan.FromSeconds(1.5);

    static long tokenSequence;

    readonly IXdgGlobalShortcutsTransport transport;
    readonly bool ownsTransport;
    readonly Action<bool> supportedCallback;
    readonly Func<bool>? isDesktopIntegrationInstalled;
    readonly ILinuxGnomeGlobalShortcutsRebinder? gnomeRebinder;
    readonly SemaphoreSlim opGate = new(1, 1);
    readonly CancellationTokenSource disposeCts = new();

    ObjectPath? currentSessionHandle;
    PortalShortcutInfo? contextShortcut; // null when the user does not want one
    volatile string? heldShortcutId;
    long lastShortcutActivatedAt;
    bool sessionHasBoundShortcuts;
    string? boundCanonical;
    string? boundContextCanonical;
    int disposedFlag;

    bool disposed => Volatile.Read(ref disposedFlag) != 0;

    public XdgPortalGlobalShortcutsClient(
        IXdgGlobalShortcutsTransport? transport = null,
        Action<bool>? supportedCallback = null,
        Func<bool>? isDesktopIntegrationInstalled = null)
        : this(transport, supportedCallback, isDesktopIntegrationInstalled, gnomeRebinder: null)
    {
    }

    internal XdgPortalGlobalShortcutsClient(
        IXdgGlobalShortcutsTransport? transport,
        Action<bool>? supportedCallback,
        Func<bool>? isDesktopIntegrationInstalled,
        ILinuxGnomeGlobalShortcutsRebinder? gnomeRebinder)
    {
        if (transport is null)
        {
            this.transport = new DbusXdgGlobalShortcutsTransport();
            ownsTransport = true;
            this.gnomeRebinder = gnomeRebinder ?? new GnomeGSettingsGlobalShortcutsRebinder();
        }
        else
        {
            this.transport = transport;
            ownsTransport = false;
            this.gnomeRebinder = gnomeRebinder;
        }

        this.supportedCallback = supportedCallback ?? (supported => _ = LinuxSession.SetGlobalShortcutsSupported(supported));
        this.isDesktopIntegrationInstalled = isDesktopIntegrationInstalled;
        this.transport.ShortcutActivated += OnTransportShortcutActivated;
        this.transport.ShortcutDeactivated += OnTransportShortcutDeactivated;
        this.transport.ShortcutsChanged += OnTransportShortcutsChanged;
    }

    public bool IsSupported { get; private set; }
    public bool IsBound { get; private set; }
    public uint PortalVersion => transport.PortalVersion;
    public PortalRegistrationFailureKind FailureKind { get; private set; }
    public string? RegistrationError { get; private set; }
    public string? ActiveTriggerCanonical { get; private set; }
    public string? ActiveTriggerDescription { get; private set; }
    public string? ActiveContextTriggerCanonical { get; private set; }
    public string? ActiveContextTriggerDescription { get; private set; }
    /// <summary>The desktop took the main shortcut only after the context one was left out.</summary>
    public bool ContextShortcutRefused { get; private set; }
    /// <summary>A portal v2 dialog was opened so the user can change the context shortcut there.</summary>
    public bool ContextRebindPendingViaDialog { get; private set; }

    internal void RestoreContextRebindPendingViaDialog() => ContextRebindPendingViaDialog = true;

    /// <summary>The desktop names keys for the context shortcut. KDE and GNOME answer without them
    /// when the user has declined the keys in their dialog.</summary>
    public bool HasContextKeys =>
        ActiveShortcuts.Any(s => s.Id == ContextShortcutId && !string.IsNullOrEmpty(s.TriggerDescription));
    public ObjectPath? SessionHandle => currentSessionHandle;
    public IReadOnlyList<PortalShortcutInfo> ActiveShortcuts { get; private set; } = [];

    public event Action<string?>? Activated;
    public event Action<string?>? ContextActivated;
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

    public static string? TryFormatGtkAccelerator(GlobalHotkeyBinding? binding) =>
        TryFormatGtkAccelerator(binding, out var accelerator) ? accelerator : null;

    public static bool TryFormatGtkAccelerator(GlobalHotkeyBinding? binding, out string accelerator)
    {
        accelerator = "";
        if (binding is null || binding.Modifiers == HotkeyModifiers.None)
            return false;

        if (!TryMapVirtualKeyToXkb(binding.VirtualKey, out var keysym))
            return false;

        var sb = new StringBuilder(32);
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Control)) sb.Append("<Control>");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Alt)) sb.Append("<Alt>");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift)) sb.Append("<Shift>");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Win)) sb.Append("<Super>");
        sb.Append(keysym);

        accelerator = sb.ToString();
        return true;
    }

    public static bool TryParseTriggerDescription(string? triggerDescription, out GlobalHotkeyBinding? binding)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(triggerDescription))
            return false;

        var trimmed = triggerDescription.Trim();

        // GNOME / GTK accelerator format: e.g. "Press <Control><Alt>x", "<Shift><Control>x", "Нажмите <Primary><Alt>space"
        var angleStart = trimmed.IndexOf('<');
        if (angleStart >= 0 && trimmed.IndexOf('>', angleStart + 1) > angleStart)
        {
            var mods = HotkeyModifiers.None;
            var pos = angleStart;
            while (pos < trimmed.Length && trimmed[pos] == '<')
            {
                var close = trimmed.IndexOf('>', pos + 1);
                if (close < 0)
                    return false;

                var modToken = trimmed[(pos + 1)..close].Trim();
                if (!TryParseGtkModifier(modToken, out var mod))
                    return false;
                mods |= mod;
                pos = close + 1;
            }

            if (mods == HotkeyModifiers.None || pos >= trimmed.Length)
                return false;

            var rest = trimmed[pos..].Trim();
            var spaceIdx = rest.IndexOfAny([' ', '\t', '\r', '\n', ',']);
            var keyToken = spaceIdx >= 0 ? rest[..spaceIdx] : rest;
            var parserKey = MapTriggerKeyToken(keyToken);
            if (string.IsNullOrEmpty(parserKey))
                return false;

            return GlobalHotkeyParser.TryParse(GlobalHotkeyParser.Format(mods, parserKey), out binding, out _)
                && binding is not null;
        }

        // KDE / Qt / XDG format: e.g. "Ctrl+Alt+X", "CTRL+SHIFT+x", "LOGO+F9", "CTRL+Prior",
        // "Ctrl+Alt+X, Ctrl+Shift+Y", or "Press Ctrl+Alt+X"
        var firstChord = trimmed;
        var multiSep = firstChord.IndexOf(", ", StringComparison.Ordinal);
        if (multiSep > 0)
            firstChord = firstChord[..multiSep].Trim();

        var parts = firstChord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;

        var firstSpace = parts[0].LastIndexOf(' ');
        if (firstSpace >= 0 && firstSpace + 1 < parts[0].Length)
            parts[0] = parts[0][(firstSpace + 1)..];

        var normalizedParts = new List<string>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var token = parts[i];
            if (token.Equals("LOGO", StringComparison.OrdinalIgnoreCase))
            {
                normalizedParts.Add("Win");
            }
            else if (i == parts.Length - 1)
            {
                normalizedParts.Add(MapTriggerKeyToken(token));
            }
            else
            {
                normalizedParts.Add(token);
            }
        }

        return GlobalHotkeyParser.TryParse(string.Join('+', normalizedParts), out binding, out _)
            && binding is not null;
    }

    static bool TryParseGtkModifier(string token, out HotkeyModifiers modifier)
    {
        if (token.Equals("Control", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Primary", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Control;
            return true;
        }
        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Mod1", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Alt;
            return true;
        }
        if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Shift;
            return true;
        }
        if (token.Equals("Super", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Logo", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Mod4", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Win;
            return true;
        }

        modifier = HotkeyModifiers.None;
        return false;
    }

    static string MapTriggerKeyToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return "";
        return XkbKeysymToParserKey.TryGetValue(token, out var mapped) ? mapped : token;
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

    public async Task<bool> RegisterPortalAppIdAsync(bool force = false, CancellationToken ct = default)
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
                    boundCanonical = null;
                    SetRegistrationState(PortalRegistrationFailureKind.PortalUnavailable, null);
                    return false;
                }

                await transport.EnsureAppRegisteredAsync(force, linkedCt).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (DBusErrorReplyException ex) when (IsMissingDesktopIntegrationError(ex))
            {
                IsBound = false;
                boundCanonical = null;
                SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn("the GlobalShortcuts portal failed", ex);
                IsBound = false;
                boundCanonical = null;
                if (!IsSupported)
                {
                    SetRegistrationState(PortalRegistrationFailureKind.PortalUnavailable, null);
                }
                else if (IsDesktopIntegrationExplicitlyMissing())
                {
                    SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
                }
                else
                {
                    SetRegistrationState(PortalRegistrationFailureKind.ShortcutConflictOrFailed, null);
                }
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

    public async Task<bool> EnsureRegisteredAsync(
        GlobalHotkeyBinding? binding,
        bool forceRebind = false,
        string? description = null,
        string parentWindow = "",
        GlobalHotkeyBinding? contextBinding = null,
        string? contextDescription = null,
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
                    boundCanonical = null;
                    SetRegistrationState(PortalRegistrationFailureKind.PortalUnavailable, null);
                    return false;
                }

                if (binding is null || !TryFormatXdgTrigger(binding, out var xdgTrigger))
                {
                    IsBound = false;
                    boundCanonical = null;
                    SetRegistrationState(
                        PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                        Loc.T("Services_Hotkey_RegisterFailed", binding?.Canonical ?? ""));
                    return false;
                }

                if (!forceRebind &&
                    currentSessionHandle is not null &&
                    IsBound &&
                    string.Equals(boundCanonical, binding.Canonical, StringComparison.Ordinal) &&
                    string.Equals(boundContextCanonical, contextBinding?.Canonical, StringComparison.Ordinal))
                {
                    return true;
                }

                ContextShortcutRefused = false;
                ContextRebindPendingViaDialog = false;
                contextShortcut = TryFormatXdgTrigger(contextBinding, out var contextTrigger)
                    ? new PortalShortcutInfo(ContextShortcutId, contextDescription ?? "Quick Translate context", contextTrigger)
                    : null;

                // Per org.freedesktop.portal.GlobalShortcuts, BindShortcuts can only be called once
                // per session. Always close any existing session on forceRebind or after a prior bind.
                var needsNewSession = currentSessionHandle is null || forceRebind || sessionHasBoundShortcuts;
                if (needsNewSession && currentSessionHandle is { } oldSession)
                {
                    await CloseSessionLockedAsync(oldSession, linkedCt).ConfigureAwait(false);
                }

                if (currentSessionHandle is null)
                {
                    var created = await CreateSessionLockedAsync(binding, linkedCt).ConfigureAwait(false);
                    if (created is null)
                        return false;
                    currentSessionHandle = created;
                    sessionHasBoundShortcuts = false;
                }

                var session = currentSessionHandle.Value;
                var (listToken, _) = CreateDistinctTokens();
                var (listResp, existingShortcuts) = await transport.ListShortcutsAsync(session, listToken, linkedCt).ConfigureAwait(false);

                if (listResp == 0 && !forceRebind && HasShortcutBound(existingShortcuts, QuickTranslateShortcutId) &&
                    (contextShortcut is null || HasShortcutBound(existingShortcuts, ContextShortcutId)))
                {
                    ActiveShortcuts = existingShortcuts;
                    UpdateActiveTriggerFromShortcuts(existingShortcuts);
                    IsBound = true;
                    boundCanonical = ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? binding.Canonical : null);
                    boundContextCanonical = contextBinding is null
                        ? null
                        : ActiveContextTriggerCanonical ?? contextBinding.Canonical;
                    SetRegistrationState(PortalRegistrationFailureKind.None, null);
                    return true;
                }

                var effectiveDesc = string.IsNullOrWhiteSpace(description) ? "Quick Translate" : description;
                var (bindResp, boundShortcuts) = await BindOnCurrentSessionLockedAsync(
                    session,
                    effectiveDesc,
                    xdgTrigger,
                    parentWindow ?? "",
                    linkedCt).ConfigureAwait(false);

                if (bindResp != 0 && contextShortcut is not null)
                {
                    // Refusing the context shortcut must not cost the user the main one.
                    contextShortcut = null;
                    await CloseSessionLockedAsync(session, linkedCt).ConfigureAwait(false);
                    if (await CreateSessionLockedAsync(binding, linkedCt).ConfigureAwait(false) is not { } retrySession)
                        return false;
                    currentSessionHandle = retrySession;
                    (bindResp, boundShortcuts) = await BindOnCurrentSessionLockedAsync(
                        retrySession,
                        effectiveDesc,
                        xdgTrigger,
                        parentWindow ?? "",
                        linkedCt).ConfigureAwait(false);
                    ContextShortcutRefused = bindResp == 0;
                }
                else if (contextShortcut is not null && boundShortcuts.Count > 0)
                {
                    ContextShortcutRefused = !HasShortcutBound(boundShortcuts, ContextShortcutId);
                }

                if (bindResp == 0)
                {
                    var shortcutsExplicitlyEmpty = boundShortcuts.Count == 0 && transport.LastBindIncludedShortcutsMetadata;
                    var effectiveShortcuts = boundShortcuts.Count > 0 || shortcutsExplicitlyEmpty
                        ? boundShortcuts
                        : RequestedShortcuts(effectiveDesc, xdgTrigger);
                    ActiveShortcuts = effectiveShortcuts;
                    UpdateActiveTriggerFromShortcuts(effectiveShortcuts);

                    // On XDG GlobalShortcuts portals (GNOME, KDE, etc.), preferred_trigger is only
                    // consulted the first time a shortcut_id is bound. When the user explicitly rebinds
                    // in Settings and the desktop returns an older, unparseable, or cleared trigger,
                    // apply desktop rebinding (GNOME GSettings or Portal v2 ConfigureShortcuts) so rebinding works.
                    var mainMismatch = shortcutsExplicitlyEmpty ||
                        (boundShortcuts.Count > 0 &&
                         (!HasShortcutBound(boundShortcuts, QuickTranslateShortcutId) ||
                          (ActiveTriggerDescription is not null &&
                           !string.Equals(ActiveTriggerCanonical, binding.Canonical, StringComparison.Ordinal))));
                    var contextMismatch = contextBinding is not null &&
                        !ContextShortcutRefused &&
                        boundShortcuts.Count > 0 &&
                        ActiveContextTriggerDescription is not null &&
                        !string.Equals(ActiveContextTriggerCanonical, contextBinding.Canonical, StringComparison.Ordinal);

                    if (forceRebind && (mainMismatch || contextMismatch))
                    {
                        var rebound = await TryRebindPersistedDesktopShortcutLockedAsync(
                            binding,
                            effectiveDesc,
                            xdgTrigger,
                            parentWindow ?? "",
                            mainMismatch,
                            contextMismatch ? contextBinding : null,
                            linkedCt).ConfigureAwait(false);
                        if (rebound.Handled)
                            return rebound.Success;
                    }

                    var hasQuickTranslate = HasShortcutBound(effectiveShortcuts, QuickTranslateShortcutId);
                    IsBound = true;
                    boundCanonical = !hasQuickTranslate
                        ? null
                        : ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? binding.Canonical : null);
                    boundContextCanonical = contextBinding is null || ContextShortcutRefused
                        ? null
                        : ActiveContextTriggerCanonical ?? contextBinding.Canonical;
                    SetRegistrationState(PortalRegistrationFailureKind.None, null);
                    return true;
                }

                IsBound = false;
                boundCanonical = null;
                boundContextCanonical = null;
                if (bindResp == 1)
                {
                    SetRegistrationState(
                        PortalRegistrationFailureKind.CancelledByUser,
                        Loc.T("Services_Hotkey_WaylandBindCancelled"));
                }
                else if (IsDesktopIntegrationExplicitlyMissing())
                {
                    SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
                }
                else
                {
                    SetRegistrationState(
                        PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                        Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
                }
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                IsBound = false;
                boundCanonical = null;
                boundContextCanonical = null;
                return false;
            }
            catch (DBusErrorReplyException ex) when (IsMissingDesktopIntegrationError(ex))
            {
                IsBound = false;
                boundCanonical = null;
                boundContextCanonical = null;
                SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn("the GlobalShortcuts portal failed", ex);
                IsBound = false;
                boundCanonical = null;
                boundContextCanonical = null;
                if (!IsSupported)
                {
                    SetRegistrationState(PortalRegistrationFailureKind.PortalUnavailable, null);
                }
                else if (IsDesktopIntegrationExplicitlyMissing())
                {
                    SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
                }
                else
                {
                    SetRegistrationState(
                        PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                        Loc.T("Services_Hotkey_RegisterFailed", binding?.Canonical ?? ""));
                }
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
                boundContextCanonical = null;
                ActiveTriggerCanonical = null;
                ActiveTriggerDescription = null;
                ActiveContextTriggerCanonical = null;
                ActiveContextTriggerDescription = null;
                ContextRebindPendingViaDialog = false;
                ActiveShortcuts = [];
                SetRegistrationState(PortalRegistrationFailureKind.None, null);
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

    bool IsDesktopIntegrationExplicitlyMissing()
    {
        if (isDesktopIntegrationInstalled is null)
            return false;

        try
        {
            return !isDesktopIntegrationInstalled();
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsMissingDesktopIntegrationError(DBusErrorReplyException ex)
    {
        var name = ex.ErrorName ?? "";
        return string.Equals(name, "org.freedesktop.portal.Error.NotAllowed", StringComparison.Ordinal) ||
               string.Equals(name, "org.freedesktop.DBus.Error.AccessDenied", StringComparison.Ordinal) ||
               name.EndsWith(".NotAllowed", StringComparison.Ordinal) ||
               name.EndsWith(".AccessDenied", StringComparison.Ordinal);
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

    public async Task<bool> ConfigureShortcutsAsync(string parentWindow = "", CancellationToken ct = default)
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
                if (disposed || currentSessionHandle is not { } session)
                    return false;

                return await transport.ConfigureShortcutsAsync(session, parentWindow ?? "", linkedCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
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

    async Task<ObjectPath?> CreateSessionLockedAsync(GlobalHotkeyBinding binding, CancellationToken ct)
    {
        var (handleToken, sessionToken) = CreateDistinctTokens();
        var created = await transport.CreateSessionAsync(handleToken, sessionToken, ct).ConfigureAwait(false);
        if (created is null)
        {
            IsBound = false;
            boundCanonical = null;
            if (IsDesktopIntegrationExplicitlyMissing())
            {
                SetRegistrationState(PortalRegistrationFailureKind.MissingDesktopIntegration, null);
            }
            else
            {
                SetRegistrationState(
                    PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                    Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
            }
        }
        return created;
    }

    IReadOnlyList<PortalShortcutInfo> RequestedShortcuts(string effectiveDesc, string xdgTrigger)
    {
        var quickTranslate = new PortalShortcutInfo(QuickTranslateShortcutId, effectiveDesc, xdgTrigger);
        return contextShortcut is null ? [quickTranslate] : [quickTranslate, contextShortcut];
    }

    /// <summary>Both shortcuts go in one request: a session can be bound only once.</summary>
    async Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindOnCurrentSessionLockedAsync(
        ObjectPath session,
        string effectiveDesc,
        string xdgTrigger,
        string parentWindow,
        CancellationToken ct)
    {
        sessionHasBoundShortcuts = true;
        var (bindToken, _) = CreateDistinctTokens();
        return await transport.BindShortcutsAsync(
            session,
            RequestedShortcuts(effectiveDesc, xdgTrigger),
            parentWindow,
            bindToken,
            ct).ConfigureAwait(false);
    }

    async Task<(bool Handled, bool Success)> TryRebindPersistedDesktopShortcutLockedAsync(
        GlobalHotkeyBinding binding,
        string effectiveDesc,
        string xdgTrigger,
        string parentWindow,
        bool mainMismatch,
        GlobalHotkeyBinding? contextToRebind,
        CancellationToken ct)
    {
        var staleCanonical = ActiveTriggerCanonical;
        var staleDescription = ActiveTriggerDescription;
        var staleShortcuts = ActiveShortcuts;
        var rollbackRestoredSession = true;

        // 1. GNOME (xdg-desktop-portal-gnome v1): update Hakata's own already-authorized shortcut(s)
        //    in org.gnome.settings-daemon.global-shortcuts.application and rebind on a fresh session.
        if (gnomeRebinder is not null)
        {
            string? originalGVariant = null;
            var updatedAny = false;
            if (mainMismatch && TryFormatGtkAccelerator(binding, out var gtkAccel))
            {
                originalGVariant = await gnomeRebinder.TryUpdateExistingShortcutAsync(
                    LinuxDesktopMetadata.AppId,
                    QuickTranslateShortcutId,
                    gtkAccel,
                    ct).ConfigureAwait(false);
                updatedAny = originalGVariant is not null;
            }
            if (contextToRebind is not null && TryFormatGtkAccelerator(contextToRebind, out var contextGtkAccel))
            {
                var contextOriginal = await gnomeRebinder.TryUpdateExistingShortcutAsync(
                    LinuxDesktopMetadata.AppId,
                    ContextShortcutId,
                    contextGtkAccel,
                    ct).ConfigureAwait(false);
                if (contextOriginal is not null)
                {
                    originalGVariant ??= contextOriginal;
                    updatedAny = true;
                }
            }

            if (updatedAny && originalGVariant is not null)
            {
                var reboundOk = false;
                try
                {
                    if (currentSessionHandle is { } existing)
                        await CloseSessionLockedAsync(existing, ct).ConfigureAwait(false);

                    var freshSession = await CreateSessionLockedAsync(binding, ct).ConfigureAwait(false);
                    if (freshSession is not null)
                    {
                        currentSessionHandle = freshSession;
                        sessionHasBoundShortcuts = false;

                        var (rebindResp, reboundShortcuts) = await BindOnCurrentSessionLockedAsync(
                            freshSession.Value,
                            effectiveDesc,
                            xdgTrigger,
                            parentWindow,
                            ct).ConfigureAwait(false);

                        if (rebindResp == 0)
                        {
                            var rebindExplicitlyEmpty = reboundShortcuts.Count == 0 && transport.LastBindIncludedShortcutsMetadata;
                            var finalShortcuts = reboundShortcuts.Count > 0 || rebindExplicitlyEmpty
                                ? reboundShortcuts
                                : RequestedShortcuts(effectiveDesc, xdgTrigger);
                            ActiveShortcuts = finalShortcuts;
                            UpdateActiveTriggerFromShortcuts(finalShortcuts);

                            var mainMatched = !rebindExplicitlyEmpty &&
                                HasShortcutBound(finalShortcuts, QuickTranslateShortcutId) &&
                                (ActiveTriggerDescription is null ||
                                 string.Equals(ActiveTriggerCanonical, binding.Canonical, StringComparison.Ordinal));
                            var contextMatched = contextToRebind is null ||
                                (HasShortcutBound(finalShortcuts, ContextShortcutId) &&
                                 (ActiveContextTriggerDescription is null ||
                                  string.Equals(ActiveContextTriggerCanonical, contextToRebind.Canonical, StringComparison.Ordinal)));

                            if (mainMatched && contextMatched)
                            {
                                IsBound = true;
                                boundCanonical = ActiveTriggerCanonical ?? binding.Canonical;
                                boundContextCanonical = contextShortcut is null
                                    ? null
                                    : ActiveContextTriggerCanonical ?? contextToRebind?.Canonical;
                                SetRegistrationState(PortalRegistrationFailureKind.None, null);
                                reboundOk = true;
                                return (true, true);
                            }
                        }
                    }
                }
                finally
                {
                    if (!reboundOk)
                    {
                        await gnomeRebinder.TryRestoreShortcutsAsync(
                            LinuxDesktopMetadata.AppId,
                            originalGVariant,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }

                // Restore an active session on the previous binding if rebind failed cleanly.
                rollbackRestoredSession = false;
                if (currentSessionHandle is { } failedSession)
                    await CloseSessionLockedAsync(failedSession, CancellationToken.None).ConfigureAwait(false);

                var rollbackSession = await CreateSessionLockedAsync(binding, ct).ConfigureAwait(false);
                if (rollbackSession is not null)
                {
                    currentSessionHandle = rollbackSession;
                    sessionHasBoundShortcuts = false;
                    var (rbResp, rbShortcuts) = await BindOnCurrentSessionLockedAsync(
                        rollbackSession.Value,
                        effectiveDesc,
                        xdgTrigger,
                        parentWindow,
                        ct).ConfigureAwait(false);
                    if (rbResp == 0)
                    {
                        var rbExplicitlyEmpty = rbShortcuts.Count == 0 && transport.LastBindIncludedShortcutsMetadata;
                        ActiveShortcuts = rbShortcuts.Count > 0 || rbExplicitlyEmpty ? rbShortcuts : staleShortcuts;
                        UpdateActiveTriggerFromShortcuts(ActiveShortcuts);
                        var rbHasActiveTrigger = !rbExplicitlyEmpty &&
                            HasShortcutBound(ActiveShortcuts, QuickTranslateShortcutId) &&
                            (ActiveTriggerDescription is null || !string.IsNullOrWhiteSpace(ActiveTriggerDescription));
                        if (rbHasActiveTrigger)
                        {
                            IsBound = true;
                            boundCanonical = ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? staleCanonical : null);
                            boundContextCanonical = ActiveContextTriggerCanonical;
                            rollbackRestoredSession = true;
                        }
                    }
                }
            }
        }

        if (!rollbackRestoredSession)
        {
            IsBound = false;
            boundCanonical = null;
            boundContextCanonical = null;
            SetRegistrationState(
                PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
            return (true, false);
        }

        // 2. Portal v2 (KDE Plasma 6.3+, COSMIC, GNOME 51+): open the native desktop shortcut dialog.
        if (currentSessionHandle is { } activeSession && transport.PortalVersion >= 2)
        {
            var opened = await transport.ConfigureShortcutsAsync(activeSession, parentWindow, ct).ConfigureAwait(false);
            if (opened)
            {
                IsBound = true;
                boundCanonical = ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? staleCanonical : null);
                boundContextCanonical = ActiveContextTriggerCanonical;
                ContextRebindPendingViaDialog = contextToRebind is not null;
                SetRegistrationState(PortalRegistrationFailureKind.None, null);
                return (true, true);
            }
        }

        // Only the context shortcut mismatched on a v1 portal: keep the main shortcut healthy and let the caller report it.
        if (!mainMismatch)
        {
            IsBound = true;
            boundCanonical = ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? binding.Canonical : null);
            boundContextCanonical = ActiveContextTriggerCanonical;
            SetRegistrationState(PortalRegistrationFailureKind.None, null);
            return (true, true);
        }

        // 3. Other v1 portals where desktop ignored preferred_trigger: keep session bound and report honestly.
        var activeDisplay = ActiveTriggerCanonical
            ?? staleCanonical
            ?? (!string.IsNullOrWhiteSpace(ActiveTriggerDescription) ? ActiveTriggerDescription : null)
            ?? (!string.IsNullOrWhiteSpace(staleDescription) ? staleDescription : null);

        if (string.IsNullOrWhiteSpace(activeDisplay))
        {
            IsBound = false;
            boundCanonical = null;
            SetRegistrationState(
                PortalRegistrationFailureKind.ShortcutConflictOrFailed,
                Loc.T("Services_Hotkey_RegisterFailed", binding.Canonical));
            return (true, false);
        }

        IsBound = true;
        boundCanonical = ActiveTriggerCanonical ?? (ActiveTriggerDescription is null ? staleCanonical : null);
        SetRegistrationState(
            PortalRegistrationFailureKind.DesktopKeptExistingShortcut,
            Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", activeDisplay, binding.Canonical));
        return (true, true);
    }

    void UpdateActiveTriggerFromShortcuts(IReadOnlyList<PortalShortcutInfo> shortcuts)
    {
        ActiveContextTriggerDescription = null;
        ActiveContextTriggerCanonical = null;
        foreach (var item in shortcuts)
        {
            if (string.Equals(item.Id, ContextShortcutId, StringComparison.Ordinal))
            {
                ActiveContextTriggerDescription = item.TriggerDescription;
                ActiveContextTriggerCanonical = TryParseTriggerDescription(item.TriggerDescription, out var parsedContext) && parsedContext is not null
                    ? parsedContext.Canonical
                    : null;
                break;
            }
        }

        foreach (var item in shortcuts)
        {
            if (string.Equals(item.Id, QuickTranslateShortcutId, StringComparison.Ordinal))
            {
                ActiveTriggerDescription = item.TriggerDescription;
                ActiveTriggerCanonical = TryParseTriggerDescription(item.TriggerDescription, out var parsed) && parsed is not null
                    ? parsed.Canonical
                    : null;
                return;
            }
        }

        ActiveTriggerDescription = null;
        ActiveTriggerCanonical = null;
    }

    async Task CloseSessionLockedAsync(ObjectPath session, CancellationToken ct)
    {
        currentSessionHandle = null;
        sessionHasBoundShortcuts = false;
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
        if (disposed || !IsOwnShortcut(sessionHandle, shortcutId))
            return;

        // GNOME keeps sending Activated while the keys are held. The timeout only matters if Deactivated got lost.
        var isKeyRepeat = heldShortcutId == shortcutId && Stopwatch.GetElapsedTime(lastShortcutActivatedAt) < HeldShortcutTimeout;
        heldShortcutId = shortcutId;
        lastShortcutActivatedAt = Stopwatch.GetTimestamp();
        if (isKeyRepeat)
            return;

        if (shortcutId == ContextShortcutId)
            ContextActivated?.Invoke(activationToken);
        else
            Activated?.Invoke(activationToken);
    }

    void OnTransportShortcutDeactivated(ObjectPath sessionHandle, string shortcutId)
    {
        if (IsOwnShortcut(sessionHandle, shortcutId) && heldShortcutId == shortcutId)
            heldShortcutId = null;
    }

    bool IsOwnShortcut(ObjectPath sessionHandle, string shortcutId)
    {
        if (currentSessionHandle is not { } active)
            return false;

        return string.Equals(active.ToString(), sessionHandle.ToString(), StringComparison.Ordinal) &&
            shortcutId is QuickTranslateShortcutId or ContextShortcutId;
    }

    void OnTransportShortcutsChanged(ObjectPath sessionHandle, IReadOnlyList<PortalShortcutInfo> shortcuts)
    {
        if (disposed)
            return;
        if (currentSessionHandle is not { } active ||
            !string.Equals(active.ToString(), sessionHandle.ToString(), StringComparison.Ordinal))
            return;

        ActiveShortcuts = shortcuts;
        UpdateActiveTriggerFromShortcuts(shortcuts);
        ContextRebindPendingViaDialog = false;
        boundContextCanonical = HasShortcutBound(shortcuts, ContextShortcutId) ? ActiveContextTriggerCanonical : null;
        IsBound = HasShortcutBound(shortcuts, QuickTranslateShortcutId);
        if (IsBound && ActiveTriggerCanonical is not null)
        {
            boundCanonical = ActiveTriggerCanonical;
            if (FailureKind == PortalRegistrationFailureKind.DesktopKeptExistingShortcut)
                SetRegistrationState(PortalRegistrationFailureKind.None, null);
        }
        else if (!IsBound || ActiveTriggerDescription is not null)
        {
            boundCanonical = null;
        }
        ShortcutsChanged?.Invoke(shortcuts);
    }

    void SetRegistrationState(PortalRegistrationFailureKind failureKind, string? error)
    {
        var kindChanged = FailureKind != failureKind;
        var errorChanged = !string.Equals(RegistrationError, error, StringComparison.Ordinal);
        if (!kindChanged && !errorChanged)
            return;

        FailureKind = failureKind;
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
        transport.ShortcutDeactivated -= OnTransportShortcutDeactivated;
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

    internal sealed class DbusXdgGlobalShortcutsTransport : IXdgGlobalShortcutsTransport
    {
        static readonly TimeSpan ShortCallTimeout = TimeSpan.FromSeconds(5);

        readonly Func<CancellationToken, Task<IXdgPortalDbusChannel?>> channelFactory;
        readonly Func<bool> isLinux;
        readonly SemaphoreSlim connGate = new(1, 1);
        IXdgPortalDbusChannel? channel;
        uint portalVersion;
        bool lastBindIncludedShortcutsMetadata;
        bool registryRegisteredOnConnection;
        bool registrySucceededOnConnection;
        bool disposed;

        public DbusXdgGlobalShortcutsTransport()
            : this(channelFactory: null, isLinuxOverride: null)
        {
        }

        internal DbusXdgGlobalShortcutsTransport(
            Func<CancellationToken, Task<IXdgPortalDbusChannel?>>? channelFactory = null,
            bool? isLinuxOverride = null)
        {
            this.channelFactory = channelFactory ?? CreateLiveChannelAsync;
            isLinux = isLinuxOverride is { } v ? () => v : OperatingSystem.IsLinux;
        }

        public uint PortalVersion => Volatile.Read(ref portalVersion);
        public bool LastBindIncludedShortcutsMetadata => Volatile.Read(ref lastBindIncludedShortcutsMetadata);

        public event Action<ObjectPath, string, string?>? ShortcutActivated;
        public event Action<ObjectPath, string>? ShortcutDeactivated;
        public event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;

        public async Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default)
        {
            if (disposed || !isLinux())
                return false;

            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
                return false;

            try
            {
                var hasOwner = await chan.NameHasOwnerAsync(PortalBusName, ct).ConfigureAwait(false);
                if (!hasOwner)
                    return false;

                var version = await chan.GetPortalGlobalShortcutsVersionAsync(ct).ConfigureAwait(false);
                if (version is >= 1)
                {
                    Volatile.Write(ref portalVersion, version.Value);
                    return true;
                }
                Volatile.Write(ref portalVersion, 0u);
                return false;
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

        public async Task EnsureAppRegisteredAsync(bool force = false, CancellationToken ct = default)
        {
            if (disposed || !isLinux())
                return;

            if (force)
                await ResetChannelIfUnregisteredAsync(ct).ConfigureAwait(false);

            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
                return;

            await EnsureRegistryRegisteredAsync(chan, force, ct).ConfigureAwait(false);
        }

        public async Task<ObjectPath?> CreateSessionAsync(
            string handleToken,
            string sessionHandleToken,
            CancellationToken ct = default)
        {
            if (string.Equals(handleToken, sessionHandleToken, StringComparison.Ordinal))
                throw new ArgumentException("handle_token and session_handle_token must be distinct.");

            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
                return null;

            await chan.EnsureSignalSubscriptionsAsync(
                (session, id, token) => ShortcutActivated?.Invoke(session, id, token),
                (session, id) => ShortcutDeactivated?.Invoke(session, id),
                (session, list) => ShortcutsChanged?.Invoke(session, list)).ConfigureAwait(false);

            await EnsureRegistryRegisteredAsync(chan, force: false, ct).ConfigureAwait(false);

            var response = await chan.CreateSessionRequestAsync(
                PortalBusName,
                PortalObjectPath,
                PortalGlobalShortcutsInterface,
                "CreateSession",
                "a{sv}",
                handleToken,
                sessionHandleToken,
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
            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
                return (2u, []);

            await chan.EnsureSignalSubscriptionsAsync(
                (session, id, token) => ShortcutActivated?.Invoke(session, id, token),
                (session, id) => ShortcutDeactivated?.Invoke(session, id),
                (session, list) => ShortcutsChanged?.Invoke(session, list)).ConfigureAwait(false);

            var response = await chan.ListShortcutsRequestAsync(
                PortalBusName,
                PortalObjectPath,
                PortalGlobalShortcutsInterface,
                "ListShortcuts",
                "oa{sv}",
                sessionHandle,
                handleToken,
                ShortCallTimeout,
                ct).ConfigureAwait(false);

            var hasShortcuts = response.Results.TryGetValue("shortcuts", out var val);
            var shortcuts = hasShortcuts
                ? ParseShortcuts(val)
                : [];
            return (response.Response, shortcuts);
        }

        public async Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
            ObjectPath sessionHandle,
            IReadOnlyList<PortalShortcutInfo> shortcuts,
            string parentWindow,
            string handleToken,
            CancellationToken ct = default)
        {
            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
            {
                Volatile.Write(ref lastBindIncludedShortcutsMetadata, false);
                return (2u, []);
            }

            await chan.EnsureSignalSubscriptionsAsync(
                (session, id, token) => ShortcutActivated?.Invoke(session, id, token),
                (session, id) => ShortcutDeactivated?.Invoke(session, id),
                (session, list) => ShortcutsChanged?.Invoke(session, list)).ConfigureAwait(false);

            // Interactive portal confirmation dialog: no 5s timeout, bound only by caller CancellationToken.
            var response = await chan.BindShortcutsRequestAsync(
                PortalBusName,
                PortalObjectPath,
                PortalGlobalShortcutsInterface,
                "BindShortcuts",
                "oa(sa{sv})sa{sv}",
                sessionHandle,
                shortcuts,
                parentWindow,
                handleToken,
                Timeout.InfiniteTimeSpan,
                ct).ConfigureAwait(false);

            var hasShortcuts = response.Results.TryGetValue("shortcuts", out var val);
            Volatile.Write(ref lastBindIncludedShortcutsMetadata, hasShortcuts);
            var bound = hasShortcuts
                ? ParseShortcuts(val)
                : [];
            return (response.Response, bound);
        }

        public async Task<bool> ConfigureShortcutsAsync(
            ObjectPath sessionHandle,
            string parentWindow,
            CancellationToken ct = default)
        {
            if (disposed || !isLinux())
                return false;

            var chan = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            if (chan is null)
                return false;

            await chan.EnsureSignalSubscriptionsAsync(
                (session, id, token) => ShortcutActivated?.Invoke(session, id, token),
                (session, id) => ShortcutDeactivated?.Invoke(session, id),
                (session, list) => ShortcutsChanged?.Invoke(session, list)).ConfigureAwait(false);

            try
            {
                await chan.ConfigureShortcutsAsync(
                    PortalBusName,
                    PortalObjectPath,
                    PortalGlobalShortcutsInterface,
                    "ConfigureShortcuts",
                    "osa{sv}",
                    sessionHandle,
                    parentWindow ?? "",
                    ct).ConfigureAwait(false);
                return true;
            }
            catch (DBusErrorReplyException ex) when (IsRegistryUnsupportedError(ex.ErrorName) ||
                string.Equals(ex.ErrorName, "org.freedesktop.portal.Error.NotSupported", StringComparison.Ordinal))
            {
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("opening the hotkey settings of the desktop failed", ex);
                return false;
            }
        }

        public async Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default)
        {
            var chan = channel;
            if (chan is null || disposed)
                return;

            try
            {
                await chan.CloseSessionAsync(
                    PortalBusName,
                    sessionHandle.ToString(),
                    PortalSessionInterface,
                    "Close",
                    ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        async Task ResetChannelIfUnregisteredAsync(CancellationToken ct)
        {
            await connGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (disposed || channel is null || registrySucceededOnConnection)
                    return;

                var stale = channel;
                channel = null;
                registryRegisteredOnConnection = false;
                registrySucceededOnConnection = false;
                try
                {
                    await stale.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                connGate.Release();
            }
        }

        async Task EnsureRegistryRegisteredAsync(IXdgPortalDbusChannel chan, bool force, CancellationToken ct)
        {
            await connGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (disposed || !ReferenceEquals(channel, chan))
                    return;

                if (!force && registryRegisteredOnConnection)
                    return;

                try
                {
                    await chan.CallRegistryRegisterAsync(
                        PortalBusName,
                        PortalObjectPath,
                        PortalRegistryInterface,
                        "Register",
                        "sa{sv}",
                        LinuxDesktopMetadata.AppId,
                        new Dictionary<string, VariantValue>(),
                        ct).ConfigureAwait(false);
                    registryRegisteredOnConnection = true;
                    registrySucceededOnConnection = true;
                }
                catch (DBusErrorReplyException ex) when (IsRegistryUnsupportedError(ex.ErrorName))
                {
                    // xdg-desktop-portal < 1.20 or environment without host.portal.Registry: proceed to CreateSession.
                    registryRegisteredOnConnection = true;
                    registrySucceededOnConnection = true;
                }
                catch (DBusErrorReplyException ex) when (IsAlreadyRegisteredError(ex))
                {
                    registryRegisteredOnConnection = true;
                }
                catch (DBusErrorReplyException ex) when (IsMissingDesktopIntegrationError(ex))
                {
                    throw;
                }
            }
            finally
            {
                connGate.Release();
            }
        }

        static bool IsRegistryUnsupportedError(string? errorName) =>
            errorName is "org.freedesktop.DBus.Error.UnknownInterface"
                or "org.freedesktop.DBus.Error.UnknownMethod"
                or "org.freedesktop.DBus.Error.UnknownObject"
                or "org.freedesktop.DBus.Error.ServiceUnknown";

        static bool IsAlreadyRegisteredError(DBusErrorReplyException ex)
        {
            if (ex.ErrorName is not ("org.freedesktop.portal.Error.Failed"
                or "org.freedesktop.portal.Error.InvalidArgument"
                or "org.freedesktop.DBus.Error.InvalidArgs"))
            {
                return false;
            }

            var text = $"{ex.ErrorMessage} {ex.Message}";
            return text.Contains("already", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("registered", StringComparison.OrdinalIgnoreCase);
        }

        async Task<IXdgPortalDbusChannel?> EnsureConnectedAsync(CancellationToken ct)
        {
            await connGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (disposed)
                    return null;

                if (channel is not null)
                    return channel;

                var created = await channelFactory(ct).ConfigureAwait(false);
                if (created is null)
                    return null;

                if (disposed)
                {
                    await created.DisposeAsync().ConfigureAwait(false);
                    return null;
                }

                channel = created;
                registryRegisteredOnConnection = false;
                registrySucceededOnConnection = false;
                return created;
            }
            finally
            {
                connGate.Release();
            }
        }

        static async Task<IXdgPortalDbusChannel?> CreateLiveChannelAsync(CancellationToken ct)
        {
            var address = DBusAddress.Session;
            if (string.IsNullOrWhiteSpace(address))
                return null;

            var conn = new DBusConnection(address);
            try
            {
                await conn.ConnectAsync().AsTask().WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);
                return new LiveDbusPortalChannel(conn);
            }
            catch (Exception ex)
            {
                Log.Warn("connecting to the session bus failed", ex);
                conn.Dispose();
                return null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed)
                return;
            disposed = true;

            await connGate.WaitAsync().ConfigureAwait(false);
            try
            {
                registryRegisteredOnConnection = false;
                if (channel is not null)
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                    channel = null;
                }
            }
            finally
            {
                connGate.Release();
                connGate.Dispose();
            }
        }

        sealed class LiveDbusPortalChannel(DBusConnection connection) : IXdgPortalDbusChannel
        {
            IDisposable? activatedSub;
            IDisposable? deactivatedSub;
            IDisposable? shortcutsChangedSub;

            public object ConnectionIdentity => connection;

            public async Task<bool> NameHasOwnerAsync(string name, CancellationToken ct)
            {
                MessageBuffer nameMsg;
                using (var nameWriter = connection.GetMessageWriter())
                {
                    nameWriter.WriteMethodCallHeader(
                        destination: DBusServiceName,
                        path: DBusObjectPath,
                        @interface: DBusInterface,
                        member: "NameHasOwner",
                        signature: "s",
                        flags: MessageFlags.None);
                    nameWriter.WriteString(name);
                    nameMsg = nameWriter.CreateMessage();
                }

                return await connection.CallMethodAsync(
                    nameMsg,
                    static (msg, _) => msg.GetBodyReader().ReadBool(),
                    null).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);
            }

            public async Task<uint?> GetPortalGlobalShortcutsVersionAsync(CancellationToken ct)
            {
                MessageBuffer propMsg;
                using (var propWriter = connection.GetMessageWriter())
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

                var versionVal = await connection.CallMethodAsync(
                    propMsg,
                    static (msg, _) => msg.GetBodyReader().ReadVariantValue(),
                    null).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);

                return versionVal.Type switch
                {
                    VariantValueType.UInt32 => versionVal.GetUInt32(),
                    VariantValueType.Int32 => (uint)Math.Max(0, versionVal.GetInt32()),
                    _ => 0u,
                };
            }

            public async Task CallRegistryRegisterAsync(
                string destination,
                string path,
                string @interface,
                string member,
                string signature,
                string appId,
                IReadOnlyDictionary<string, VariantValue> options,
                CancellationToken ct)
            {
                MessageBuffer regMsg;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: destination,
                        path: path,
                        @interface: @interface,
                        member: member,
                        signature: signature,
                        flags: MessageFlags.None);
                    writer.WriteString(appId);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>(options));
                    regMsg = writer.CreateMessage();
                }

                await connection.CallMethodAsync(regMsg).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);
            }

            public Task<(uint Response, Dictionary<string, VariantValue> Results)> CreateSessionRequestAsync(
                string destination,
                string path,
                string @interface,
                string member,
                string signature,
                string handleToken,
                string sessionHandleToken,
                TimeSpan responseTimeout,
                CancellationToken ct) =>
                InvokePortalRequestAsync(
                    handleToken,
                    () =>
                    {
                        using var writer = connection.GetMessageWriter();
                        writer.WriteMethodCallHeader(
                            destination: destination,
                            path: path,
                            @interface: @interface,
                            member: member,
                            signature: signature,
                            flags: MessageFlags.None);
                        writer.WriteDictionary(new Dictionary<string, VariantValue>
                        {
                            ["handle_token"] = VariantValue.String(handleToken),
                            ["session_handle_token"] = VariantValue.String(sessionHandleToken),
                        });
                        return writer.CreateMessage();
                    },
                    responseTimeout,
                    ct);

            public Task<(uint Response, Dictionary<string, VariantValue> Results)> ListShortcutsRequestAsync(
                string destination,
                string path,
                string @interface,
                string member,
                string signature,
                ObjectPath sessionHandle,
                string handleToken,
                TimeSpan responseTimeout,
                CancellationToken ct) =>
                InvokePortalRequestAsync(
                    handleToken,
                    () =>
                    {
                        using var writer = connection.GetMessageWriter();
                        writer.WriteMethodCallHeader(
                            destination: destination,
                            path: path,
                            @interface: @interface,
                            member: member,
                            signature: signature,
                            flags: MessageFlags.None);
                        writer.WriteObjectPath(sessionHandle);
                        writer.WriteDictionary(new Dictionary<string, VariantValue>
                        {
                            ["handle_token"] = VariantValue.String(handleToken),
                        });
                        return writer.CreateMessage();
                    },
                    responseTimeout,
                    ct);

            public Task<(uint Response, Dictionary<string, VariantValue> Results)> BindShortcutsRequestAsync(
                string destination,
                string path,
                string @interface,
                string member,
                string signature,
                ObjectPath sessionHandle,
                IReadOnlyList<PortalShortcutInfo> shortcuts,
                string parentWindow,
                string handleToken,
                TimeSpan responseTimeout,
                CancellationToken ct) =>
                InvokePortalRequestAsync(
                    handleToken,
                    () =>
                    {
                        using var writer = connection.GetMessageWriter();
                        writer.WriteMethodCallHeader(
                            destination: destination,
                            path: path,
                            @interface: @interface,
                            member: member,
                            signature: signature,
                            flags: MessageFlags.None);
                        writer.WriteObjectPath(sessionHandle);
                        var arr = writer.WriteArrayStart(DBusType.Struct);
                        foreach (var shortcut in shortcuts)
                        {
                            writer.WriteStructureStart();
                            writer.WriteString(shortcut.Id);
                            writer.WriteDictionary(new Dictionary<string, VariantValue>
                            {
                                ["description"] = VariantValue.String(shortcut.Description ?? ""),
                                ["preferred_trigger"] = VariantValue.String(shortcut.TriggerDescription ?? ""),
                            });
                        }
                        writer.WriteArrayEnd(arr);
                        writer.WriteString(parentWindow);
                        writer.WriteDictionary(new Dictionary<string, VariantValue>
                        {
                            ["handle_token"] = VariantValue.String(handleToken),
                        });
                        return writer.CreateMessage();
                    },
                    responseTimeout,
                    ct);

            public async Task CloseSessionAsync(
                string destination,
                string path,
                string @interface,
                string member,
                CancellationToken ct)
            {
                MessageBuffer closeMsg;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: destination,
                        path: path,
                        @interface: @interface,
                        member: member,
                        signature: null,
                        flags: MessageFlags.None);
                    closeMsg = writer.CreateMessage();
                }

                await connection.CallMethodAsync(closeMsg).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }

            public async Task ConfigureShortcutsAsync(
                string destination,
                string path,
                string @interface,
                string member,
                string signature,
                ObjectPath sessionHandle,
                string parentWindow,
                CancellationToken ct)
            {
                MessageBuffer configMsg;
                using (var writer = connection.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: destination,
                        path: path,
                        @interface: @interface,
                        member: member,
                        signature: signature,
                        flags: MessageFlags.None);
                    writer.WriteObjectPath(sessionHandle);
                    writer.WriteString(parentWindow);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>());
                    configMsg = writer.CreateMessage();
                }

                await connection.CallMethodAsync(configMsg).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);
            }

            async Task<(uint Response, Dictionary<string, VariantValue> Results)> InvokePortalRequestAsync(
                string handleToken,
                Func<MessageBuffer> createCallMessage,
                TimeSpan responseTimeout,
                CancellationToken ct)
            {
                var uniqueName = connection.UniqueName ?? "";
                var xdgSender = uniqueName.TrimStart(':').Replace('.', '_');
                var expectedXdgPath = $"/org/freedesktop/portal/desktop/request/{xdgSender}/{handleToken}";
                var expectedSanitizedPath = BuildRequestObjectPath(uniqueName, handleToken);
                string? returnedRequestPath = null;

                var tcs = new TaskCompletionSource<(uint Response, Dictionary<string, VariantValue> Results)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                var rule = new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = PortalBusName,
                    Interface = PortalRequestInterface,
                    Member = "Response",
                };

                // Subscribe BEFORE invoking the portal method to avoid missing fast Response signals.
                using var sub = await connection.AddMatchAsync(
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

                var callMsg = createCallMessage();

                var reqPath = await connection.CallMethodAsync(
                    callMsg,
                    static (msg, _) => msg.GetBodyReader().ReadObjectPathAsString(),
                    null).WaitAsync(ShortCallTimeout, ct).ConfigureAwait(false);

                Volatile.Write(ref returnedRequestPath, reqPath);

                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                if (responseTimeout == Timeout.InfiniteTimeSpan)
                    return await tcs.Task.ConfigureAwait(false);

                return await tcs.Task.WaitAsync(responseTimeout, ct).ConfigureAwait(false);
            }

            public async Task EnsureSignalSubscriptionsAsync(
                Action<ObjectPath, string, string?> onShortcutActivated,
                Action<ObjectPath, string> onShortcutDeactivated,
                Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>> onShortcutsChanged)
            {
                if (activatedSub is null)
                {
                    activatedSub = await connection.WatchSignalAsync(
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
                                    onShortcutActivated(session, id, token);
                                }
                            }
                            catch (Exception)
                            {
                            }
                        },
                        ObserverFlags.None,
                        emitOnCapturedContext: false).ConfigureAwait(false);
                }

                if (deactivatedSub is null)
                {
                    deactivatedSub = await connection.WatchSignalAsync(
                        sender: PortalBusName,
                        path: PortalObjectPath,
                        @interface: PortalGlobalShortcutsInterface,
                        signal: "Deactivated",
                        static (Message msg, object? _) =>
                        {
                            var reader = msg.GetBodyReader();
                            var session = reader.ReadObjectPath();
                            var id = reader.ReadString();
                            return (session, id);
                        },
                        notification =>
                        {
                            try
                            {
                                if (notification.HasValue)
                                {
                                    var (session, id) = notification.Value;
                                    onShortcutDeactivated(session, id);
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
                    shortcutsChangedSub = await connection.WatchSignalAsync(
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
                                    onShortcutsChanged(session, list);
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

            public ValueTask DisposeAsync()
            {
                activatedSub?.Dispose();
                activatedSub = null;
                deactivatedSub?.Dispose();
                deactivatedSub = null;
                shortcutsChangedSub?.Dispose();
                shortcutsChangedSub = null;
                connection.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    internal sealed class GnomeGSettingsGlobalShortcutsRebinder : ILinuxGnomeGlobalShortcutsRebinder
    {
        const string AppSchema = "org.gnome.settings-daemon.global-shortcuts.application";
        const string ShortcutsPathPrefix = "/org/gnome/settings-daemon/global-shortcuts/";

        readonly Func<string, string?> getEnv;

        public GnomeGSettingsGlobalShortcutsRebinder(Func<string, string?>? getEnv = null)
        {
            this.getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        }

        internal static bool IsGnomeDesktopEnvironment(Func<string, string?>? getEnv = null)
        {
            var env = getEnv ?? Environment.GetEnvironmentVariable;
            return ContainsGnomeToken(env("XDG_CURRENT_DESKTOP")) ||
                   ContainsGnomeToken(env("XDG_SESSION_DESKTOP")) ||
                   ContainsGnomeToken(env("DESKTOP_SESSION"));
        }

        static bool ContainsGnomeToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            foreach (var part in value.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Contains("GNOME", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        static string BuildRelocatableSchema(string appId) =>
            $"{AppSchema}:{ShortcutsPathPrefix}{appId}/";

        public async Task<string?> TryUpdateExistingShortcutAsync(
            string appId,
            string shortcutId,
            string gtkAccelerator,
            CancellationToken ct)
        {
            if (!OperatingSystem.IsLinux() ||
                !IsGnomeDesktopEnvironment(getEnv) ||
                string.IsNullOrWhiteSpace(appId) ||
                string.IsNullOrWhiteSpace(shortcutId) ||
                string.IsNullOrWhiteSpace(gtkAccelerator))
            {
                return null;
            }

            var schema = BuildRelocatableSchema(appId);
            var (getOk, currentValue) = await RunGSettingsAsync(["get", schema, "shortcuts"], ct).ConfigureAwait(false);
            if (!getOk || string.IsNullOrWhiteSpace(currentValue))
                return null;

            if (!TryRewriteShortcutsGVariant(currentValue, shortcutId, gtkAccelerator, out var updatedValue))
                return null;

            var (setOk, _) = await RunGSettingsAsync(["set", schema, "shortcuts", updatedValue], ct).ConfigureAwait(false);
            return setOk ? currentValue : null;
        }

        public async Task TryRestoreShortcutsAsync(
            string appId,
            string originalGVariant,
            CancellationToken ct)
        {
            if (!OperatingSystem.IsLinux() ||
                string.IsNullOrWhiteSpace(appId) ||
                string.IsNullOrWhiteSpace(originalGVariant))
            {
                return;
            }

            var schema = BuildRelocatableSchema(appId);
            _ = await RunGSettingsAsync(["set", schema, "shortcuts", originalGVariant], ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Rewrites the <c>'shortcuts'</c> accelerator array for an existing <paramref name="shortcutId"/> entry
        /// in GNOME's GVariant <c>a(sa{sv})</c> text representation. Returns <see langword="false"/> if the
        /// shortcut ID is not already present (so first-time GNOME authorization is never bypassed).
        /// </summary>
        internal static bool TryRewriteShortcutsGVariant(
            string currentValue,
            string shortcutId,
            string gtkAccelerator,
            out string updatedValue)
        {
            updatedValue = "";
            if (string.IsNullOrWhiteSpace(currentValue) ||
                string.IsNullOrWhiteSpace(shortcutId) ||
                string.IsNullOrWhiteSpace(gtkAccelerator))
            {
                return false;
            }

            var trimmed = currentValue.Trim();
            var listStart = trimmed.IndexOf('[');
            var listEnd = trimmed.LastIndexOf(']');
            if (listStart < 0 || listEnd <= listStart)
                return false;

            var escapedAccel = EscapeGVariantSingleQuoted(gtkAccelerator);
            var replacementVariant = $"<['{escapedAccel}']>";

            var pos = listStart + 1;
            while (pos < listEnd)
            {
                pos = SkipWhitespaceAndCommas(trimmed, pos, listEnd);
                if (pos >= listEnd)
                    break;

                if (trimmed[pos] != '(')
                    return false;

                var tupleEnd = FindMatchingDelimiter(trimmed, pos, listEnd, '(', ')');
                if (tupleEnd < 0)
                    return false;

                var inner = SkipWhitespace(trimmed, pos + 1, tupleEnd);
                if (!TryReadGVariantString(trimmed, inner, tupleEnd, out var entryId, out var afterId))
                    return false;

                if (string.Equals(entryId, shortcutId, StringComparison.Ordinal))
                {
                    var dictStart = SkipWhitespaceAndCommas(trimmed, afterId, tupleEnd);
                    if (dictStart >= tupleEnd || trimmed[dictStart] != '{')
                        return false;

                    var dictEnd = FindMatchingDelimiter(trimmed, dictStart, tupleEnd, '{', '}');
                    if (dictEnd < 0)
                        return false;

                    if (TryFindDictValueSpan(trimmed, dictStart + 1, dictEnd, "shortcuts", out var valStart, out var valEnd))
                    {
                        updatedValue = string.Concat(
                            trimmed.AsSpan(0, valStart),
                            replacementVariant,
                            trimmed.AsSpan(valEnd));
                        return true;
                    }

                    var hasAnyEntry = SkipWhitespace(trimmed, dictStart + 1, dictEnd) < dictEnd;
                    var insertion = hasAnyEntry
                        ? $", 'shortcuts': {replacementVariant}"
                        : $"'shortcuts': {replacementVariant}";
                    updatedValue = string.Concat(
                        trimmed.AsSpan(0, dictEnd),
                        insertion,
                        trimmed.AsSpan(dictEnd));
                    return true;
                }

                pos = tupleEnd + 1;
            }

            return false;
        }

        static bool TryFindDictValueSpan(
            string text,
            int start,
            int end,
            string targetKey,
            out int valueStart,
            out int valueEnd)
        {
            valueStart = -1;
            valueEnd = -1;
            var pos = start;
            while (pos < end)
            {
                pos = SkipWhitespaceAndCommas(text, pos, end);
                if (pos >= end)
                    break;

                if (!TryReadGVariantString(text, pos, end, out var key, out var afterKey))
                    return false;

                var colon = SkipWhitespace(text, afterKey, end);
                if (colon >= end || text[colon] != ':')
                    return false;

                var valStart = SkipWhitespace(text, colon + 1, end);
                var valEnd = FindGVariantEntryEnd(text, valStart, end);
                if (valEnd <= valStart)
                    return false;

                if (string.Equals(key, targetKey, StringComparison.Ordinal))
                {
                    valueStart = valStart;
                    valueEnd = valEnd;
                    return true;
                }

                pos = valEnd;
            }

            return false;
        }

        static int FindGVariantEntryEnd(string text, int start, int end)
        {
            var depthParen = 0;
            var depthBrace = 0;
            var depthBracket = 0;
            var depthAngle = 0;
            var quote = '\0';

            for (var i = start; i < end; i++)
            {
                var ch = text[i];
                if (quote != '\0')
                {
                    if (ch == '\\' && i + 1 < end)
                    {
                        i++;
                        continue;
                    }
                    if (ch == quote)
                        quote = '\0';
                    continue;
                }

                if (ch is '\'' or '"')
                {
                    quote = ch;
                    continue;
                }

                switch (ch)
                {
                    case '(': depthParen++; break;
                    case ')': if (depthParen > 0) depthParen--; break;
                    case '{': depthBrace++; break;
                    case '}': if (depthBrace > 0) depthBrace--; break;
                    case '[': depthBracket++; break;
                    case ']': if (depthBracket > 0) depthBracket--; break;
                    case '<': depthAngle++; break;
                    case '>': if (depthAngle > 0) depthAngle--; break;
                    case ',' when depthParen == 0 && depthBrace == 0 && depthBracket == 0 && depthAngle == 0:
                        return TrimTrailingWhitespace(text, start, i);
                }
            }

            return TrimTrailingWhitespace(text, start, end);
        }

        static int TrimTrailingWhitespace(string text, int start, int end)
        {
            var pos = end;
            while (pos > start && char.IsWhiteSpace(text[pos - 1]))
                pos--;
            return pos;
        }

        static int FindMatchingDelimiter(string text, int openIndex, int end, char open, char close)
        {
            var depth = 0;
            var quote = '\0';
            for (var i = openIndex; i < end; i++)
            {
                var ch = text[i];
                if (quote != '\0')
                {
                    if (ch == '\\' && i + 1 < end)
                    {
                        i++;
                        continue;
                    }
                    if (ch == quote)
                        quote = '\0';
                    continue;
                }

                if (ch is '\'' or '"')
                {
                    quote = ch;
                    continue;
                }

                if (ch == open)
                    depth++;
                else if (ch == close)
                {
                    depth--;
                    if (depth == 0)
                        return i;
                }
            }

            return -1;
        }

        static bool TryReadGVariantString(string text, int start, int end, out string value, out int nextPos)
        {
            value = "";
            nextPos = start;
            if (start >= end || text[start] is not ('\'' or '"'))
                return false;

            var quote = text[start];
            var sb = new StringBuilder();
            for (var i = start + 1; i < end; i++)
            {
                var ch = text[i];
                if (ch == '\\' && i + 1 < end)
                {
                    sb.Append(text[++i]);
                    continue;
                }

                if (ch == quote)
                {
                    value = sb.ToString();
                    nextPos = i + 1;
                    return true;
                }

                sb.Append(ch);
            }

            return false;
        }

        static int SkipWhitespace(string text, int pos, int end)
        {
            while (pos < end && char.IsWhiteSpace(text[pos]))
                pos++;
            return pos;
        }

        static int SkipWhitespaceAndCommas(string text, int pos, int end)
        {
            while (pos < end && (char.IsWhiteSpace(text[pos]) || text[pos] == ','))
                pos++;
            return pos;
        }

        static string EscapeGVariantSingleQuoted(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                 .Replace("'", "\\'", StringComparison.Ordinal);

        static async Task<(bool Ok, string Output)> RunGSettingsAsync(string[] args, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo("gsettings")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var arg in args)
                    psi.ArgumentList.Add(arg);

                using var proc = Process.Start(psi);
                if (proc is null)
                    return (false, "");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
                    if (ct.IsCancellationRequested)
                        throw;
                    return (false, "");
                }

                var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                _ = await stderrTask.ConfigureAwait(false);
                return (proc.ExitCode == 0, stdout);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return (false, "");
            }
        }
    }
}
