using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>Pending window command consumed by <c>integrations/kwin-script/contents/code/main.js</c>.</summary>
/// <param name="Target">Window id for "activate" and "leave-toast", otherwise the title of a Hakata window.</param>
/// <param name="PluginName">Name under which the script is loaded: after "place" it stays loaded and unloads itself.</param>
internal readonly record struct KWinBridgeCommand(string Action, string Target, int X, int Y, string PluginName = "")
{
    public static readonly KWinBridgeCommand Empty = new("", "", 0, 0);
}

/// <summary>What the script reported back. The default value means that the command was not carried out.</summary>
internal readonly record struct KWinScriptAnswer(bool Succeeded, ShellWindow? ActiveWindow = null);

/// <summary>Raw D-Bus transport for <see cref="KWinScriptBridge"/>. Throws on any failure.</summary>
internal interface IKWinScriptingTransport : IDisposable
{
    Task<bool> NameHasOwnerAsync(CancellationToken ct);

    /// <summary>
    /// Makes this process the one the script talks to. The bus name is fixed in the script, so with two Hakata
    /// instances it is only held for the time of one command; waits while the other instance has it.
    /// </summary>
    Task AcquireHostAsync(
        Func<KWinBridgeCommand> takeCommand,
        Action<bool> reportResult,
        Action<string, bool, string> reportActiveWindow,
        CancellationToken ct);
    Task ReleaseHostAsync(CancellationToken ct);
    Task<int> LoadScriptAsync(string filePath, string pluginName, CancellationToken ct);
    Task RunScriptAsync(int scriptId, CancellationToken ct);

    /// <summary>Runs every loaded script that is not running yet.</summary>
    Task StartScriptsAsync(CancellationToken ct);
    Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct);

    /// <returns>Null when KWin does not say it.</returns>
    Task<Version?> GetVersionAsync(CancellationToken ct);

    /// <summary>Makes KWin read its settings again. It never answers this call.</summary>
    Task ReconfigureAsync(CancellationToken ct);
}

/// <summary>
/// KDE Plasma 6 (KWin Wayland) window bridge backed by the standalone KPackage script in
/// <c>integrations/kwin-script</c>. Never embeds JavaScript in C# and never creates temp script files.
/// Handles always-on-top (<c>keepAbove</c>), pointer-relative placement and the window focus; clipboard/double-copy
/// uses Wayland data-control on KWin, and auto-paste uses <c>org.freedesktop.portal.RemoteDesktop</c>.
/// </summary>
internal sealed class KWinScriptBridge(
    Func<IKWinScriptingTransport> transportFactory,
    Func<bool> isNativeWayland,
    Func<string, string?>? getEnv = null,
    Func<string?>? resolveScriptPath = null,
    Func<DateTime>? utcNow = null,
    KWinPopupRule? popupRule = null) : IHakataShellBridge
{
    internal static readonly TimeSpan UnavailableCacheDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    // The script reports whether it found Hakata's window and applied the command.
    internal static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(1);

    internal static readonly TimeSpan FocusRetryDelay = TimeSpan.FromMilliseconds(80);
    internal const int FocusAttempts = 4;

    readonly Func<string, string?> env = getEnv ?? Environment.GetEnvironmentVariable;
    readonly Func<DateTime> now = utcNow ?? (static () => DateTime.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);
    IKWinScriptingTransport? transport;
    DateTime unavailableUntil = DateTime.MinValue;
    KWinBridgeCommand pendingCommand = KWinBridgeCommand.Empty;
    TaskCompletionSource<KWinScriptAnswer>? pendingAnswer;
    int scriptCounter;
    bool wasRuleChecked;
    volatile bool isCommandTaken;

    internal static bool IsKdeDesktop(Func<string, string?>? getEnv = null)
    {
        var read = getEnv ?? Environment.GetEnvironmentVariable;
        return ContainsKdeToken(read("XDG_CURRENT_DESKTOP")) ||
               ContainsKdeToken(read("XDG_SESSION_DESKTOP")) ||
               ContainsKdeToken(read("DESKTOP_SESSION"));
    }

    /// <summary>The script shipped with this build, or null.</summary>
    internal static string? FindScriptPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "integrations", "kwin-script", "contents", "code", "main.js");
        return File.Exists(path) ? path : null;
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

    string? GetScriptPath() => resolveScriptPath is not null ? resolveScriptPath() : FindScriptPath();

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
        isCommandTaken = true;
        return cmd;
    }

    internal void ReportResult(bool ok) =>
        Volatile.Read(ref pendingAnswer)?.TrySetResult(new KWinScriptAnswer(ok));

    /// <param name="windowId">First 16 hex digits of the window's UUID; empty when no window has focus.</param>
    internal void ReportActiveWindow(string windowId, bool isHakata, string appId)
    {
        _ = ulong.TryParse(windowId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id);
        var activeWindow = new ShellWindow(id, isHakata, appId);
        Volatile.Read(ref pendingAnswer)?.TrySetResult(new KWinScriptAnswer(Succeeded: true, activeWindow));
    }

    /// <summary>The script can move the focus, but only the RemoteDesktop portal can press keys on KDE.</summary>
    public bool PastesThroughPortal => true;

    public async Task<ShellWindow?> GetActiveWindowAsync(CancellationToken ct = default)
    {
        var answer = await RunCommandAsync(new KWinBridgeCommand("active", "", 0, 0), ct).ConfigureAwait(false);
        return answer.ActiveWindow;
    }

    public async Task<bool> FocusWindowAsync(ulong windowId, bool activateWindow, CancellationToken ct = default)
    {
        var action = activateWindow ? "activate" : "leave-toast";
        var command = new KWinBridgeCommand(action, windowId.ToString("x16", CultureInfo.InvariantCulture), 0, 0);

        // XWayland windows get the focus a moment after KWin was asked, so the first answer may come too early.
        for (var attempt = 1; attempt <= FocusAttempts; attempt++)
        {
            if (await DispatchCommandAsync(command, ct).ConfigureAwait(false))
                return true;
            if (attempt < FocusAttempts)
                await Task.Delay(FocusRetryDelay, ct).ConfigureAwait(false);
        }
        return false;
    }

    public Task<bool> ShowOverFullScreenAsync(string text, CancellationToken ct = default) =>
        DispatchCommandAsync(new KWinBridgeCommand("message", text, 0, 0), ct);

    public async Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default)
    {
        var command = new KWinBridgeCommand(above ? "pin" : "unpin", title ?? "", 0, 0);
        var isDone = await DispatchCommandAsync(command, ct).ConfigureAwait(false);
        if (isDone && above)
            await KeepAboveFullScreenAsync(ct).ConfigureAwait(false);
        return isDone;
    }

    /// <summary>"pin" alone leaves the popup below an active fullscreen window.</summary>
    async Task KeepAboveFullScreenAsync(CancellationToken ct)
    {
        if (popupRule is null || wasRuleChecked)
            return;

        Version? version = null;
        await CallKWinAsync(async (kwin, token) => version = await kwin.GetVersionAsync(token).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        if (version is null)
            return; // the settings differ between versions, a wrong guess could cost the user's own rules

        wasRuleChecked = true; // once is enough: without KDE's config tools it cannot work
        if (await popupRule.EnsureAsync(version, ct).ConfigureAwait(false))
            await CallKWinAsync(static (kwin, token) => kwin.ReconfigureAsync(token), ct).ConfigureAwait(false);
    }

    async Task CallKWinAsync(Func<IKWinScriptingTransport, CancellationToken, Task> call, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = new CancellationTokenSource(CallTimeout);
            transport ??= transportFactory();
            await call(transport, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("calling KWin failed", ex);
            DisposeTransportLocked();
        }
        finally
        {
            gate.Release();
        }
    }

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

            // Not linked to the caller's token: giving up would look like an outage.
            using var timeout = new CancellationTokenSource(CallTimeout);

            transport ??= transportFactory();
            var hasOwner = await transport.NameHasOwnerAsync(timeout.Token).ConfigureAwait(false);
            if (!hasOwner)
                unavailableUntil = now() + UnavailableCacheDuration;
            return hasOwner;
        }
        catch (Exception ex)
        {
            Log.Warn("KWin is not available", ex);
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
        var answer = await RunCommandAsync(command, ct).ConfigureAwait(false);
        return answer.Succeeded;
    }

    async Task<KWinScriptAnswer> RunCommandAsync(KWinBridgeCommand command, CancellationToken ct)
    {
        if (!IsEligible(out var scriptPath) || scriptPath is null || now() < unavailableUntil)
            return default;

        try { await gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return default; }

        // Do not make every hotkey press wait for a KWin that does not answer. But this one repeats while a translation
        // is running: when it fails, the paste that follows still gets its own try.
        var isRepeated = command.Action == "message";
        string? loadedPlugin = null;
        var failed = false;
        try
        {
            if (now() < unavailableUntil)
                return default;

            // Not linked to the caller's token: a command that was started is always finished, otherwise the script
            // would stay loaded in KWin and giving up would look like an outage.
            using var timeout = new CancellationTokenSource(CallTimeout);

            transport ??= transportFactory();
            if (!await transport.NameHasOwnerAsync(timeout.Token).ConfigureAwait(false))
            {
                unavailableUntil = now() + UnavailableCacheDuration;
                return default;
            }

            await transport.AcquireHostAsync(
                TakePendingCommand, ReportResult, ReportActiveWindow, timeout.Token).ConfigureAwait(false);

            var id = Interlocked.Increment(ref scriptCounter);
            var pluginName = $"hakata_kwin_{Environment.ProcessId}_{id}";
            isCommandTaken = false;
            pendingCommand = command with { PluginName = pluginName };

            loadedPlugin = pluginName; // also when the call fails: a slow KWin may still load it
            var scriptId = await transport.LoadScriptAsync(scriptPath, pluginName, timeout.Token).ConfigureAwait(false);
            if (scriptId < 0)
                return default;

            var answer = new TaskCompletionSource<KWinScriptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref pendingAnswer, answer);
            await RunLoadedScriptAsync(transport, scriptId, timeout.Token).ConfigureAwait(false);

            // The script answers asynchronously (callDBus); not succeeded = the window was not found (yet).
            try
            {
                var result = await answer.Task.WaitAsync(ResultTimeout, CancellationToken.None).ConfigureAwait(false);
                if (command.Action == "place" && result.Succeeded)
                    loadedPlugin = null; // follows the window from now on and unloads itself
                return result;
            }
            catch (TimeoutException)
            {
                if (!isRepeated)
                {
                    Log.Warn($"the KWin script did not answer to \"{command.Action}\"");
                    unavailableUntil = now() + UnavailableCacheDuration;
                }
                return default;
            }
        }
        catch (Exception ex)
        {
            if (!isRepeated)
            {
                Log.Warn($"the KWin script failed at \"{command.Action}\"", ex);
                unavailableUntil = now() + UnavailableCacheDuration;
            }
            failed = true;
            return default;
        }
        finally
        {
            pendingCommand = KWinBridgeCommand.Empty;
            Volatile.Write(ref pendingAnswer, null);
            var cleanedUp = await TryCleanUpAsync(loadedPlugin).ConfigureAwait(false);
            if (failed || !cleanedUp)
                DisposeTransportLocked();

            gate.Release();
        }
    }

    /// <summary>
    /// KWin numbers scripts by how many are loaded, so after one was unloaded the new one can get the number of a script
    /// that is still there. "run" then reaches that other script, and only "start" runs the new one.
    /// </summary>
    async Task RunLoadedScriptAsync(IKWinScriptingTransport kwin, int scriptId, CancellationToken ct)
    {
        await kwin.RunScriptAsync(scriptId, ct).ConfigureAwait(false);

        // The script asks for its command before KWin answers "run".
        if (!isCommandTaken)
            await kwin.StartScriptsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Unloads the script and lets another Hakata instance use the bus name.</summary>
    async Task<bool> TryCleanUpAsync(string? loadedPlugin)
    {
        if (transport is null)
            return true;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            if (loadedPlugin is not null)
                _ = await transport.UnloadScriptAsync(loadedPlugin, timeout.Token).ConfigureAwait(false);
            await transport.ReleaseHostAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false; // closing the connection releases the name too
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
internal sealed class LiveKWinScriptingTransport(string? busAddress = null) : IKWinScriptingTransport
{
    const string BusName = "org.freedesktop.DBus";
    const string BusPath = "/org/freedesktop/DBus";

    // Flag and replies of org.freedesktop.DBus.RequestName, see the D-Bus specification.
    const uint NameFlagDoNotQueue = 4;
    const uint NameReplyPrimaryOwner = 1;
    const uint NameReplyAlreadyOwner = 4;

    const string KWinBusName = "org.kde.KWin";
    const string ScriptingPath = "/Scripting";
    const string ScriptingInterface = "org.kde.kwin.Scripting";
    const string ScriptInterface = "org.kde.kwin.Script";

    const string HostBusName = "io.github.regularentropy.Hakata.KWinHost";
    const string HostObjectPath = "/io/github/regularentropy/Hakata/KWinHost";
    const string HostInterface = "io.github.regularentropy.Hakata.KWinHost";

    static readonly TimeSpan HostNameRetryDelay = TimeSpan.FromMilliseconds(40);

    DBusConnection? connection;
    bool handlerAdded;
    bool ownsHostName;

    async Task<DBusConnection> ConnectAsync(CancellationToken ct)
    {
        if (connection is { } existing)
            return existing;

        var addr = busAddress ?? DBusAddress.Session;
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

    /// <summary>All calls here only take strings.</summary>
    async Task<T> CallAsync<T>(
        string service, string path, string @interface, string member, string[] arguments,
        Func<Message, T> readReply, CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            var signature = arguments.Length == 0 ? null : new string('s', arguments.Length);
            writer.WriteMethodCallHeader(service, path, @interface, member, signature, MessageFlags.None);
            foreach (var argument in arguments)
                writer.WriteString(argument);
            msg = writer.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, (m, _) => readReply(m), null).WaitAsync(ct).ConfigureAwait(false);
    }

    Task<T> CallScriptingAsync<T>(string member, string[] arguments, Func<Message, T> readReply, CancellationToken ct) =>
        CallAsync(KWinBusName, ScriptingPath, ScriptingInterface, member, arguments, readReply, ct);

    public Task<bool> NameHasOwnerAsync(CancellationToken ct) =>
        CallAsync(BusName, BusPath, BusName, "NameHasOwner", [KWinBusName], static m => m.GetBodyReader().ReadBool(), ct);

    public async Task AcquireHostAsync(
        Func<KWinBridgeCommand> takeCommand,
        Action<bool> reportResult,
        Action<string, bool, string> reportActiveWindow,
        CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        if (!handlerAdded)
        {
            conn.AddMethodHandler(new KWinHostMethodHandler(takeCommand, reportResult, reportActiveWindow));
            handlerAdded = true;
        }

        // Another instance needs the name for one command only.
        while (!ownsHostName)
        {
            ownsHostName = await RequestHostNameAsync(conn, ct).ConfigureAwait(false);
            if (!ownsHostName)
                await Task.Delay(HostNameRetryDelay, ct).ConfigureAwait(false);
        }
    }

    public async Task ReleaseHostAsync(CancellationToken ct)
    {
        if (!ownsHostName || connection is null)
            return;

        await CallAsync(BusName, BusPath, BusName, "ReleaseName", [HostBusName], static _ => true, ct).ConfigureAwait(false);
        ownsHostName = false;
    }

    /// <summary>
    /// Asks the bus directly: once <c>DBusConnection.TryRequestNameAsync</c> has returned false, calling it again for the
    /// same name throws "already registered" (Tmds.DBus.Protocol 0.94.1).
    /// </summary>
    static async Task<bool> RequestHostNameAsync(DBusConnection conn, CancellationToken ct)
    {
        MessageBuffer msg;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, BusPath, BusName, "RequestName", "su", MessageFlags.None);
            writer.WriteString(HostBusName);
            writer.WriteUInt32(NameFlagDoNotQueue);
            msg = writer.CreateMessage();
        }
        var reply = await conn.CallMethodAsync(msg, static (m, _) => m.GetBodyReader().ReadUInt32(), null)
            .WaitAsync(ct).ConfigureAwait(false);
        return reply is NameReplyPrimaryOwner or NameReplyAlreadyOwner;
    }

    public Task<int> LoadScriptAsync(string filePath, string pluginName, CancellationToken ct) =>
        CallScriptingAsync("loadScript", [filePath, pluginName], static m => m.GetBodyReader().ReadInt32(), ct);

    public Task RunScriptAsync(int scriptId, CancellationToken ct) =>
        CallAsync(KWinBusName, $"/Scripting/Script{scriptId}", ScriptInterface, "run", [], static _ => true, ct);

    public Task StartScriptsAsync(CancellationToken ct) =>
        CallScriptingAsync("start", [], static _ => true, ct);

    public Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct) =>
        CallScriptingAsync("unloadScript", [pluginName], static m => m.GetBodyReader().ReadBool(), ct);

    public async Task<Version?> GetVersionAsync(CancellationToken ct)
    {
        var information = await CallAsync(
            KWinBusName, "/KWin", "org.kde.KWin", "supportInformation", [], static m => m.GetBodyReader().ReadString(), ct)
            .ConfigureAwait(false);

        const string label = "KWin version: ";
        foreach (var line in information.Split('\n'))
        {
            if (line.StartsWith(label, StringComparison.Ordinal))
                return Version.TryParse(line[label.Length..].Trim(), out var version) ? version : null;
        }
        return null;
    }

    public async Task ReconfigureAsync(CancellationToken ct)
    {
        var conn = await ConnectAsync(ct).ConfigureAwait(false);
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(KWinBusName, "/KWin", "org.kde.KWin", "reconfigure", null, MessageFlags.NoReplyExpected);
        conn.TrySendMessage(writer.CreateMessage());
    }

    public void Dispose()
    {
        handlerAdded = false;
        ownsHostName = false;
        connection?.Dispose();
        connection = null;
    }

    sealed class KWinHostMethodHandler(
        Func<KWinBridgeCommand> takeCommand,
        Action<bool> reportResult,
        Action<string, bool, string> reportActiveWindow) : IPathMethodHandler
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
                using var writer = context.CreateReplyWriter("ssiis");
                writer.WriteString(cmd.Action);
                writer.WriteString(cmd.Target);
                writer.WriteInt32(cmd.X);
                writer.WriteInt32(cmd.Y);
                writer.WriteString(cmd.PluginName);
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

            if (string.Equals(req.InterfaceAsString, HostInterface, StringComparison.Ordinal) &&
                string.Equals(req.MemberAsString, "ReportActiveWindow", StringComparison.Ordinal))
            {
                var reader = req.GetBodyReader();
                var windowId = reader.ReadString();
                var isHakata = reader.ReadBool();
                reportActiveWindow(windowId, isHakata, reader.ReadString());
                using var writer = context.CreateReplyWriter(null);
                context.Reply(writer.CreateMessage());
                return ValueTask.CompletedTask;
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }
    }
}
