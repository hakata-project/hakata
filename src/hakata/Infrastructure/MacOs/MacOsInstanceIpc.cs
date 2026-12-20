using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Hakata.Infrastructure;

/// <summary>
/// Unix domain socket single-instance IPC for macOS: resolves a socket path strictly within
/// <see cref="MaxSunPathBytes"/> (100 UTF-8 bytes), handles the macOS <c>/tmp</c> -&gt; <c>/private/tmp</c>
/// symlink safely while rejecting symlinks on the app socket directory and socket file, enforces
/// <c>0700</c>/<c>0600</c> permissions and <c>getpeereid</c> UID verification, and accepts only
/// <c>raise</c> and <c>quick-translate</c>.
/// </summary>
internal static class MacOsInstanceIpc
{
    public const string RaiseCommand = "raise";
    public const string QuickTranslateCommand = "quick-translate";
    public const int MaxCommandBytes = 4096;
    public const int MaxSunPathBytes = 100;
    public const int DefaultConnectTimeoutMs = 500;
    const int ClientReadTimeoutMs = 1000;

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    sealed record IpcPayload(string? Command);

    public static string ResolveSocketPath(
        string profileDir,
        Func<uint>? getEuidOverride = null,
        string? tempRootOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDir);

        var canonicalProfile = CanonicalizeMacOsPath(Profiles.CanonicalDir(profileDir));
        var directSocket = JoinPath(canonicalProfile, "ipc.sock");
        if (Encoding.UTF8.GetByteCount(directSocket) <= MaxSunPathBytes)
            return directSocket;

        var uid = getEuidOverride?.Invoke() ?? MacOsInterop.GetEffectiveUserId();
        var tmpRoot = ResolveTmpRoot(tempRootOverride);
        var hash12 = ProfileHash12(profileDir);
        return JoinPath(JoinPath(tmpRoot, $"hakata-{uid}"), $"{hash12}.sock");
    }

    internal static string ProfileHash12(string profileDir)
    {
        var canonical = CanonicalizeMacOsPath(Profiles.CanonicalDir(profileDir)).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    internal static string CanonicalizeMacOsPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        if (path.StartsWith("/tmp/", StringComparison.Ordinal))
            return "/private/tmp/" + path["/tmp/".Length..];
        if (string.Equals(path, "/tmp", StringComparison.Ordinal))
            return "/private/tmp";
        if (path.StartsWith("/var/", StringComparison.Ordinal))
            return "/private/var/" + path["/var/".Length..];
        if (string.Equals(path, "/var", StringComparison.Ordinal))
            return "/private/var";

        return path;
    }

    static string ResolveTmpRoot(string? tempRootOverride)
    {
        if (!string.IsNullOrWhiteSpace(tempRootOverride))
            return CanonicalizeMacOsPath(tempRootOverride.TrimEnd('/', '\\'));

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var target = Directory.ResolveLinkTarget("/tmp", returnFinalTarget: true);
                if (target is not null)
                    return target.FullName.TrimEnd('/');
            }
            catch (Exception)
            {
                // Fall back to canonical /private/tmp below.
            }

            return "/private/tmp";
        }

        return Path.TrimEndingDirectorySeparator(Path.GetTempPath());
    }

    public static bool TrySendCommand(
        string profileDir,
        string command,
        int timeoutMs = DefaultConnectTimeoutMs,
        Func<uint>? getEuidOverride = null,
        string? tempRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(profileDir) || string.IsNullOrWhiteSpace(command))
            return false;

        string socketPath;
        try
        {
            socketPath = ResolveSocketPath(profileDir, getEuidOverride, tempRootOverride);
        }
        catch (Exception)
        {
            return false;
        }

        return TrySendCommandToSocketPath(socketPath, command, timeoutMs);
    }

    internal static bool TrySendCommandToSocketPath(
        string socketPath,
        string command,
        int timeoutMs = DefaultConnectTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            return false;

        if (Encoding.UTF8.GetByteCount(socketPath) > MaxSunPathBytes)
            return false;

        var normalizedCommand = NormalizeCommand(command);
        if (normalizedCommand is null)
            return false;

        var baseDir = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrWhiteSpace(baseDir) || !ValidateExistingSocketDirForClient(baseDir))
            return false;

        if (IsPathSymlink(socketPath) || Directory.Exists(socketPath) || !Path.Exists(socketPath))
            return false;

        var payloadBytes = SerializePayloadLine(normalizedCommand);
        if (payloadBytes.Length > MaxCommandBytes)
            return false;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var effectiveTimeoutMs = Math.Max(50, timeoutMs);
            socket.SendTimeout = effectiveTimeoutMs;
            socket.ReceiveTimeout = effectiveTimeoutMs;

            using var cts = new CancellationTokenSource(effectiveTimeoutMs);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();

            SendAll(socket, payloadBytes);
            socket.Shutdown(SocketShutdown.Send);

            return TryReadAckOk(socket);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool TryStartServer(
        string profileDir,
        Action<string> onCommand,
        out Server? server,
        Func<uint>? getEuidOverride = null,
        string? tempRootOverride = null,
        Action<string>? logDiagnostic = null)
    {
        server = null;
        ArgumentNullException.ThrowIfNull(onCommand);

        if (string.IsNullOrWhiteSpace(profileDir))
            return false;

        string socketPath;
        try
        {
            socketPath = ResolveSocketPath(profileDir, getEuidOverride, tempRootOverride);
        }
        catch (Exception ex)
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: failed to resolve socket path: {ex.Message}");
            return false;
        }

        return TryStartServerAtSocketPath(socketPath, profileDir, onCommand, out server, logDiagnostic: logDiagnostic);
    }

    internal static bool TryStartServerAtSocketPath(
        string socketPath,
        string profileDir,
        Action<string> onCommand,
        out Server? server,
        Func<IntPtr, uint?>? getPeerUidOverride = null,
        Func<uint>? getExpectedUidOverride = null,
        Action<string>? logDiagnostic = null)
    {
        server = null;
        ArgumentNullException.ThrowIfNull(onCommand);

        if (Encoding.UTF8.GetByteCount(socketPath) > MaxSunPathBytes)
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: socket path exceeds {MaxSunPathBytes} UTF-8 bytes: {socketPath}");
            return false;
        }

        var baseDir = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrWhiteSpace(baseDir) || !EnsureTrustedSocketDirectory(baseDir, logDiagnostic))
            return false;

        if (IsPathSymlink(socketPath))
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: refusing to bind symbolic link socket path: {socketPath}");
            return false;
        }

        if (Directory.Exists(socketPath))
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: refusing to bind socket path occupied by directory: {socketPath}");
            return false;
        }

        if (Path.Exists(socketPath))
        {
            try
            {
                if (IsPathSymlink(socketPath))
                {
                    logDiagnostic?.Invoke($"MacOsInstanceIpc: refusing to unlink symbolic link socket path: {socketPath}");
                    return false;
                }
                File.Delete(socketPath);
            }
            catch (Exception ex)
            {
                logDiagnostic?.Invoke($"MacOsInstanceIpc: failed to unlink stale socket {socketPath}: {ex.Message}");
                return false;
            }
        }

        Socket? listener = null;
        try
        {
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            StoreFile.RestrictFile(socketPath);
            listener.Listen(8);

            server = new Server(
                profileDir,
                socketPath,
                listener,
                onCommand,
                getPeerUidOverride,
                getExpectedUidOverride,
                logDiagnostic);
            server.Start();
            return true;
        }
        catch (Exception ex)
        {
            listener?.Dispose();
            if (!IsPathSymlink(socketPath))
                StoreFile.DeleteQuietly(socketPath);
            logDiagnostic?.Invoke($"MacOsInstanceIpc: failed to bind socket {socketPath}: {ex.Message}");
            return false;
        }
    }

    internal sealed class Server : IDisposable
    {
        readonly Socket listener;
        readonly Action<string> onCommand;
        readonly Func<IntPtr, uint?>? getPeerUidOverride;
        readonly Func<uint>? getExpectedUidOverride;
        readonly Action<string>? logDiagnostic;
        readonly CancellationTokenSource cts = new();
        readonly Lock clientTasksLock = new();
        readonly HashSet<Task> activeClientTasks = [];
        Task? acceptTask;
        int disposed;

        internal Server(
            string profileDir,
            string socketPath,
            Socket listener,
            Action<string> onCommand,
            Func<IntPtr, uint?>? getPeerUidOverride,
            Func<uint>? getExpectedUidOverride,
            Action<string>? logDiagnostic)
        {
            ProfileDir = profileDir;
            SocketPath = socketPath;
            this.listener = listener;
            this.onCommand = onCommand;
            this.getPeerUidOverride = getPeerUidOverride;
            this.getExpectedUidOverride = getExpectedUidOverride;
            this.logDiagnostic = logDiagnostic;
        }

        public string ProfileDir { get; }
        public string SocketPath { get; }

        internal void Start()
        {
            var token = cts.Token;
            acceptTask = Task.Run(() => AcceptLoopAsync(token));
        }

        async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await listener.AcceptAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logDiagnostic?.Invoke($"MacOsInstanceIpc: accept error: {ex.Message}");
                    break;
                }

                var clientTask = HandleClientSafeAsync(client, token);
                TrackClientTask(clientTask);
            }
        }

        void TrackClientTask(Task task)
        {
            if (task.IsCompleted)
                return;

            lock (clientTasksLock)
            {
                if (Volatile.Read(ref disposed) == 0)
                    activeClientTasks.Add(task);
            }

            _ = task.ContinueWith(
                static (completed, state) =>
                {
                    var server = (Server)state!;
                    lock (server.clientTasksLock)
                        server.activeClientTasks.Remove(completed);
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        async Task HandleClientSafeAsync(Socket client, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    await HandleClientAsync(client, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logDiagnostic?.Invoke($"MacOsInstanceIpc: client handler error: {ex.Message}");
                }
            }
        }

        async Task HandleClientAsync(Socket client, CancellationToken token)
        {
            if (!IsPeerUidAuthorized(client))
            {
                TrySendAck(client, "err\n"u8);
                return;
            }

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            readCts.CancelAfter(ClientReadTimeoutMs);

            var buffer = new byte[MaxCommandBytes + 1];
            var totalRead = 0;
            var newlineIndex = -1;

            while (totalRead < buffer.Length)
            {
                var received = await client.ReceiveAsync(
                    buffer.AsMemory(totalRead, buffer.Length - totalRead),
                    SocketFlags.None,
                    readCts.Token).ConfigureAwait(false);

                if (received == 0)
                    break;

                var searchStart = totalRead;
                totalRead += received;
                var idx = Array.IndexOf(buffer, (byte)'\n', searchStart, received);
                if (idx >= 0)
                {
                    newlineIndex = idx;
                    break;
                }
            }

            if (newlineIndex > MaxCommandBytes || (newlineIndex < 0 && totalRead > MaxCommandBytes))
            {
                TrySendAck(client, "err\n"u8);
                return;
            }

            var messageLength = newlineIndex >= 0 ? newlineIndex : totalRead;
            if (messageLength == 0)
            {
                TrySendAck(client, "err\n"u8);
                return;
            }

            if (messageLength > 0 && buffer[messageLength - 1] == (byte)'\r')
                messageLength--;

            if (!TryParseCommand(buffer.AsSpan(0, messageLength), out var command))
            {
                TrySendAck(client, "err\n"u8);
                return;
            }

            onCommand(command);
            TrySendAck(client, "ok\n"u8);
        }

        bool IsPeerUidAuthorized(Socket client) =>
            TryVerifyPeerUid(client, getPeerUidOverride, getExpectedUidOverride);

        static bool TryVerifyPeerUid(
            Socket client,
            Func<IntPtr, uint?>? getPeerUidOverride,
            Func<uint>? getExpectedUidOverride)
        {
            var safeHandle = client.SafeHandle;
            var addedRef = false;
            try
            {
                safeHandle.DangerousAddRef(ref addedRef);
                var rawHandle = safeHandle.DangerousGetHandle();
                if (rawHandle == IntPtr.Zero)
                    return false;

                var expected = getExpectedUidOverride?.Invoke() ?? MacOsInterop.GetEffectiveUserId();
                if (getPeerUidOverride is not null)
                    return getPeerUidOverride(rawHandle) is { } overrideUid && overrideUid == expected;

                if (!OperatingSystem.IsMacOS())
                    return true;

                return MacOsInterop.TryGetPeerEffectiveUserId(rawHandle, out var peerUid) && peerUid == expected;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (addedRef)
                    safeHandle.DangerousRelease();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            try { cts.Cancel(); } catch (Exception) { }
            try { listener.Close(); } catch (Exception) { }
            try { listener.Dispose(); } catch (Exception) { }

            if (!IsPathSymlink(SocketPath))
                StoreFile.DeleteQuietly(SocketPath);

            List<Task> pending = [];
            if (acceptTask is { IsCompleted: false } accept)
                pending.Add(accept);

            lock (clientTasksLock)
            {
                foreach (var task in activeClientTasks)
                {
                    if (!task.IsCompleted)
                        pending.Add(task);
                }
            }

            if (pending.Count == 0)
            {
                cts.Dispose();
                return;
            }

            var allPending = Task.WhenAll(pending);
            try { allPending.Wait(TimeSpan.FromMilliseconds(500)); } catch (Exception) { }
            if (allPending.IsCompleted)
            {
                cts.Dispose();
            }
            else
            {
                _ = allPending.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    cts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    static bool TryParseCommand(ReadOnlySpan<byte> utf8Json, out string command)
    {
        command = "";
        try
        {
            var payload = JsonSerializer.Deserialize<IpcPayload>(utf8Json, JsonOptions);
            var normalized = NormalizeCommand(payload?.Command);
            if (normalized is null)
                return false;

            command = normalized;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static string? NormalizeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var trimmed = command.Trim();
        if (string.Equals(trimmed, RaiseCommand, StringComparison.OrdinalIgnoreCase))
            return RaiseCommand;
        if (string.Equals(trimmed, QuickTranslateCommand, StringComparison.OrdinalIgnoreCase))
            return QuickTranslateCommand;

        return null;
    }

    static byte[] SerializePayloadLine(string command)
    {
        var json = JsonSerializer.Serialize(new IpcPayload(command), JsonOptions);
        return Encoding.UTF8.GetBytes(json + "\n");
    }

    static void SendAll(Socket socket, byte[] data)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var sent = socket.Send(data, offset, data.Length - offset, SocketFlags.None);
            if (sent <= 0)
                throw new IOException("Socket closed while sending IPC command.");
            offset += sent;
        }
    }

    static bool TryReadAckOk(Socket socket)
    {
        var buffer = new byte[16];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = socket.Receive(buffer, total, buffer.Length - total, SocketFlags.None);
            if (n <= 0)
                break;
            total += n;
            if (Array.IndexOf(buffer, (byte)'\n', 0, total) >= 0)
                break;
        }

        var response = Encoding.UTF8.GetString(buffer, 0, total).Trim();
        return string.Equals(response, "ok", StringComparison.Ordinal);
    }

    static void TrySendAck(Socket socket, ReadOnlySpan<byte> bytes)
    {
        try
        {
            socket.Send(bytes, SocketFlags.None);
        }
        catch (Exception)
        {
            // Best-effort ack.
        }
    }

    static bool EnsureTrustedSocketDirectory(string baseDir, Action<string>? logDiagnostic)
    {
        if (StoreFile.IsSymlinkOrHasSymlinkParent(baseDir))
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: refusing symlinked socket directory: {baseDir}");
            return false;
        }

        try
        {
            StoreFile.EnsurePrivateDir(baseDir);
        }
        catch (Exception ex)
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: failed to prepare socket directory {baseDir}: {ex.Message}");
            return false;
        }

        if (StoreFile.IsSymlinkOrHasSymlinkParent(baseDir))
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: socket directory became symlink: {baseDir}");
            return false;
        }

        if (StoreFile.DirNotWritableByCurrentUser(baseDir))
        {
            logDiagnostic?.Invoke($"MacOsInstanceIpc: socket directory is not writable by current user: {baseDir}");
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(baseDir);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    logDiagnostic?.Invoke($"MacOsInstanceIpc: socket directory has group/world write permissions: {baseDir}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                logDiagnostic?.Invoke($"MacOsInstanceIpc: failed to inspect socket directory mode {baseDir}: {ex.Message}");
                return false;
            }
        }

        return true;
    }

    static bool ValidateExistingSocketDirForClient(string baseDir)
    {
        if (!Directory.Exists(baseDir))
            return false;
        if (StoreFile.IsSymlinkOrHasSymlinkParent(baseDir))
            return false;
        if (StoreFile.DirNotWritableByCurrentUser(baseDir))
            return false;

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(baseDir);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        return true;
    }

    static bool IsPathSymlink(string path)
    {
        if (!OperatingSystem.IsWindows() && StoreFile.IsSymlink(path))
            return true;

        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
                return true;

            return File.ResolveLinkTarget(path, returnFinalTarget: false) is not null;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    static string JoinPath(string directory, string fileName)
    {
        if (directory.Contains('/') && !directory.Contains('\\'))
            return directory == "/" ? "/" + fileName : directory.TrimEnd('/') + "/" + fileName;

        return Path.Combine(directory, fileName);
    }
}
