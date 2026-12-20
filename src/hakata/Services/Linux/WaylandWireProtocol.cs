using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hakata.Services;

/// <summary>Decoded 8-byte Wayland message header (host-endian object ID, size, and opcode).</summary>
public readonly record struct WaylandMessageHeader(uint ObjectId, ushort Opcode, ushort Size)
{
    public const int ByteSize = 8;
    public int PayloadSize => Size - ByteSize;
}

/// <summary>Decoded payload of a <c>wl_registry.global</c> event.</summary>
public readonly record struct WaylandRegistryGlobal(uint Name, string Interface, uint Version);

/// <summary>Result of reading raw bytes and optional ancillary <c>SCM_RIGHTS</c> file descriptors from a Wayland socket.</summary>
public readonly record struct WaylandReadResult(int BytesRead, int[] ReceivedFds);

/// <summary>Transport abstraction over a Wayland Unix domain socket and POSIX pipes for testability.</summary>
public interface IWaylandTransport : IAsyncDisposable, IDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(string socketPath, CancellationToken ct = default);
    ValueTask SendAsync(ReadOnlyMemory<byte> message, int? fdToSend = null, CancellationToken ct = default);
    ValueTask<WaylandReadResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default);
    bool TryCreatePipe(out int readFd, out int writeFd);
    ValueTask<byte[]?> ReadPipeBytesAsync(int readFd, int maxBytes, TimeSpan timeout, CancellationToken ct = default);
    ValueTask<bool> WritePipeBytesAndCloseAsync(int writeFd, ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken ct = default);
    void CloseFd(int fd);
}

/// <summary>
/// Original Wayland wire-format codec and POSIX <c>SCM_RIGHTS</c> Unix socket transport.
/// Implemented directly from the Wayland wire protocol specification without external bindings.
/// </summary>
public static class WaylandWireProtocol
{
    public const uint DisplayObjectId = 1;
    public const ushort DisplaySyncOpcode = 0;
    public const ushort DisplayGetRegistryOpcode = 1;
    public const ushort DisplayErrorEventOpcode = 0;
    public const ushort DisplayDeleteIdEventOpcode = 1;
    public const ushort CallbackDoneEventOpcode = 0;
    public const ushort RegistryBindOpcode = 0;
    public const ushort RegistryGlobalEventOpcode = 0;
    public const ushort RegistryGlobalRemoveEventOpcode = 1;

    public static int Align4(int length) => (length + 3) & ~3;

    public static uint Align4(uint length) => (length + 3u) & ~3u;

    public static uint ReadUInt32Host(ReadOnlySpan<byte> source) =>
        BitConverter.IsLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(source)
            : BinaryPrimitives.ReadUInt32BigEndian(source);

    public static int ReadInt32Host(ReadOnlySpan<byte> source) =>
        BitConverter.IsLittleEndian
            ? BinaryPrimitives.ReadInt32LittleEndian(source)
            : BinaryPrimitives.ReadInt32BigEndian(source);

    public static void WriteUInt32Host(Span<byte> destination, uint value)
    {
        if (BitConverter.IsLittleEndian)
            BinaryPrimitives.WriteUInt32LittleEndian(destination, value);
        else
            BinaryPrimitives.WriteUInt32BigEndian(destination, value);
    }

    public static void WriteInt32Host(Span<byte> destination, int value)
    {
        if (BitConverter.IsLittleEndian)
            BinaryPrimitives.WriteInt32LittleEndian(destination, value);
        else
            BinaryPrimitives.WriteInt32BigEndian(destination, value);
    }

    public static double FixedToDouble(int fixed24Dot8) => fixed24Dot8 / 256.0;

    public static int DoubleToFixed(double value) => (int)Math.Round(value * 256.0);

    public static bool TryReadHeader(ReadOnlySpan<byte> buffer, out WaylandMessageHeader header)
    {
        if (buffer.Length < WaylandMessageHeader.ByteSize)
        {
            header = default;
            return false;
        }

        var objectId = ReadUInt32Host(buffer);
        var sizeAndOpcode = ReadUInt32Host(buffer.Slice(4, 4));
        var size = (ushort)(sizeAndOpcode >> 16);
        var opcode = (ushort)(sizeAndOpcode & 0xFFFFu);

        if (size < WaylandMessageHeader.ByteSize || (size & 3) != 0)
        {
            header = default;
            return false;
        }

        header = new WaylandMessageHeader(objectId, opcode, size);
        return true;
    }

    public static void WriteHeader(Span<byte> destination, uint objectId, ushort opcode, ushort totalSize)
    {
        if (destination.Length < WaylandMessageHeader.ByteSize)
            throw new ArgumentException("Destination buffer is smaller than 8-byte Wayland header.", nameof(destination));
        if (totalSize < WaylandMessageHeader.ByteSize || (totalSize & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(totalSize), "Wayland message size must be >= 8 and 4-byte aligned.");

        WriteUInt32Host(destination, objectId);
        WriteUInt32Host(destination.Slice(4, 4), ((uint)totalSize << 16) | opcode);
    }

    public static int GetEncodedStringSize(string? value)
    {
        if (value is null)
            return 4;

        var utf8Bytes = Encoding.UTF8.GetByteCount(value);
        return 4 + Align4(utf8Bytes + 1);
    }

    public static int GetEncodedArraySize(int byteLength) =>
        4 + Align4(byteLength);

    public static byte[] BuildMessage(uint objectId, ushort opcode, Action<WaylandWireWriter>? writePayload = null)
    {
        var writer = new WaylandWireWriter();
        writer.ReserveHeader();
        writePayload?.Invoke(writer);
        return writer.Finish(objectId, opcode);
    }

    public static byte[] EncodeDisplaySync(uint callbackId) =>
        BuildMessage(DisplayObjectId, DisplaySyncOpcode, w => w.WriteUInt32(callbackId));

    public static byte[] EncodeDisplayGetRegistry(uint registryId) =>
        BuildMessage(DisplayObjectId, DisplayGetRegistryOpcode, w => w.WriteUInt32(registryId));

    public static byte[] EncodeRegistryBind(
        uint registryId,
        uint name,
        string interfaceName,
        uint version,
        uint newId)
    {
        ArgumentException.ThrowIfNullOrEmpty(interfaceName);
        return BuildMessage(registryId, RegistryBindOpcode, w =>
        {
            w.WriteUInt32(name);
            w.WriteString(interfaceName);
            w.WriteUInt32(version);
            w.WriteUInt32(newId);
        });
    }

    public static bool TryParseDisplayError(
        ReadOnlySpan<byte> payload,
        out uint objectId,
        out uint code,
        out string message)
    {
        var reader = new WaylandWireReader(payload);
        if (reader.TryReadUInt32(out objectId) &&
            reader.TryReadUInt32(out code) &&
            reader.TryReadString(out var msg))
        {
            message = msg ?? "";
            return true;
        }

        objectId = 0;
        code = 0;
        message = "";
        return false;
    }

    public static bool TryParseDisplayDeleteId(ReadOnlySpan<byte> payload, out uint id)
    {
        var reader = new WaylandWireReader(payload);
        return reader.TryReadUInt32(out id);
    }

    public static bool TryParseCallbackDone(ReadOnlySpan<byte> payload, out uint callbackData)
    {
        var reader = new WaylandWireReader(payload);
        return reader.TryReadUInt32(out callbackData);
    }

    public static bool TryParseRegistryGlobal(ReadOnlySpan<byte> payload, out WaylandRegistryGlobal global)
    {
        var reader = new WaylandWireReader(payload);
        if (reader.TryReadUInt32(out var name) &&
            reader.TryReadString(out var interfaceName) &&
            !string.IsNullOrEmpty(interfaceName) &&
            reader.TryReadUInt32(out var version))
        {
            global = new WaylandRegistryGlobal(name, interfaceName, version);
            return true;
        }

        global = default;
        return false;
    }

    public static bool TryParseRegistryGlobalRemove(ReadOnlySpan<byte> payload, out uint name)
    {
        var reader = new WaylandWireReader(payload);
        return reader.TryReadUInt32(out name);
    }
}

/// <summary>Sequential writer for 4-byte-aligned Wayland wire messages.</summary>
public sealed class WaylandWireWriter
{
    readonly List<byte> buffer = new(64);
    bool headerReserved;

    public int Length => buffer.Count;

    internal void ReserveHeader()
    {
        if (headerReserved)
            throw new InvalidOperationException("Header already reserved.");
        headerReserved = true;
        for (var i = 0; i < WaylandMessageHeader.ByteSize; i++)
            buffer.Add(0);
    }

    public void WriteUInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        WaylandWireProtocol.WriteUInt32Host(bytes, value);
        buffer.AddRange(bytes);
    }

    public void WriteInt32(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        WaylandWireProtocol.WriteInt32Host(bytes, value);
        buffer.AddRange(bytes);
    }

    public void WriteFixed(double value) =>
        WriteInt32(WaylandWireProtocol.DoubleToFixed(value));

    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteUInt32(0);
            return;
        }

        var utf8 = Encoding.UTF8.GetBytes(value);
        var lengthInclNul = checked((uint)(utf8.Length + 1));
        WriteUInt32(lengthInclNul);
        buffer.AddRange(utf8);
        buffer.Add(0);

        var pad = WaylandWireProtocol.Align4((int)lengthInclNul) - (int)lengthInclNul;
        for (var i = 0; i < pad; i++)
            buffer.Add(0);
    }

    public void WriteArray(ReadOnlySpan<byte> bytes)
    {
        WriteUInt32(checked((uint)bytes.Length));
        if (!bytes.IsEmpty)
            buffer.AddRange(bytes);

        var pad = WaylandWireProtocol.Align4(bytes.Length) - bytes.Length;
        for (var i = 0; i < pad; i++)
            buffer.Add(0);
    }

    public byte[] Finish(uint objectId, ushort opcode)
    {
        if (!headerReserved)
            throw new InvalidOperationException("ReserveHeader must be called before Finish.");
        if (buffer.Count > ushort.MaxValue || (buffer.Count & 3) != 0)
            throw new InvalidDataException($"Invalid Wayland message size: {buffer.Count}");

        var result = buffer.ToArray();
        WaylandWireProtocol.WriteHeader(result.AsSpan(0, WaylandMessageHeader.ByteSize), objectId, opcode, (ushort)result.Length);
        return result;
    }
}

/// <summary>Sequential bounds-checked reader for 4-byte-aligned Wayland wire payloads.</summary>
public ref struct WaylandWireReader
{
    readonly ReadOnlySpan<byte> data;
    int offset;

    public WaylandWireReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
        offset = 0;
    }

    public int Remaining => data.Length - offset;

    public bool TryReadUInt32(out uint value)
    {
        if (Remaining < 4)
        {
            value = 0;
            return false;
        }

        value = WaylandWireProtocol.ReadUInt32Host(data.Slice(offset, 4));
        offset += 4;
        return true;
    }

    public bool TryReadInt32(out int value)
    {
        if (Remaining < 4)
        {
            value = 0;
            return false;
        }

        value = WaylandWireProtocol.ReadInt32Host(data.Slice(offset, 4));
        offset += 4;
        return true;
    }

    public bool TryReadFixed(out double value)
    {
        if (!TryReadInt32(out var raw))
        {
            value = 0;
            return false;
        }

        value = WaylandWireProtocol.FixedToDouble(raw);
        return true;
    }

    public bool TryReadString(out string? value)
    {
        if (!TryReadUInt32(out var lengthInclNul))
        {
            value = null;
            return false;
        }

        if (lengthInclNul == 0)
        {
            value = null;
            return true;
        }

        if (lengthInclNul > int.MaxValue - 3)
        {
            value = null;
            return false;
        }

        var paddedLength = (int)WaylandWireProtocol.Align4(lengthInclNul);
        if (paddedLength < 0 || Remaining < paddedLength)
        {
            value = null;
            return false;
        }

        var strSpan = data.Slice(offset, (int)lengthInclNul);
        var textLength = strSpan[^1] == 0 ? strSpan.Length - 1 : strSpan.Length;
        value = Encoding.UTF8.GetString(strSpan[..textLength]);
        offset += paddedLength;
        return true;
    }

    public bool TryReadArray(out byte[] value)
    {
        if (!TryReadUInt32(out var length) || length > int.MaxValue - 3)
        {
            value = [];
            return false;
        }

        var paddedLength = (int)WaylandWireProtocol.Align4(length);
        if (paddedLength < 0 || Remaining < paddedLength)
        {
            value = [];
            return false;
        }

        value = length == 0 ? [] : data.Slice(offset, (int)length).ToArray();
        offset += paddedLength;
        return true;
    }
}

/// <summary>
/// Native Linux Unix domain socket transport implementing Wayland <c>SCM_RIGHTS</c> file descriptor passing
/// and non-blocking <c>pipe2</c>/<c>poll</c> transfers via <c>libc</c> P/Invoke.
/// Safe for single-file self-contained Linux builds.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class UnixWaylandTransport : IWaylandTransport
{
    const int AfUnix = 1;
    const int SockStream = 1;
    const int SockCloexec = 0x80000;
    const int SolSocket = 1;
    const int ScmRights = 1;
    const int MsgCmsgCloexec = 0x40000000;
    const int MsgNoSignal = 0x4000;
    const int OCloexec = 0x80000;
    const int ONonBlock = 0x800;
    const int FGetFl = 3;
    const int FSetFl = 4;
    const short PollIn = 0x0001;
    const short PollOut = 0x0004;
    const short PollErr = 0x0008;
    const short PollHup = 0x0010;
    const short PollNval = 0x0020;
    const int EIntr = 4;
    const int EAgain = 11;
    const int EPipe = 32;
    const int EInProgress = 115;

    readonly Lock gate = new();
    int socketFd = -1;
    int wakeupReadFd = -1;
    int wakeupWriteFd = -1;
    int activePollCount;
    TaskCompletionSource? pollExitedTcs;
    volatile bool disposed;

    public bool IsConnected
    {
        get
        {
            lock (gate)
                return !disposed && socketFd >= 0;
        }
    }

    public Task ConnectAsync(string socketPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("UnixWaylandTransport is only supported on Linux.");

        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        var pathBytes = Encoding.UTF8.GetBytes(socketPath);
        if (pathBytes.Length >= 108)
            throw new PathTooLongException($"Wayland socket path exceeds Linux sun_path limit (107 bytes): {socketPath}");

        var fd = LibC.Socket(AfUnix, SockStream | SockCloexec, 0);
        if (fd < 0)
            throw new IOException($"Failed to create AF_UNIX socket (errno={Marshal.GetLastPInvokeError()}).");

        var wakeRead = -1;
        var wakeWrite = -1;
        try
        {
            SetNonBlocking(fd);

            var sockAddr = new byte[2 + pathBytes.Length + 1];
            if (BitConverter.IsLittleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(sockAddr, AfUnix);
            else
                BinaryPrimitives.WriteUInt16BigEndian(sockAddr, AfUnix);
            Buffer.BlockCopy(pathBytes, 0, sockAddr, 2, pathBytes.Length);

            var addrHandle = GCHandle.Alloc(sockAddr, GCHandleType.Pinned);
            try
            {
                int rc;
                do
                {
                    rc = LibC.Connect(fd, addrHandle.AddrOfPinnedObject(), sockAddr.Length);
                }
                while (rc < 0 && Marshal.GetLastPInvokeError() == EIntr);

                if (rc < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err != EInProgress && err != EAgain)
                        throw new IOException($"Failed to connect to Wayland socket '{socketPath}' (errno={err}).");

                    if (!WaitForFd(fd, PollOut, timeoutMs: 2000, ct))
                        throw new TimeoutException($"Timed out connecting to Wayland socket '{socketPath}'.");
                }
            }
            finally
            {
                addrHandle.Free();
            }

            if (!TryCreatePipe(out wakeRead, out wakeWrite))
                throw new IOException("Failed to create Wayland transport wakeup pipe.");

            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(UnixWaylandTransport));
                CloseExistingLocked();
                socketFd = fd;
                wakeupReadFd = wakeRead;
                wakeupWriteFd = wakeWrite;
            }

            fd = -1;
            wakeRead = -1;
            wakeWrite = -1;
            return Task.CompletedTask;
        }
        finally
        {
            if (fd >= 0) CloseFd(fd);
            if (wakeRead >= 0) CloseFd(wakeRead);
            if (wakeWrite >= 0) CloseFd(wakeWrite);
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, int? fdToSend = null, CancellationToken ct = default)
    {
        if (message.IsEmpty)
            return;

        var fd = GetSocketFdOrThrow();
        var data = message.ToArray();
        var offset = 0;
        var pendingFd = fdToSend;

        while (offset < data.Length)
        {
            ct.ThrowIfCancellationRequested();

            var sent = TrySendChunk(fd, data, offset, data.Length - offset, pendingFd, out var errno);
            if (sent > 0)
            {
                offset += sent;
                pendingFd = null; // SCM_RIGHTS is attached once on the first transmitted chunk.
                continue;
            }

            if (sent == 0 || (errno != EAgain && errno != EIntr))
                throw new IOException($"Wayland sendmsg failed (errno={errno}).");

            if (errno == EIntr)
                continue;

            var ready = await Task.Run(() => WaitForFd(fd, PollOut, timeoutMs: 2000, ct), ct).ConfigureAwait(false);
            if (!ready)
            {
                ct.ThrowIfCancellationRequested();
                throw new IOException("Wayland socket send timed out or closed.");
            }
        }
    }

    public async ValueTask<WaylandReadResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty)
            return new WaylandReadResult(0, []);

        var (fd, wakeFd) = GetSocketAndWakeFds();
        if (fd < 0)
            return new WaylandReadResult(0, []);

        var temp = new byte[buffer.Length];
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var read = TryReceiveChunk(fd, temp, out var receivedFds, out var errno);
            if (read > 0)
            {
                temp.AsSpan(0, read).CopyTo(buffer.Span);
                return new WaylandReadResult(read, receivedFds);
            }

            if (read == 0)
                return new WaylandReadResult(0, receivedFds);

            if (errno == EIntr)
                continue;

            if (errno != EAgain)
            {
                CloseFds(receivedFds);
                return new WaylandReadResult(0, []);
            }

            var ready = await Task.Run(() => WaitForReadOrWakeup(fd, wakeFd, ct), ct).ConfigureAwait(false);
            if (!ready)
                return new WaylandReadResult(0, []);
        }
    }

    public bool TryCreatePipe(out int readFd, out int writeFd)
    {
        readFd = -1;
        writeFd = -1;
        if (!OperatingSystem.IsLinux())
            return false;

        var fds = new int[2];
        var rc = LibC.Pipe2(fds, OCloexec | ONonBlock);
        if (rc != 0)
            return false;

        readFd = fds[0];
        writeFd = fds[1];
        return true;
    }

    public async ValueTask<byte[]?> ReadPipeBytesAsync(int readFd, int maxBytes, TimeSpan timeout, CancellationToken ct = default)
    {
        if (readFd < 0)
            return null;

        try
        {
            SetNonBlocking(readFd);
            using var ms = new MemoryStream();
            var chunk = new byte[8192];
            var deadlineTick = Environment.TickCount64 + Math.Max(1, (long)timeout.TotalMilliseconds);

            while (!ct.IsCancellationRequested)
            {
                var n = (int)LibC.Read(readFd, chunk, (nuint)chunk.Length);
                if (n > 0)
                {
                    if (ms.Length + n > maxBytes)
                        return null;
                    ms.Write(chunk, 0, n);
                    continue;
                }

                if (n == 0)
                    return ms.ToArray();

                var errno = Marshal.GetLastPInvokeError();
                if (errno == EIntr)
                    continue;

                if (errno != EAgain)
                    return null;

                var remainingMs = (int)(deadlineTick - Environment.TickCount64);
                if (remainingMs <= 0)
                    return null;

                var sliceMs = Math.Min(remainingMs, 25);
                var signaled = await Task.Run(() => WaitPipePoll(readFd, PollIn, sliceMs), ct).ConfigureAwait(false);
                if (signaled < 0)
                    return null;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            CloseFd(readFd);
        }
    }

    public async ValueTask<bool> WritePipeBytesAndCloseAsync(
        int writeFd,
        ReadOnlyMemory<byte> data,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (writeFd < 0)
            return false;

        var bytes = data.ToArray();
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            SetNonBlocking(writeFd);
            var basePtr = pinned.AddrOfPinnedObject();
            var offset = 0;
            var deadlineTick = Environment.TickCount64 + Math.Max(1, (long)timeout.TotalMilliseconds);

            while (offset < bytes.Length && !ct.IsCancellationRequested)
            {
                var remaining = bytes.Length - offset;
                var n = (int)LibC.WritePtr(writeFd, IntPtr.Add(basePtr, offset), (nuint)remaining);
                if (n > 0)
                {
                    offset += n;
                    continue;
                }

                var errno = Marshal.GetLastPInvokeError();
                if (errno == EIntr)
                    continue;
                if (errno == EPipe)
                    return false;
                if (errno != EAgain)
                    return false;

                var remainingMs = (int)(deadlineTick - Environment.TickCount64);
                if (remainingMs <= 0)
                    return false;

                var sliceMs = Math.Min(remainingMs, 25);
                var signaled = await Task.Run(() => WaitPipePoll(writeFd, PollOut, sliceMs), ct).ConfigureAwait(false);
                if (signaled < 0)
                    return false;
            }

            return offset == bytes.Length;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            pinned.Free();
            CryptographicOperations.ZeroMemory(bytes);
            CloseFd(writeFd);
        }
    }

    public void CloseFd(int fd)
    {
        if (fd < 0 || !OperatingSystem.IsLinux())
            return;

        while (LibC.Close(fd) < 0 && Marshal.GetLastPInvokeError() == EIntr)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        int sfd;
        int wrfd;
        int wwfd;
        Task? waitPollTask = null;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            sfd = socketFd;
            wrfd = wakeupReadFd;
            wwfd = wakeupWriteFd;
            if (activePollCount > 0 && pollExitedTcs is not null)
                waitPollTask = pollExitedTcs.Task;
        }

        SignalWakeup(wwfd);
        if (waitPollTask is not null)
        {
            try
            {
                await waitPollTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        lock (gate)
        {
            if (socketFd == sfd) socketFd = -1;
            if (wakeupReadFd == wrfd) wakeupReadFd = -1;
            if (wakeupWriteFd == wwfd) wakeupWriteFd = -1;
        }

        CloseFd(sfd);
        CloseFd(wrfd);
        CloseFd(wwfd);
    }

    public void Dispose()
    {
        int sfd;
        int wrfd;
        int wwfd;
        Task? waitPollTask = null;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            sfd = socketFd;
            wrfd = wakeupReadFd;
            wwfd = wakeupWriteFd;
            if (activePollCount > 0 && pollExitedTcs is not null)
                waitPollTask = pollExitedTcs.Task;
        }

        SignalWakeup(wwfd);
        if (waitPollTask is not null)
        {
            try
            {
                waitPollTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch (Exception)
            {
            }
        }

        lock (gate)
        {
            if (socketFd == sfd) socketFd = -1;
            if (wakeupReadFd == wrfd) wakeupReadFd = -1;
            if (wakeupWriteFd == wwfd) wakeupWriteFd = -1;
        }

        CloseFd(sfd);
        CloseFd(wrfd);
        CloseFd(wwfd);
    }

    int GetSocketFdOrThrow()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (socketFd < 0)
                throw new InvalidOperationException("Wayland transport is not connected.");
            return socketFd;
        }
    }

    (int SocketFd, int WakeReadFd) GetSocketAndWakeFds()
    {
        lock (gate)
        {
            return disposed ? (-1, -1) : (socketFd, wakeupReadFd);
        }
    }

    void CloseExistingLocked()
    {
        if (wakeupWriteFd >= 0) SignalWakeup(wakeupWriteFd);
        if (socketFd >= 0) CloseFd(socketFd);
        if (wakeupReadFd >= 0) CloseFd(wakeupReadFd);
        if (wakeupWriteFd >= 0) CloseFd(wakeupWriteFd);
        socketFd = -1;
        wakeupReadFd = -1;
        wakeupWriteFd = -1;
    }

    static void SignalWakeup(int wakeWriteFd)
    {
        if (wakeWriteFd < 0 || !OperatingSystem.IsLinux())
            return;
        var oneByte = new byte[] { 1 };
        _ = LibC.Write(wakeWriteFd, oneByte, 1);
    }

    static void SetNonBlocking(int fd)
    {
        var flags = LibC.Fcntl(fd, FGetFl, 0);
        if (flags >= 0 && (flags & ONonBlock) == 0)
            _ = LibC.Fcntl(fd, FSetFl, flags | ONonBlock);
    }

    static int TrySendChunk(int fd, byte[] data, int offset, int count, int? fdToSend, out int errno)
    {
        var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var iov = new[]
        {
            new Iovec
            {
                iov_base = IntPtr.Add(dataHandle.AddrOfPinnedObject(), offset),
                iov_len = (UIntPtr)count,
            },
        };
        var iovHandle = GCHandle.Alloc(iov, GCHandleType.Pinned);

        byte[]? cmsg = null;
        var cmsgHandle = default(GCHandle);
        try
        {
            var msg = new MsgHdr
            {
                msg_name = IntPtr.Zero,
                msg_namelen = 0,
                msg_iov = iovHandle.AddrOfPinnedObject(),
                msg_iovlen = (UIntPtr)1,
                msg_control = IntPtr.Zero,
                msg_controllen = UIntPtr.Zero,
                msg_flags = 0,
            };

            if (fdToSend is int sendFd && sendFd >= 0)
            {
                var hdrSize = CmsgAlignedHeaderSize();
                var space = hdrSize + AlignPtrSize(sizeof(int));
                cmsg = new byte[space];
                cmsgHandle = GCHandle.Alloc(cmsg, GCHandleType.Pinned);

                var cmsgHdr = new CmsgHdr
                {
                    cmsg_len = (UIntPtr)(hdrSize + sizeof(int)),
                    cmsg_level = SolSocket,
                    cmsg_type = ScmRights,
                };
                Marshal.StructureToPtr(cmsgHdr, cmsgHandle.AddrOfPinnedObject(), fDeleteOld: false);
                Marshal.WriteInt32(cmsgHandle.AddrOfPinnedObject(), hdrSize, sendFd);

                msg.msg_control = cmsgHandle.AddrOfPinnedObject();
                msg.msg_controllen = (UIntPtr)(hdrSize + sizeof(int));
            }

            var sent = (int)LibC.SendMsg(fd, ref msg, MsgNoSignal);
            errno = sent < 0 ? Marshal.GetLastPInvokeError() : 0;
            return sent;
        }
        finally
        {
            if (cmsgHandle.IsAllocated) cmsgHandle.Free();
            iovHandle.Free();
            dataHandle.Free();
        }
    }

    int TryReceiveChunk(int fd, byte[] buffer, out int[] receivedFds, out int errno)
    {
        var dataHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        var iov = new[]
        {
            new Iovec
            {
                iov_base = dataHandle.AddrOfPinnedObject(),
                iov_len = (UIntPtr)buffer.Length,
            },
        };
        var iovHandle = GCHandle.Alloc(iov, GCHandleType.Pinned);

        var hdrSize = CmsgAlignedHeaderSize();
        var cmsg = new byte[hdrSize + AlignPtrSize(sizeof(int) * 32)];
        var cmsgHandle = GCHandle.Alloc(cmsg, GCHandleType.Pinned);

        try
        {
            var msg = new MsgHdr
            {
                msg_name = IntPtr.Zero,
                msg_namelen = 0,
                msg_iov = iovHandle.AddrOfPinnedObject(),
                msg_iovlen = (UIntPtr)1,
                msg_control = cmsgHandle.AddrOfPinnedObject(),
                msg_controllen = (UIntPtr)cmsg.Length,
                msg_flags = 0,
            };

            var read = (int)LibC.RecvMsg(fd, ref msg, MsgCmsgCloexec);
            errno = read < 0 ? Marshal.GetLastPInvokeError() : 0;
            if (read <= 0)
            {
                receivedFds = [];
                return read;
            }

            receivedFds = ParseScmRightsFds(cmsg, (int)Math.Min((ulong)msg.msg_controllen, (ulong)cmsg.Length));
            return read;
        }
        finally
        {
            cmsgHandle.Free();
            iovHandle.Free();
            dataHandle.Free();
        }
    }

    static int[] ParseScmRightsFds(byte[] cmsg, int totalLen)
    {
        var hdrSize = CmsgAlignedHeaderSize();
        if (totalLen < hdrSize)
            return [];

        List<int>? fds = null;
        var offset = 0;
        while (offset + hdrSize <= totalLen)
        {
            var hdr = MemoryMarshal.Read<CmsgHdr>(cmsg.AsSpan(offset));
            var cmsgLen = (int)Math.Min((ulong)hdr.cmsg_len, (ulong)(totalLen - offset));
            if (cmsgLen < hdrSize)
                break;

            if (hdr.cmsg_level == SolSocket && hdr.cmsg_type == ScmRights)
            {
                var payloadOffset = offset + hdrSize;
                var payloadLen = cmsgLen - hdrSize;
                var fdCount = payloadLen / sizeof(int);
                for (var i = 0; i < fdCount; i++)
                {
                    var fd = MemoryMarshal.Read<int>(cmsg.AsSpan(payloadOffset + (i * sizeof(int)), sizeof(int)));
                    if (fd >= 0)
                    {
                        fds ??= new List<int>(fdCount);
                        fds.Add(fd);
                    }
                }
            }

            var step = AlignPtrSize(cmsgLen);
            if (step <= 0)
                break;
            offset += step;
        }

        return fds is null ? [] : fds.ToArray();
    }

    bool WaitForReadOrWakeup(int socketFdToPoll, int wakeReadFd, CancellationToken ct)
    {
        int wakeWriteFd;
        lock (gate)
        {
            if (disposed || socketFd != socketFdToPoll || wakeupReadFd != wakeReadFd)
                return false;
            wakeWriteFd = wakeupWriteFd;
            activePollCount++;
            if (pollExitedTcs is null || pollExitedTcs.Task.IsCompleted)
                pollExitedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            using var reg = ct.Register(() => SignalWakeup(wakeWriteFd));
            var fds = new[]
            {
                new PollFd { fd = socketFdToPoll, events = PollIn, revents = 0 },
                new PollFd { fd = wakeReadFd, events = PollIn, revents = 0 },
            };

            while (!ct.IsCancellationRequested && !disposed)
            {
                var rc = LibC.Poll(fds, (UIntPtr)(wakeReadFd >= 0 ? 2 : 1), -1);
                if (rc < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == EIntr)
                        continue;
                    return false;
                }

                if (wakeReadFd >= 0 && (fds[1].revents & (PollIn | PollErr | PollHup | PollNval)) != 0)
                    return false;

                if ((fds[0].revents & (PollIn | PollHup)) != 0)
                    return true;

                if ((fds[0].revents & (PollErr | PollNval)) != 0)
                    return false;
            }

            return false;
        }
        finally
        {
            TaskCompletionSource? toComplete = null;
            lock (gate)
            {
                activePollCount--;
                if (activePollCount == 0)
                    toComplete = pollExitedTcs;
            }
            toComplete?.TrySetResult();
        }
    }

    static bool WaitForFd(int fd, short events, int timeoutMs, CancellationToken ct)
    {
        var fds = new[] { new PollFd { fd = fd, events = events, revents = 0 } };
        var deadline = Environment.TickCount64 + timeoutMs;

        while (!ct.IsCancellationRequested)
        {
            var rem = (int)(deadline - Environment.TickCount64);
            if (rem <= 0)
                return false;

            var rc = LibC.Poll(fds, (UIntPtr)1, Math.Min(rem, 50));
            if (rc < 0)
            {
                if (Marshal.GetLastPInvokeError() == EIntr)
                    continue;
                return false;
            }

            if (rc > 0)
            {
                if ((fds[0].revents & (PollErr | PollNval)) != 0)
                    return false;
                if ((events & PollOut) != 0 && (fds[0].revents & PollHup) != 0)
                    return false;
                if ((fds[0].revents & (events | PollHup)) != 0)
                    return true;
            }
        }

        return false;
    }

    static int WaitPipePoll(int fd, short events, int timeoutMs)
    {
        var fds = new[] { new PollFd { fd = fd, events = events, revents = 0 } };
        while (true)
        {
            var rc = LibC.Poll(fds, (UIntPtr)1, timeoutMs);
            if (rc < 0)
            {
                if (Marshal.GetLastPInvokeError() == EIntr)
                    continue;
                return -1;
            }

            if (rc == 0)
                return 0;

            if ((fds[0].revents & (PollErr | PollNval)) != 0)
                return -1;

            return 1;
        }
    }

    void CloseFds(int[] fds)
    {
        foreach (var fd in fds)
            CloseFd(fd);
    }

    static int AlignPtrSize(int size)
    {
        var align = IntPtr.Size;
        return (size + align - 1) & ~(align - 1);
    }

    static int CmsgAlignedHeaderSize() => AlignPtrSize(Marshal.SizeOf<CmsgHdr>());

    [StructLayout(LayoutKind.Sequential)]
    struct Iovec
    {
        public IntPtr iov_base;
        public UIntPtr iov_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MsgHdr
    {
        public IntPtr msg_name;
        public uint msg_namelen;
        public IntPtr msg_iov;
        public UIntPtr msg_iovlen;
        public IntPtr msg_control;
        public UIntPtr msg_controllen;
        public int msg_flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CmsgHdr
    {
        public UIntPtr cmsg_len;
        public int cmsg_level;
        public int cmsg_type;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    static class LibC
    {
        [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
        public static extern int Socket(int domain, int type, int protocol);

        [DllImport("libc", EntryPoint = "connect", SetLastError = true)]
        public static extern int Connect(int sockfd, IntPtr addr, int addrlen);

        [DllImport("libc", EntryPoint = "sendmsg", SetLastError = true)]
        public static extern nint SendMsg(int sockfd, ref MsgHdr msg, int flags);

        [DllImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
        public static extern nint RecvMsg(int sockfd, ref MsgHdr msg, int flags);

        [DllImport("libc", EntryPoint = "pipe2", SetLastError = true)]
        public static extern int Pipe2([Out] int[] fds, int flags);

        [DllImport("libc", EntryPoint = "read", SetLastError = true)]
        public static extern nint Read(int fd, [Out] byte[] buf, nuint count);

        [DllImport("libc", EntryPoint = "write", SetLastError = true)]
        public static extern nint Write(int fd, [In] byte[] buf, nuint count);

        [DllImport("libc", EntryPoint = "write", SetLastError = true)]
        public static extern nint WritePtr(int fd, IntPtr buf, nuint count);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        public static extern int Close(int fd);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        public static extern int Fcntl(int fd, int cmd, int arg);

        [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
        public static extern int Poll([In, Out] PollFd[] fds, UIntPtr nfds, int timeout);
    }
}
