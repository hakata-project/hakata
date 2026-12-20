using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Hakata.Infrastructure;

/// <summary>
/// Unix domain socket single-instance IPC for Linux (Wayland and X11): resolves a short,
/// user-private socket path under <c>$XDG_RUNTIME_DIR/hakata</c> (or <c>/tmp/hakata-&lt;euid&gt;</c>),
/// guards against symlink and <c>/tmp</c> squatting attacks, and exchanges bounded UTF-8 JSON
/// raise / quick-translate commands with optional <c>XDG_ACTIVATION_TOKEN</c>.
/// </summary>
internal static class LinuxInstanceIpc
{
    public const string RaiseCommand = "raise";
    public const string QuickTranslateCommand = "quick-translate";
    public const int MaxCommandBytes = 4096;
    public const int MaxSunPathBytes = 107;
    public const int DefaultConnectTimeoutMs = 500;
    const int MaxActivationTokenLength = 512;
    const int ClientReadTimeoutMs = 1000;

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [DllImport("libc")]
    static extern uint geteuid();

    sealed record IpcPayload(string? Command, string? ActivationToken);

    public static string ResolveSocketPath(
        string profileDir,
        Func<string, string?>? getEnv = null,
        Func<uint>? getEuidOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDir);

        var fileName = "inst" + Profiles.InstanceSuffix(profileDir) + ".sock";
        var baseDir = ResolveSocketBaseDir(fileName, getEnv, getEuidOverride);
        return JoinPath(baseDir, fileName);
    }

    public static bool TrySendCommand(
        string profileDir,
        string command,
        string? activationToken = null,
        int timeoutMs = DefaultConnectTimeoutMs,
        Func<string, string?>? getEnv = null,
        Func<uint>? getEuidOverride = null)
    {
        if (string.IsNullOrWhiteSpace(profileDir) || string.IsNullOrWhiteSpace(command))
            return false;

        string socketPath;
        try
        {
            socketPath = ResolveSocketPath(profileDir, getEnv, getEuidOverride);
        }
        catch (Exception)
        {
            return false;
        }

        return TrySendCommandToSocketPath(socketPath, command, activationToken, timeoutMs);
    }

    internal static bool TrySendCommandToSocketPath(
        string socketPath,
        string command,
        string? activationToken = null,
        int timeoutMs = DefaultConnectTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            return false;

        var normalizedCommand = NormalizeCommand(command);
        if (normalizedCommand is null)
            return false;

        var baseDir = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrWhiteSpace(baseDir) || !ValidateExistingSocketDirForClient(baseDir))
            return false;

        if (IsPathSymlink(socketPath) || Directory.Exists(socketPath) || !Path.Exists(socketPath))
            return false;

        var sanitizedToken = SanitizeActivationToken(activationToken);
        var payloadBytes = SerializePayloadLine(normalizedCommand, sanitizedToken);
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
        Action<string, string?> onCommand,
        out Server? server,
        Func<string, string?>? getEnv = null,
        Func<uint>? getEuidOverride = null,
        Action<string>? logDiagnostic = null)
    {
        server = null;
        ArgumentNullException.ThrowIfNull(onCommand);

        if (string.IsNullOrWhiteSpace(profileDir))
            return false;

        string socketPath;
        try
        {
            socketPath = ResolveSocketPath(profileDir, getEnv, getEuidOverride);
        }
        catch (Exception ex)
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: failed to resolve socket path: {ex.Message}");
            return false;
        }

        return TryStartServerAtSocketPath(socketPath, profileDir, onCommand, out server, logDiagnostic);
    }

    internal static bool TryStartServerAtSocketPath(
        string socketPath,
        string profileDir,
        Action<string, string?> onCommand,
        out Server? server,
        Action<string>? logDiagnostic = null)
    {
        server = null;
        ArgumentNullException.ThrowIfNull(onCommand);

        var baseDir = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrWhiteSpace(baseDir) || !EnsureTrustedSocketDirectory(baseDir, logDiagnostic))
            return false;

        if (IsPathSymlink(socketPath))
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: refusing to bind symbolic link socket path: {socketPath}");
            return false;
        }

        if (Directory.Exists(socketPath))
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: refusing to bind socket path occupied by directory: {socketPath}");
            return false;
        }

        if (Path.Exists(socketPath))
        {
            try
            {
                if (IsPathSymlink(socketPath))
                {
                    logDiagnostic?.Invoke($"LinuxInstanceIpc: refusing to unlink symbolic link socket path: {socketPath}");
                    return false;
                }
                File.Delete(socketPath);
            }
            catch (Exception ex)
            {
                logDiagnostic?.Invoke($"LinuxInstanceIpc: failed to unlink stale socket {socketPath}: {ex.Message}");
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

            server = new Server(profileDir, socketPath, listener, onCommand, logDiagnostic);
            server.Start();
            return true;
        }
        catch (Exception ex)
        {
            listener?.Dispose();
            if (!IsPathSymlink(socketPath))
                StoreFile.DeleteQuietly(socketPath);
            logDiagnostic?.Invoke($"LinuxInstanceIpc: failed to bind socket {socketPath}: {ex.Message}");
            return false;
        }
    }

    internal sealed class Server : IDisposable
    {
        readonly Socket listener;
        readonly Action<string, string?> onCommand;
        readonly Action<string>? logDiagnostic;
        readonly CancellationTokenSource cts = new();
        Task? acceptTask;
        int disposed;

        internal Server(
            string profileDir,
            string socketPath,
            Socket listener,
            Action<string, string?> onCommand,
            Action<string>? logDiagnostic)
        {
            ProfileDir = profileDir;
            SocketPath = socketPath;
            this.listener = listener;
            this.onCommand = onCommand;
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
                    logDiagnostic?.Invoke($"LinuxInstanceIpc: accept error: {ex.Message}");
                    break;
                }

                _ = HandleClientSafeAsync(client, token);
            }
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
                    logDiagnostic?.Invoke($"LinuxInstanceIpc: client handler error: {ex.Message}");
                }
            }
        }

        async Task HandleClientAsync(Socket client, CancellationToken token)
        {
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

            if (!TryParseCommand(buffer.AsSpan(0, messageLength), out var command, out var activationToken))
            {
                TrySendAck(client, "err\n"u8);
                return;
            }

            onCommand(command, activationToken);
            TrySendAck(client, "ok\n"u8);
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

            if (acceptTask is { IsCompleted: false } task)
                _ = task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
            else
                cts.Dispose();
        }
    }

    static bool TryParseCommand(ReadOnlySpan<byte> utf8Json, out string command, out string? activationToken)
    {
        command = "";
        activationToken = null;
        try
        {
            var payload = JsonSerializer.Deserialize<IpcPayload>(utf8Json, JsonOptions);
            var normalized = NormalizeCommand(payload?.Command);
            if (normalized is null)
                return false;

            command = normalized;
            activationToken = SanitizeActivationToken(payload?.ActivationToken);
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

    static string? SanitizeActivationToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var trimmed = token.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxActivationTokenLength)
            return null;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
                return null;
        }

        return trimmed;
    }

    static byte[] SerializePayloadLine(string command, string? activationToken)
    {
        var json = JsonSerializer.Serialize(new IpcPayload(command, activationToken), JsonOptions);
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

    static string ResolveSocketBaseDir(
        string socketFileName,
        Func<string, string?>? getEnv,
        Func<uint>? getEuidOverride)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var xdgRuntimeDir = getEnv("XDG_RUNTIME_DIR")?.Trim();
        if (!string.IsNullOrWhiteSpace(xdgRuntimeDir) && IsRootedPath(xdgRuntimeDir))
        {
            var candidateDir = JoinPath(xdgRuntimeDir, "hakata");
            var candidateSocket = JoinPath(candidateDir, socketFileName);
            if (Encoding.UTF8.GetByteCount(candidateSocket) <= MaxSunPathBytes &&
                IsRuntimeDirTrusted(xdgRuntimeDir))
            {
                return candidateDir;
            }
        }

        var uid = GetEffectiveUid(getEuidOverride);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var tempDir = Path.Combine(tempRoot, $"hakata-{uid}");
        if (OperatingSystem.IsLinux() &&
            Encoding.UTF8.GetByteCount(Path.Combine(tempDir, socketFileName)) > MaxSunPathBytes)
        {
            return $"/tmp/hakata-{uid}";
        }

        return tempDir;
    }

    static uint GetEffectiveUid(Func<uint>? getEuidOverride)
    {
        if (getEuidOverride is not null)
            return getEuidOverride();

        return OperatingSystem.IsLinux() ? geteuid() : 0u;
    }

    static bool IsRuntimeDirTrusted(string xdgRuntimeDir)
    {
        if (StoreFile.IsSymlinkOrHasSymlinkParent(xdgRuntimeDir))
            return false;

        if (!Directory.Exists(xdgRuntimeDir))
            return true;

        if (StoreFile.DirNotWritableByCurrentUser(xdgRuntimeDir))
            return false;

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(xdgRuntimeDir);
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

    static bool EnsureTrustedSocketDirectory(string baseDir, Action<string>? logDiagnostic)
    {
        if (StoreFile.IsSymlinkOrHasSymlinkParent(baseDir))
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: refusing symlinked socket directory: {baseDir}");
            return false;
        }

        try
        {
            StoreFile.EnsurePrivateDir(baseDir);
        }
        catch (Exception ex)
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: failed to prepare socket directory {baseDir}: {ex.Message}");
            return false;
        }

        if (StoreFile.IsSymlinkOrHasSymlinkParent(baseDir))
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: socket directory became symlink: {baseDir}");
            return false;
        }

        if (StoreFile.DirNotWritableByCurrentUser(baseDir))
        {
            logDiagnostic?.Invoke($"LinuxInstanceIpc: socket directory is not writable by current user: {baseDir}");
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(baseDir);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    logDiagnostic?.Invoke($"LinuxInstanceIpc: socket directory has group/world write permissions: {baseDir}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                logDiagnostic?.Invoke($"LinuxInstanceIpc: failed to inspect socket directory mode {baseDir}: {ex.Message}");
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

    static bool IsRootedPath(string path) =>
        path.StartsWith('/') || Path.IsPathRooted(path);

    static string JoinPath(string directory, string fileName)
    {
        if (directory.Contains('/') && !directory.Contains('\\'))
            return directory == "/" ? "/" + fileName : directory.TrimEnd('/') + "/" + fileName;

        return Path.Combine(directory, fileName);
    }
}
