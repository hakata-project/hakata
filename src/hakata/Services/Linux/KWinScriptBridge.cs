using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>Pending window command consumed by <c>integrations/kwin-script/contents/code/main.js</c>.</summary>
internal readonly record struct KWinBridgeCommand(string Action, string Title, int X, int Y)
{
    public static readonly KWinBridgeCommand Empty = new("", "", 0, 0);
}

/// <summary>Raw D-Bus transport for <see cref="KWinScriptBridge"/>. Throws on any failure.</summary>
internal interface IKWinScriptingTransport : IDisposable
{
    Task<bool> NameHasOwnerAsync(CancellationToken ct);
    Task EnsureHostRegisteredAsync(Func<KWinBridgeCommand> takeCommand, Action<bool> reportResult, CancellationToken ct);
    Task<int> LoadScriptAsync(string filePath, string pluginName, CancellationToken ct);
    Task RunScriptAsync(int scriptId, CancellationToken ct);
    Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct);
}

/// <summary>
/// KDE Plasma 6 (KWin Wayland) window bridge backed by the standalone KPackage script in
/// <c>integrations/kwin-script</c>. Never embeds JavaScript in C# and never creates temp script files.
/// Only handles always-on-top (<c>keepAbove</c>) and pointer-relative placement; clipboard/double-copy
/// uses Wayland data-control on KWin, and auto-paste uses <c>org.freedesktop.portal.RemoteDesktop</c>.
/// </summary>
internal sealed class KWinScriptBridge(
    Func<IKWinScriptingTransport> transportFactory,
    Func<bool> isNativeWayland,
    Func<string, string?>? getEnv = null,
    Func<string?>? resolveScriptPath = null,
    Func<DateTime>? utcNow = null) : IHakataShellBridge
{
    internal const string ScriptPackageId = "hakata-kwin-bridge";
    internal static readonly TimeSpan UnavailableCacheDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    // The script reports whether it found Hakata's window and applied the command.
    internal static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(1);

    readonly Func<string, string?> env = getEnv ?? Environment.GetEnvironmentVariable;
    readonly Func<DateTime> now = utcNow ?? (static () => DateTime.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);
    IKWinScriptingTransport? transport;
    DateTime unavailableUntil = DateTime.MinValue;
    KWinBridgeCommand pendingCommand = KWinBridgeCommand.Empty;
    TaskCompletionSource<bool>? pendingResult;
    int scriptCounter;

    internal static bool IsKdeDesktop(Func<string, string?>? getEnv = null)
    {
        var read = getEnv ?? Environment.GetEnvironmentVariable;
        return ContainsKdeToken(read("XDG_CURRENT_DESKTOP")) ||
               ContainsKdeToken(read("XDG_SESSION_DESKTOP")) ||
               ContainsKdeToken(read("DESKTOP_SESSION"));
    }

    internal static string? FindInstalledScriptPath(Func<string, string?>? getEnv = null)
    {
        var read = getEnv ?? Environment.GetEnvironmentVariable;
        var dataHome = read("XDG_DATA_HOME")?.Trim();
        if (string.IsNullOrWhiteSpace(dataHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                dataHome = Path.Combine(home, ".local", "share");
        }

        if (!string.IsNullOrWhiteSpace(dataHome))
        {
            var userPath = Path.Combine(dataHome, "kwin", "scripts", ScriptPackageId, "contents", "code", "main.js");
            if (File.Exists(userPath))
                return userPath;
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "integrations", "kwin-script", "contents", "code", "main.js");
        return File.Exists(bundled) ? bundled : null;
    }

    static bool ContainsKdeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        foreach (var part in value.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("KDE", StringComparison.OrdinalIgnoreCase) ||
                part.Contains("plasma", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    string? GetScriptPath() => resolveScriptPath is not null ? resolveScriptPath() : FindInstalledScriptPath(env);

    bool IsEligible(out string? scriptPath)
    {
        scriptPath = null;
        try
        {
            if (!isNativeWayland() || !IsKdeDesktop(env))
                return false;
            scriptPath = GetScriptPath();
            return !string.IsNullOrWhiteSpace(scriptPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal KWinBridgeCommand TakePendingCommand()
    {
        var cmd = pendingCommand;
        pendingCommand = KWinBridgeCommand.Empty;
        return cmd;
    }

    internal void ReportResult(bool ok) => Volatile.Read(ref pendingResult)?.TrySetResult(ok);

    public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default) =>
        DispatchCommandAsync(new KWinBridgeCommand(above ? "pin" : "unpin", title ?? "", 0, 0), ct);

    public Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default) =>
        Task.FromResult<(int X, int Y)?>(null);

    public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default) =>
        DispatchCommandAsync(new KWinBridgeCommand("move", title ?? "", x, y), ct);

    public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default) =>
        DispatchCommandAsync(new KWinBridgeCommand("place", title ?? "", dx, dy), ct);

    public Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task<bool> SendPasteAsync(CancellationToken ct = default) =>
        Task.FromResult(false);

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!IsEligible(out _) || now() < unavailableUntil)
            return false;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }

        try
        {
            if (now() < unavailableUntil)
                return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeout);

            transport ??= transportFactory();
            var hasOwner = await transport.NameHasOwnerAsync(timeout.Token).ConfigureAwait(false);
            if (!hasOwner)
                unavailableUntil = now() + UnavailableCacheDuration;
            return hasOwner;
        }
        catch (Exception)
        {
            unavailableUntil = now() + UnavailableCacheDuration;
            DisposeTransportLocked();
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    public IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null) =>
        NoOpDisposable.Instance;

    async Task<bool> DispatchCommandAsync(KWinBridgeCommand command, CancellationToken ct)
    {
        if (!IsEligible(out var scriptPath) || scriptPath is null || now() < unavailableUntil)
            return false;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }

        string? pluginName = null;
        var loaded = false;
        try
        {
            if (now() < unavailableUntil)
                return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeout);

            transport ??= transportFactory();
            if (!await transport.NameHasOwnerAsync(timeout.Token).ConfigureAwait(false))
            {
                unavailableUntil = now() + UnavailableCacheDuration;
                return false;
            }

            await transport.EnsureHostRegisteredAsync(TakePendingCommand, ReportResult, timeout.Token).ConfigureAwait(false);

            pendingCommand = command;
            var id = Interlocked.Increment(ref scriptCounter);
            pluginName = $"hakata_kwin_{Environment.ProcessId}_{id}";

            var scriptId = await transport.LoadScriptAsync(scriptPath, pluginName, timeout.Token).ConfigureAwait(false);
            if (scriptId < 0)
            {
                pendingCommand = KWinBridgeCommand.Empty;
                return false;
            }

            loaded = true;
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref pendingResult, result);
            await transport.RunScriptAsync(scriptId, timeout.Token).ConfigureAwait(false);

            // The script answers asynchronously (callDBus); false = Hakata's window was not found (yet).
            try
            {
                return await result.Task.WaitAsync(ResultTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
        catch (Exception)
        {
            pendingCommand = KWinBridgeCommand.Empty;
            unavailableUntil = now() + UnavailableCacheDuration;
            DisposeTransportLocked();
            return false;
        }
        finally
        {
            Volatile.Write(ref pendingResult, null);
            if (loaded && pluginName is not null && transport is not null)
            {
                try
                {
                    using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    _ = await transport.UnloadScriptAsync(pluginName, cleanupTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort unload.
                }
            }

            gate.Release();
        }
    }

    void DisposeTransportLocked()
    {
        try { transport?.Dispose(); }
        catch (Exception) { }
        transport = null;
    }

    sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>Live <c>Tmds.DBus.Protocol</c> transport for <c>org.kde.KWin /Scripting</c> and <c>io.github.regularentropy.Hakata.KWinHost</c>.</summary>
internal sealed class LiveKWinScriptingTransport : IKWinScriptingTransport
{
    const string KWinBusName = "org.kde.KWin";
    const string ScriptingPath = "/Scripting";
    const string ScriptingInterface = "org.kde.kwin.Scripting";
    const string ScriptInterface = "org.kde.kwin.Script";

    const string HostBusName = "io.github.regularentropy.Hakata.KWinHost";
    const string HostObjectPath = "/io/github/regularentropy/Hakata/KWinHost";
    const string HostInterface = "io.github.regularentropy.Hakata.KWinHost";

    DBusConnection? connection;
    bool hostRegistered;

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
        hostRegistered = false;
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
            writer.WriteString(KWinBusName);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task EnsureHostRegisteredAsync(Func<KWinBridgeCommand> takeCommand, Action<bool> reportResult, CancellationToken ct)
    {
        if (hostRegistered)
            return;

        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        conn.AddMethodHandler(new KWinHostMethodHandler(takeCommand, reportResult));
        await conn.RequestNameAsync(HostBusName, RequestNameOptions.None).WaitAsync(ct).ConfigureAwait(false);
        hostRegistered = true;
    }

    public async Task<int> LoadScriptAsync(string filePath, string pluginName, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(KWinBusName, ScriptingPath, ScriptingInterface, "loadScript", "ss", MessageFlags.None);
            writer.WriteString(filePath);
            writer.WriteString(pluginName);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadInt32(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task RunScriptAsync(int scriptId, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(KWinBusName, $"/Scripting/Script{scriptId}", ScriptInterface, "run", null, MessageFlags.None);
            msg = writer.CreateMessage();
        }
        await conn.CallMethodAsync(msg).WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(KWinBusName, ScriptingPath, ScriptingInterface, "unloadScript", "s", MessageFlags.None);
            writer.WriteString(pluginName);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadBool(), null)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        hostRegistered = false;
        connection?.Dispose();
        connection = null;
    }

    sealed class KWinHostMethodHandler(Func<KWinBridgeCommand> takeCommand, Action<bool> reportResult) : IPathMethodHandler
    {
        public string Path => HostObjectPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            if (string.Equals(req.InterfaceAsString, HostInterface, StringComparison.Ordinal) &&
                string.Equals(req.MemberAsString, "TakeCommand", StringComparison.Ordinal))
            {
                var cmd = takeCommand();
                using var writer = context.CreateReplyWriter("ssii");
                writer.WriteString(cmd.Action);
                writer.WriteString(cmd.Title);
                writer.WriteInt32(cmd.X);
                writer.WriteInt32(cmd.Y);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (string.Equals(req.InterfaceAsString, HostInterface, StringComparison.Ordinal) &&
                string.Equals(req.MemberAsString, "ReportResult", StringComparison.Ordinal))
            {
                var ok = req.GetBodyReader().ReadBool();
                reportResult(ok);
                using var writer = context.CreateReplyWriter(null);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }
    }
}
