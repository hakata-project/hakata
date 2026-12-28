using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Microsoft.Extensions.DependencyInjection;
using Tmds.DBus.Protocol;
using Xunit;

namespace Hakata;

public sealed class LinuxWaylandTests : SelfTestBase
{
    sealed class EchoProviderStub : StubTranslationProvider
    {
        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(
            string text,
            string from,
            string to,
            TranslationOptions options,
            QualityTier tier,
            [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null,
            Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return $"[{from}->{to}] {text}";
        }
    }

    sealed class NullHakataShellBridge : IHakataShellBridge
    {
        public static readonly NullHakataShellBridge Instance = new();
        public Task<bool> SetAboveAsync(string title, bool above, CancellationToken ct = default) => Task.FromResult(false);
        public Task<(int X, int Y)?> GetPointerPositionAsync(CancellationToken ct = default) => Task.FromResult<(int X, int Y)?>(null);
        public Task<bool> MoveWindowAsync(string title, int x, int y, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> PlaceNearPointerAsync(string title, int dx, int dy, CancellationToken ct = default) => Task.FromResult(false);
        public Task<string?> GetSelectionTextAsync(string selection, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> SendPasteAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);
        public IDisposable MonitorSelectionChanges(Action<string> onChanged, Action<bool>? onAvailabilityChanged = null) => EmptyDisposable.Instance;

        sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();
            public void Dispose() { }
        }
    }

    internal sealed class FakeWaylandTransport : IWaylandTransport
    {
        readonly Channel<(byte[] Bytes, int[] Fds)> incoming = Channel.CreateUnbounded<(byte[] Bytes, int[] Fds)>();
        readonly List<(WaylandMessageHeader Header, byte[] Payload)> sentMessages = [];
        readonly Dictionary<int, byte[]> pipePayloadsByReadFd = new();
        readonly Dictionary<int, int> writeFdToReadFd = new();
        readonly Dictionary<int, string> pendingOfferReads = new();
        readonly Dictionary<uint, Dictionary<string, byte[]>> offerMimePayloads = new();
        readonly List<WaylandRegistryGlobal> advertisedGlobals = [];
        readonly List<int> closedFds = [];
        readonly Dictionary<int, byte[]> writtenPipeData = new();
        readonly Lock gate = new();

        int nextFd = 100;
        uint observedRegistryId;
        bool connected;
        bool disposed;

        public bool AutoHandshake { get; set; } = true;
        public uint ObservedManagerId { get; private set; }
        public uint ObservedDeviceId { get; private set; }
        public string? BoundManagerInterface { get; private set; }
        public Func<WaylandMessageHeader, byte[], CancellationToken, Task>? OnBeforeSendAsync { get; set; }
        public Action<int, byte[]>? OnPipeWritten { get; set; }
        public Action<int>? OnFdClosed { get; set; }

        public IReadOnlyList<(WaylandMessageHeader Header, byte[] Payload)> SentMessages
        {
            get
            {
                lock (gate)
                    return [.. sentMessages];
            }
        }

        public IReadOnlyList<int> ClosedFds
        {
            get
            {
                lock (gate)
                    return [.. closedFds];
            }
        }

        public IReadOnlyDictionary<int, byte[]> WrittenPipeData
        {
            get
            {
                lock (gate)
                    return new Dictionary<int, byte[]>(writtenPipeData);
            }
        }

        public bool IsConnected
        {
            get
            {
                lock (gate)
                    return connected && !disposed;
            }
        }

        public void AddGlobal(uint name, string iface, uint version)
        {
            lock (gate)
                advertisedGlobals.Add(new WaylandRegistryGlobal(name, iface, version));
        }

        public void SetOfferMimePayload(uint offerId, string mimeType, string utf8Value)
        {
            lock (gate)
            {
                if (!offerMimePayloads.TryGetValue(offerId, out var map))
                {
                    map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    offerMimePayloads[offerId] = map;
                }
                map[mimeType] = Encoding.UTF8.GetBytes(utf8Value);
            }
        }

        public void EnqueueServerMessage(byte[] rawMessage, int[]? receivedFds = null)
        {
            incoming.Writer.TryWrite((rawMessage, receivedFds ?? []));
        }

        public Task ConnectAsync(string socketPath, CancellationToken ct = default)
        {
            lock (gate)
                connected = true;
            return Task.CompletedTask;
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, int? fdToSend = null, CancellationToken ct = default)
        {
            var bytes = message.ToArray();
            if (!WaylandWireProtocol.TryReadHeader(bytes, out var header))
                throw new InvalidDataException("Invalid outgoing Wayland message header.");

            var payload = bytes.AsSpan(WaylandMessageHeader.ByteSize, header.PayloadSize).ToArray();
            if (OnBeforeSendAsync is { } beforeSend)
                await beforeSend(header, payload, ct).ConfigureAwait(false);

            lock (gate)
            {
                sentMessages.Add((header, payload));
            }

            if (AutoHandshake && header.ObjectId == WaylandWireProtocol.DisplayObjectId)
            {
                var reader = new WaylandWireReader(payload);
                if (header.Opcode == WaylandWireProtocol.DisplayGetRegistryOpcode && reader.TryReadUInt32(out var regId))
                {
                    observedRegistryId = regId;
                }
                else if (header.Opcode == WaylandWireProtocol.DisplaySyncOpcode && reader.TryReadUInt32(out var syncId))
                {
                    WaylandRegistryGlobal[] globals;
                    lock (gate)
                        globals = [.. advertisedGlobals];

                    foreach (var g in globals)
                    {
                        EnqueueServerMessage(WaylandWireProtocol.BuildMessage(
                            observedRegistryId,
                            WaylandWireProtocol.RegistryGlobalEventOpcode,
                            w =>
                            {
                                w.WriteUInt32(g.Name);
                                w.WriteString(g.Interface);
                                w.WriteUInt32(g.Version);
                            }));
                    }

                    EnqueueServerMessage(WaylandWireProtocol.BuildMessage(
                        syncId,
                        WaylandWireProtocol.CallbackDoneEventOpcode,
                        w => w.WriteUInt32(1)));
                }
            }
            else if (observedRegistryId != 0 &&
                     header.ObjectId == observedRegistryId &&
                     header.Opcode == WaylandWireProtocol.RegistryBindOpcode)
            {
                var reader = new WaylandWireReader(payload);
                if (reader.TryReadUInt32(out _) && reader.TryReadString(out var iface) &&
                    reader.TryReadUInt32(out _) && reader.TryReadUInt32(out var boundNewId))
                {
                    if (iface is WaylandDataControlClient.ExtDataControlManagerInterface
                        or WaylandDataControlClient.WlrDataControlManagerInterface)
                    {
                        BoundManagerInterface = iface;
                        ObservedManagerId = boundNewId;
                    }
                }
            }
            else if (header.Opcode == WaylandDataControlClient.ManagerGetDataDeviceOpcode && payload.Length == 8)
            {
                var reader = new WaylandWireReader(payload);
                if (reader.TryReadUInt32(out var devId))
                    ObservedDeviceId = devId;
            }
            else if (header.Opcode == WaylandDataControlClient.OfferReceiveOpcode && fdToSend is { } writeFd)
            {
                var reader = new WaylandWireReader(payload);
                if (reader.TryReadString(out var mime) && mime is not null)
                {
                    lock (gate)
                    {
                        if (writeFdToReadFd.TryGetValue(writeFd, out var readFd))
                        {
                            byte[] data = [];
                            if (offerMimePayloads.TryGetValue(header.ObjectId, out var map) &&
                                map.TryGetValue(mime, out var found))
                            {
                                data = found;
                            }
                            pipePayloadsByReadFd[readFd] = data;
                            pendingOfferReads[readFd] = mime;
                        }
                    }
                }
            }
        }

        public async ValueTask<WaylandReadResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try
            {
                var (bytes, fds) = await incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                    return new WaylandReadResult(0, fds);
                bytes.AsSpan(0, Math.Min(bytes.Length, buffer.Length)).CopyTo(buffer.Span);
                return new WaylandReadResult(Math.Min(bytes.Length, buffer.Length), fds);
            }
            catch (OperationCanceledException)
            {
                return new WaylandReadResult(0, []);
            }
            catch (ChannelClosedException)
            {
                return new WaylandReadResult(0, []);
            }
        }

        public bool TryCreatePipe(out int readFd, out int writeFd)
        {
            lock (gate)
            {
                readFd = nextFd++;
                writeFd = nextFd++;
                writeFdToReadFd[writeFd] = readFd;
                return true;
            }
        }

        public ValueTask<byte[]?> ReadPipeBytesAsync(int readFd, int maxBytes, TimeSpan timeout, CancellationToken ct = default)
        {
            lock (gate)
            {
                if (!pipePayloadsByReadFd.TryGetValue(readFd, out var data))
                    return ValueTask.FromResult<byte[]?>(null);
                pipePayloadsByReadFd.Remove(readFd);
                return ValueTask.FromResult<byte[]?>(data.Length > maxBytes ? null : data);
            }
        }

        public ValueTask<bool> WritePipeBytesAndCloseAsync(int writeFd, ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken ct = default)
        {
            var copy = data.ToArray();
            lock (gate)
            {
                writtenPipeData[writeFd] = copy;
                closedFds.Add(writeFd);
            }
            OnPipeWritten?.Invoke(writeFd, copy);
            OnFdClosed?.Invoke(writeFd);
            return ValueTask.FromResult(true);
        }

        public void CloseFd(int fd)
        {
            lock (gate)
                closedFds.Add(fd);
            OnFdClosed?.Invoke(fd);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                connected = false;
            }
            incoming.Writer.TryComplete();
        }
    }

    internal sealed class FakeXdgShortcutsTransport : IXdgGlobalShortcutsTransport
    {
        public bool Available { get; set; } = true;
        public ObjectPath SessionToReturn { get; set; } = new("/org/freedesktop/portal/desktop/session/_1_42/hakata_sess_1");
        public uint ListResponse { get; set; }
        public IReadOnlyList<PortalShortcutInfo> ListedShortcuts { get; set; } = [];
        public uint BindResponse { get; set; }
        public IReadOnlyList<PortalShortcutInfo> BoundShortcuts { get; set; } = [];
        public Func<CancellationToken, Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)>>? BindAsyncOverride { get; set; }
        public Action? OnProbe { get; set; }
        public Action? OnBind { get; set; }
        public Action? OnCloseSession { get; set; }

        public int ProbeCallCount { get; private set; }
        public int CreateSessionCallCount { get; private set; }
        public int ListShortcutsCallCount { get; private set; }
        public int BindShortcutsCallCount { get; private set; }
        public int CloseSessionCallCount { get; private set; }
        public string? LastCreateHandleToken { get; private set; }
        public string? LastCreateSessionToken { get; private set; }
        public string? LastPreferredTrigger { get; private set; }

        public event Action<ObjectPath, string, string?>? ShortcutActivated;
        public event Action<ObjectPath, string>? ShortcutDeactivated;

        public void RaiseDeactivated(ObjectPath sessionHandle, string shortcutId) =>
            ShortcutDeactivated?.Invoke(sessionHandle, shortcutId);

        public event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;

        public Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default)
        {
            ProbeCallCount++;
            OnProbe?.Invoke();
            return Task.FromResult(Available);
        }

        public Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct = default)
        {
            CreateSessionCallCount++;
            LastCreateHandleToken = handleToken;
            LastCreateSessionToken = sessionHandleToken;
            return Task.FromResult(Available ? (ObjectPath?)SessionToReturn : null);
        }

        public Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> ListShortcutsAsync(
            ObjectPath sessionHandle,
            string handleToken,
            CancellationToken ct = default)
        {
            ListShortcutsCallCount++;
            return Task.FromResult((ListResponse, ListedShortcuts));
        }

        public async Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
            ObjectPath sessionHandle,
            IReadOnlyList<PortalShortcutInfo> shortcuts,
            string parentWindow,
            string handleToken,
            CancellationToken ct = default)
        {
            BindShortcutsCallCount++;
            LastPreferredTrigger = shortcuts[0].TriggerDescription;
            OnBind?.Invoke();
            if (BindAsyncOverride is not null)
                return await BindAsyncOverride(ct).ConfigureAwait(false);
            return (BindResponse, BoundShortcuts);
        }

        public Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default)
        {
            CloseSessionCallCount++;
            OnCloseSession?.Invoke();
            return Task.CompletedTask;
        }

        public void RaiseActivated(ObjectPath sessionHandle, string shortcutId, string? token) =>
            ShortcutActivated?.Invoke(sessionHandle, shortcutId, token);

        public void RaiseShortcutsChanged(ObjectPath sessionHandle, IReadOnlyList<PortalShortcutInfo> shortcuts) =>
            ShortcutsChanged?.Invoke(sessionHandle, shortcuts);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static Func<string, string?> EnvMap(params (string Key, string? Value)[] entries)
    {
        var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
            dict[key] = value;
        return k => dict.TryGetValue(k, out var val) ? val : null;
    }

    // ---- 1. Platform Detection & Runtime Backend Verification (R2) ----

    [Fact]
    public void LinuxSession_Detect_CoversWaylandX11HeadlessAndNonLinuxWithoutXWaylandDependency()
    {
        Assert.Equal(
            LinuxDisplayServer.Wayland,
            LinuxSession.Detect(
                isLinuxOverride: () => true,
                getEnv: EnvMap(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ""))));

        var waylandOnlyCaps = LinuxSession.CreateCapabilities(
            isLinuxOverride: () => true,
            getEnv: EnvMap(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", "")));
        Assert.Equal(LinuxDisplayServer.Wayland, waylandOnlyCaps.DisplayServer);
        Assert.True(waylandOnlyCaps.IsNativeWayland);
        Assert.True(waylandOnlyCaps.HasWaylandSocket);
        Assert.False(waylandOnlyCaps.HasX11Display);

        Assert.Equal(
            LinuxDisplayServer.Wayland,
            LinuxSession.Detect(
                isLinuxOverride: () => true,
                getEnv: EnvMap(("WAYLAND_DISPLAY", "wayland-1"), ("DISPLAY", ":0"), ("XDG_SESSION_TYPE", "wayland"))));

        Assert.Equal(
            LinuxDisplayServer.X11,
            LinuxSession.Detect(
                isLinuxOverride: () => true,
                getEnv: EnvMap(("XDG_SESSION_TYPE", "x11"), ("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0"))));

        Assert.Equal(
            LinuxDisplayServer.X11,
            LinuxSession.Detect(
                isLinuxOverride: () => true,
                getEnv: EnvMap(("WAYLAND_DISPLAY", ""), ("DISPLAY", ":0"))));

        Assert.Equal(
            LinuxDisplayServer.Headless,
            LinuxSession.Detect(
                isLinuxOverride: () => true,
                getEnv: EnvMap(("WAYLAND_DISPLAY", ""), ("DISPLAY", ""))));

        Assert.Equal(
            LinuxDisplayServer.None,
            LinuxSession.Detect(
                isLinuxOverride: () => false,
                getEnv: EnvMap(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0"))));
    }

    [Fact]
    public void LinuxSession_ResolveRuntimeDisplayServer_PreventsXWaylandDesyncAndExposesX11Capabilities()
    {
        Assert.Equal(
            LinuxDisplayServer.X11,
            LinuxSession.ResolveRuntimeDisplayServer("Avalonia.X11", LinuxDisplayServer.Wayland));
        Assert.Equal(
            LinuxDisplayServer.Wayland,
            LinuxSession.ResolveRuntimeDisplayServer("Avalonia.Wayland", LinuxDisplayServer.Wayland));

        var x11Caps = LinuxSession.CreateCapabilities(
            isLinuxOverride: () => true,
            getEnv: EnvMap(("WAYLAND_DISPLAY", ""), ("DISPLAY", ":0"), ("XDG_SESSION_TYPE", "x11")));
        Assert.Equal(LinuxDisplayServer.X11, x11Caps.DisplayServer);
        Assert.False(x11Caps.IsNativeWayland);
        Assert.True(x11Caps.HasX11Display);
        Assert.False(x11Caps.GlobalShortcutsSupported);
        Assert.False(x11Caps.CanMonitorDoubleCopy);
        Assert.True(x11Caps.TrayWatcherAvailable);
    }

    // ---- 2. Wayland Wire Protocol & WaylandDataControlClient ----

    [Fact]
    public void WaylandWireProtocol_RoundTripsHeadersStringsArraysAndRegistryGlobals()
    {
        var sampleBytes = new byte[] { 1, 2, 3, 4, 5 };
        var msg = WaylandWireProtocol.BuildMessage(42u, 7, w =>
        {
            w.WriteUInt32(99u);
            w.WriteString("hello-wlr"); // 9 + NUL = 10 bytes -> 12 padded
            w.WriteString(null);        // length 0
            w.WriteArray(sampleBytes);  // 5 bytes -> 8 padded
        });

        Assert.Equal(0, msg.Length % 4);
        Assert.True(WaylandWireProtocol.TryReadHeader(msg, out var header));
        Assert.Equal(42u, header.ObjectId);
        Assert.Equal((ushort)7, header.Opcode);
        Assert.Equal((ushort)msg.Length, header.Size);

        var rawSizeAndOpcode = WaylandWireProtocol.ReadUInt32Host(msg.AsSpan(4, 4));
        Assert.Equal(((uint)msg.Length << 16) | 7u, rawSizeAndOpcode);

        var reader = new WaylandWireReader(msg.AsSpan(WaylandMessageHeader.ByteSize));
        Assert.True(reader.TryReadUInt32(out var val));
        Assert.Equal(99u, val);
        Assert.True(reader.TryReadString(out var str));
        Assert.Equal("hello-wlr", str);
        Assert.True(reader.TryReadString(out var nullStr));
        Assert.Null(nullStr);
        Assert.True(reader.TryReadArray(out var arr));
        Assert.Equal(sampleBytes, arr);
        Assert.Equal(0, reader.Remaining);

        foreach (var (name, iface, ver) in new[]
        {
            (1u, WaylandDataControlClient.ExtDataControlManagerInterface, 1u),
            (2u, WaylandDataControlClient.WlrDataControlManagerInterface, 2u),
            (3u, WaylandDataControlClient.WlSeatInterface, 7u),
        })
        {
            var globalMsg = WaylandWireProtocol.BuildMessage(2u, WaylandWireProtocol.RegistryGlobalEventOpcode, w =>
            {
                w.WriteUInt32(name);
                w.WriteString(iface);
                w.WriteUInt32(ver);
            });
            Assert.True(WaylandWireProtocol.TryReadHeader(globalMsg, out var globalHeader));
            Assert.True(WaylandWireProtocol.TryParseRegistryGlobal(
                globalMsg.AsSpan(WaylandMessageHeader.ByteSize, globalHeader.PayloadSize),
                out var parsed));
            Assert.Equal(new WaylandRegistryGlobal(name, iface, ver), parsed);
        }
    }

    [Fact]
    public async Task WaylandDataControlClient_SelectsPreferredCapabilityAndReportsUnsupported()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Both ext and wlr advertised -> prefers ext_data_control_manager_v1
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            transport.AddGlobal(2, WaylandDataControlClient.WlrDataControlManagerInterface, 2);
            transport.AddGlobal(3, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

            WaylandClipboardCapability? callbackCap = null;
            await using var client = new WaylandDataControlClient(
                transport: transport,
                capabilityCallback: cap => callbackCap = cap);

            var cap = await client.ConnectAsync("/run/user/1000/wayland-0", ct);
            Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, cap);
            Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, callbackCap);
            Assert.Equal(WaylandDataControlClient.ExtDataControlManagerInterface, transport.BoundManagerInterface);
        }

        // 2. Only wlr advertised -> falls back to zwlr_data_control_manager_v1
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            transport.AddGlobal(2, WaylandDataControlClient.WlrDataControlManagerInterface, 2);

            await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            var cap = await client.ConnectAsync("/run/user/1000/wayland-0", ct);
            Assert.Equal(WaylandClipboardCapability.AvailableWlrDataControl, cap);
            Assert.Equal(WaylandDataControlClient.WlrDataControlManagerInterface, transport.BoundManagerInterface);
        }

        // 3. Neither advertised -> UnsupportedByCompositor
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);

            await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            var cap = await client.ConnectAsync("/run/user/1000/wayland-0", ct);
            Assert.Equal(WaylandClipboardCapability.UnsupportedByCompositor, cap);
        }
    }

    [Fact]
    public async Task WaylandDataControlClient_EnforcesSecretHintsOwnWindowSuppressionPrimaryIsolationAndOfferDestroy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeWaylandTransport();
        transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
        transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

        var detector = new DoubleCopyDetector(minInterval: TimeSpan.Zero, maxInterval: TimeSpan.FromSeconds(5));
        var ownActive = false;
        var triggeredTexts = new List<string>();

        await using var client = new WaylandDataControlClient(
            doubleCopyDetector: detector,
            isOwnWindowActive: () => ownActive,
            transport: transport,
            capabilityCallback: _ => { });
        client.DoubleCopyTriggered += t => triggeredTexts.Add(t);

        var cap = await client.ConnectAsync("/run/user/1000/wayland-0", ct);
        Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, cap);
        var devId = transport.ObservedDeviceId;
        Assert.NotEqual(0u, devId);

        async Task EmitOfferAsync(uint offerId, params (string Mime, string? Payload)[] mimes)
        {
            await SendServerEventAsync(devId, WaylandDataControlClient.DeviceDataOfferEventOpcode, w => w.WriteUInt32(offerId));
            foreach (var (mime, payload) in mimes)
            {
                if (payload is not null)
                    transport.SetOfferMimePayload(offerId, mime, payload);
                await SendServerEventAsync(offerId, WaylandDataControlClient.OfferMimeEventOpcode, w => w.WriteString(mime));
            }
        }

        async Task SendServerEventAsync(uint objId, ushort opcode, Action<WaylandWireWriter> write)
        {
            var raw = WaylandWireProtocol.BuildMessage(objId, opcode, write);
            WaylandWireProtocol.TryReadHeader(raw, out var hdr);
            await client.ProcessMessageAsync(hdr, raw.AsMemory(WaylandMessageHeader.ByteSize, hdr.PayloadSize), ct, awaitMonitoring: true);
        }

        // 1. Secret hint ("x-kde-passwordManagerHint" == "secret") skips both double-copy & primary-selection capture
        await EmitOfferAsync(0xFF000001u,
            ("text/plain;charset=utf-8", "hunter2"),
            (WaylandDataControlClient.SecretHintMimeType, WaylandDataControlClient.SecretHintValue));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000001u));

        await EmitOfferAsync(0xFF000002u,
            ("text/plain;charset=utf-8", "hunter2"),
            (WaylandDataControlClient.SecretHintMimeType, WaylandDataControlClient.SecretHintValue));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000002u));
        Assert.Empty(triggeredTexts);

        await EmitOfferAsync(0xFF000003u,
            ("text/plain;charset=utf-8", "secret-primary"),
            (WaylandDataControlClient.SecretHintMimeType, WaylandDataControlClient.SecretHintValue));
        await SendServerEventAsync(devId, WaylandDataControlClient.DevicePrimarySelectionEventOpcode, w => w.WriteUInt32(0xFF000003u));
        Assert.Null(await client.TryReadPrimarySelectionTextAsync(ct));

        // 2. Own-window suppression (isOwnWindowActive == true) never triggers DoubleCopyTriggered
        ownActive = true;
        await EmitOfferAsync(0xFF000004u, ("text/plain;charset=utf-8", "internal-copy"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000004u));
        await EmitOfferAsync(0xFF000005u, ("text/plain;charset=utf-8", "internal-copy"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000005u));
        Assert.Empty(triggeredTexts);

        // 3. primary_selection events never fire DoubleCopyTriggered, and support lazy read
        ownActive = false;
        await EmitOfferAsync(0xFF000006u, ("text/plain;charset=utf-8", "primary-text"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DevicePrimarySelectionEventOpcode, w => w.WriteUInt32(0xFF000006u));
        await EmitOfferAsync(0xFF000007u, ("text/plain;charset=utf-8", "primary-text"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DevicePrimarySelectionEventOpcode, w => w.WriteUInt32(0xFF000007u));
        Assert.Empty(triggeredTexts);
        Assert.Equal("primary-text", await client.TryReadPrimarySelectionTextAsync(ct));

        // 4. Non-secret external double-copy triggers once, and superseded offer IDs emit destroy
        await EmitOfferAsync(0xFF000008u, ("text/plain;charset=utf-8", "external-phrase"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000008u));
        await EmitOfferAsync(0xFF000009u, ("text/plain;charset=utf-8", "external-phrase"));
        await SendServerEventAsync(devId, WaylandDataControlClient.DeviceSelectionEventOpcode, w => w.WriteUInt32(0xFF000009u));

        Assert.Equal(["external-phrase"], triggeredTexts);

        var destroyedOfferIds = transport.SentMessages
            .Where(m => m.Header.Opcode == WaylandDataControlClient.OfferDestroyOpcode && m.Header.ObjectId >= 0xFF000000u)
            .Select(m => m.Header.ObjectId)
            .ToHashSet();
        Assert.Contains(0xFF000004u, destroyedOfferIds);
        Assert.Contains(0xFF000006u, destroyedOfferIds);
        Assert.Contains(0xFF000008u, destroyedOfferIds);
    }

    // ---- 3. XDG GlobalShortcuts ----

    [Theory]
    [InlineData("Ctrl+Alt+T", "CTRL+ALT+t")]
    [InlineData("Win+F9", "LOGO+F9")]
    [InlineData("Ctrl+Shift+Space", "CTRL+SHIFT+space")]
    [InlineData("Ctrl+.", "CTRL+period")]
    public void XdgPortalGlobalShortcutsClient_TryFormatXdgTrigger_FormatsExpectedXkbTriggers(string canonical, string expected)
    {
        Assert.True(GlobalHotkeyParser.TryParse(canonical, out var binding, out var error), error);
        Assert.Equal(expected, XdgPortalGlobalShortcutsClient.TryFormatXdgTrigger(binding));
    }

    [Fact]
    public void XdgPortalGlobalShortcutsClient_TokensSanitizationAndSessionHandleExtraction()
    {
        Assert.Equal("_1_42", XdgPortalGlobalShortcutsClient.SanitizeSenderName(":1.42"));
        Assert.Equal(
            "/org/freedesktop/portal/desktop/request/_1_42/tok_1",
            XdgPortalGlobalShortcutsClient.BuildRequestObjectPath(":1.42", "tok_1"));

        var (h1, s1) = XdgPortalGlobalShortcutsClient.CreateDistinctTokens();
        var (h2, s2) = XdgPortalGlobalShortcutsClient.CreateDistinctTokens();
        Assert.False(string.IsNullOrWhiteSpace(h1));
        Assert.False(string.IsNullOrWhiteSpace(s1));
        Assert.NotEqual(h1, s1);
        Assert.NotEqual(h1, h2);
        Assert.NotEqual(s1, s2);

        const string sessionPath = "/org/freedesktop/portal/desktop/session/_1_42/hakata_sess_1";
        var validResults = new Dictionary<string, VariantValue>
        {
            ["session_handle"] = VariantValue.String(sessionPath),
        };
        Assert.True(XdgPortalGlobalShortcutsClient.TryExtractSessionHandle(validResults, out var extracted));
        Assert.Equal(sessionPath, extracted.ToString());

        Assert.False(XdgPortalGlobalShortcutsClient.TryExtractSessionHandle(
            new Dictionary<string, VariantValue> { ["session_handle"] = VariantValue.String("not-a-path") },
            out _));
        Assert.False(XdgPortalGlobalShortcutsClient.TryExtractSessionHandle(null, out _));
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_ListShortcutsDeduplicatesMissingPortalDegradesAndBindsWhenEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));

        // 1. Existing "quick_translate" returned by ListShortcuts -> skips BindShortcuts
        var existingTransport = new FakeXdgShortcutsTransport
        {
            Available = true,
            ListedShortcuts = [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick Translate", "CTRL+ALT+t")],
        };
        await using (var client = new XdgPortalGlobalShortcutsClient(existingTransport, _ => { }))
        {
            var ok = await client.EnsureRegisteredAsync(binding, ct: ct);
            Assert.True(ok);
            Assert.True(client.IsBound);
            Assert.Equal(1, existingTransport.CreateSessionCallCount);
            Assert.Equal(1, existingTransport.ListShortcutsCallCount);
            Assert.Equal(0, existingTransport.BindShortcutsCallCount);
            Assert.NotEqual(existingTransport.LastCreateHandleToken, existingTransport.LastCreateSessionToken);
            Assert.Null(client.RegistrationError);
        }

        // 2. Empty ListShortcuts -> invokes BindShortcuts
        var emptyTransport = new FakeXdgShortcutsTransport
        {
            Available = true,
            ListedShortcuts = [],
            BoundShortcuts = [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick Translate", "CTRL+ALT+t")],
        };
        await using (var client = new XdgPortalGlobalShortcutsClient(emptyTransport, _ => { }))
        {
            var ok = await client.EnsureRegisteredAsync(binding, ct: ct);
            Assert.True(ok);
            Assert.True(client.IsBound);
            Assert.Equal(1, emptyTransport.ListShortcutsCallCount);
            Assert.Equal(1, emptyTransport.BindShortcutsCallCount);
            Assert.Equal("CTRL+ALT+t", emptyTransport.LastPreferredTrigger);
            Assert.Null(client.RegistrationError);
        }

        // 3. Missing portal -> GlobalShortcutsSupported == false and RegistrationError == null
        var missingTransport = new FakeXdgShortcutsTransport { Available = false };
        bool? reportedSupported = null;
        await using (var client = new XdgPortalGlobalShortcutsClient(missingTransport, s => reportedSupported = s))
        {
            var ok = await client.EnsureRegisteredAsync(binding, ct: ct);
            Assert.False(ok);
            Assert.False(client.IsSupported);
            Assert.False(reportedSupported);
            Assert.Null(client.RegistrationError);
            Assert.Equal(0, missingTransport.CreateSessionCallCount);
        }
    }

    // ---- 4. Linux Single-Instance IPC & CLI --quick-translate ----

    [Fact]
    public void LinuxInstanceIpc_ResolveSocketPath_StaysUnderSunPathLimitForLongHakataHome()
    {
        var longHome = Path.Combine(
            Path.GetTempPath(),
            new string('a', 60),
            new string('b', 60),
            new string('c', 30));
        Assert.True(longHome.Length >= 150);

        var shortRuntime = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "rt")
            : "/run/user/1000";

        var path = LinuxInstanceIpc.ResolveSocketPath(
            longHome,
            getEnv: EnvMap(("XDG_RUNTIME_DIR", shortRuntime)),
            getEuidOverride: () => 1000u);

        Assert.True(
            Encoding.UTF8.GetByteCount(path) < LinuxInstanceIpc.MaxSunPathBytes,
            $"Socket path byte length {Encoding.UTF8.GetByteCount(path)} >= {LinuxInstanceIpc.MaxSunPathBytes}: {path}");
    }

    [Fact]
    public async Task LinuxInstanceIpc_LoopbackRoundTripStaleUnlinkOversizedRejectionAndRebindCleanup()
    {
        var runtimeDir = Path.Combine(Path.GetTempPath(), "hk-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(runtimeDir);
        try
        {
            var sockA = Path.Combine(runtimeDir, "inst_a.sock");
            var sockB = Path.Combine(runtimeDir, "inst_b.sock");

            // Stale non-symlink .sock file must be unlinked cleanly before binding
            await File.WriteAllTextAsync(sockA, "stale", TestContext.Current.CancellationToken);
            Assert.True(File.Exists(sockA));

            var received = new ConcurrentQueue<(string Command, string? Token)>();
            var diagnostics = new List<string>();
            Assert.True(
                LinuxInstanceIpc.TryStartServerAtSocketPath(
                    sockA,
                    profileDir: runtimeDir,
                    (cmd, tok) => received.Enqueue((cmd, tok)),
                    out var serverA,
                    logDiagnostic: diagnostics.Add),
                string.Join(" | ", diagnostics));
            Assert.NotNull(serverA);

            try
            {
                // 1. "raise" with activationToken
                Assert.True(LinuxInstanceIpc.TrySendCommandToSocketPath(sockA, LinuxInstanceIpc.RaiseCommand, "tok-123"));
                // 2. "quick-translate" with activationToken
                Assert.True(LinuxInstanceIpc.TrySendCommandToSocketPath(sockA, LinuxInstanceIpc.QuickTranslateCommand, "tok-qt"));

                Assert.Equal(2, received.Count);
                Assert.True(received.TryDequeue(out var first));
                Assert.Equal((LinuxInstanceIpc.RaiseCommand, "tok-123"), first);
                Assert.True(received.TryDequeue(out var second));
                Assert.Equal((LinuxInstanceIpc.QuickTranslateCommand, "tok-qt"), second);

                // 3. Oversized payload (>4KB) is rejected cleanly without crash and server keeps serving
                using (var rawClient = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
                {
                    await rawClient.ConnectAsync(new UnixDomainSocketEndPoint(sockA), TestContext.Current.CancellationToken);
                    // one byte over the limit: the server reads it all, so on Windows its close does not reset the answer away
                    var huge = new byte[LinuxInstanceIpc.MaxCommandBytes + 1];
                    Array.Fill(huge, (byte)'x');
                    await rawClient.SendAsync(huge, SocketFlags.None, TestContext.Current.CancellationToken);
                    rawClient.Shutdown(SocketShutdown.Send);

                    var ackBuf = new byte[32];
                    var ackLen = await rawClient.ReceiveAsync(ackBuf, SocketFlags.None, TestContext.Current.CancellationToken);
                    var ack = Encoding.UTF8.GetString(ackBuf, 0, ackLen).Trim();
                    Assert.Equal("err", ack);
                }

                Assert.Empty(received);
                Assert.True(LinuxInstanceIpc.TrySendCommandToSocketPath(sockA, LinuxInstanceIpc.RaiseCommand));
                Assert.Single(received);
            }
            finally
            {
                serverA!.Dispose();
            }

            // Disposal unlinks sockA, and rebinding to sockB (profile switch) works cleanly
            Assert.False(File.Exists(sockA));
            Assert.True(LinuxInstanceIpc.TryStartServerAtSocketPath(
                sockB,
                profileDir: Path.Combine(runtimeDir, "b"),
                (cmd, tok) => received.Enqueue((cmd, tok)),
                out var serverB));
            Assert.NotNull(serverB);
            try
            {
                Assert.True(LinuxInstanceIpc.TrySendCommandToSocketPath(sockB, LinuxInstanceIpc.QuickTranslateCommand, "tok-b"));
            }
            finally
            {
                serverB!.Dispose();
            }
            Assert.False(File.Exists(sockB));

            // Directory occupying socket path is refused cleanly
            var dirOccupant = Path.Combine(runtimeDir, "inst_dir.sock");
            Directory.CreateDirectory(dirOccupant);
            Assert.False(LinuxInstanceIpc.TryStartServerAtSocketPath(
                dirOccupant,
                profileDir: runtimeDir,
                (_, _) => { },
                out var refusedDirServer));
            Assert.Null(refusedDirServer);

            // Symlink at socket path is refused cleanly when symlink creation is permitted by host OS
            var symlinkTarget = Path.Combine(runtimeDir, "target.txt");
            await File.WriteAllTextAsync(symlinkTarget, "x", TestContext.Current.CancellationToken);
            var symlinkSock = Path.Combine(runtimeDir, "inst_sym.sock");
            var createdSymlink = false;
            try
            {
                File.CreateSymbolicLink(symlinkSock, symlinkTarget);
                createdSymlink = true;
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }

            if (createdSymlink)
            {
                Assert.False(LinuxInstanceIpc.TryStartServerAtSocketPath(
                    symlinkSock,
                    profileDir: runtimeDir,
                    (_, _) => { },
                    out var refusedSymServer));
                Assert.Null(refusedSymServer);
            }
        }
        finally
        {
            try { Directory.Delete(runtimeDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Program_HasQuickTranslateArg_DetectsFlagCaseInsensitively()
    {
        Assert.True(Program.HasQuickTranslateArg(["--quick-translate"]));
        Assert.True(Program.HasQuickTranslateArg(["--profile", "work", "--QUICK-TRANSLATE"]));
        Assert.False(Program.HasQuickTranslateArg(["--tray"]));
        Assert.False(Program.HasQuickTranslateArg([]));
        Assert.False(Program.HasQuickTranslateArg(null));
    }

    // ---- 5. Wayland Window Geometry, Popup Positioning, PasteResult Fallback, Tray Guard, & VMs ----

    [AvaloniaFact]
    public void WindowGeometryAndCursorPopupPositioner_RespectWaylandProtocolLimits()
    {
        var settings = new AppSettings
        {
            WindowX = 321,
            WindowY = 654,
            WindowWidth = 980,
            WindowHeight = 720,
            WindowMaximized = false,
        };

        var win = new Window
        {
            MinWidth = 400,
            MinHeight = 300,
            Width = 1120,
            Height = 790,
            Position = new PixelPoint(0, 0),
            WindowState = WindowState.Normal,
        };

        WindowGeometryHelper.SaveGeometry(win, settings, isWaylandOverride: true);
        Assert.Equal(1120, settings.WindowWidth);
        Assert.Equal(790, settings.WindowHeight);
        Assert.False(settings.WindowMaximized);
        Assert.Equal(321, settings.WindowX);
        Assert.Equal(654, settings.WindowY);

        var restoreWin = new Window
        {
            MinWidth = 400,
            MinHeight = 300,
            Position = new PixelPoint(15, 25),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        WindowGeometryHelper.RestoreGeometry(restoreWin, settings, isWaylandOverride: true);
        WindowGeometryHelper.RestorePosition(restoreWin, settings, isWaylandOverride: true);
        Assert.NotEqual(WindowStartupLocation.Manual, restoreWin.WindowStartupLocation);
        Assert.Equal(new PixelPoint(15, 25), restoreWin.Position);

        var popup = new Window
        {
            Width = 500,
            Height = 260,
            Position = new PixelPoint(40, 50),
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        var placedAbove = CursorPopupPositioner.PositionNearCursor(
            popup,
            new PixelPoint(400, 300),
            500,
            260,
            allowGlobalPositioning: false);
        Assert.False(placedAbove);
        Assert.Equal(WindowStartupLocation.CenterScreen, popup.WindowStartupLocation);
        Assert.Equal(new PixelPoint(40, 50), popup.Position);
    }

    [AvaloniaFact]
    public async Task QuickTranslateCoordinator_WaylandPasteResult_CopiesNonSecretAndFallsBackOnSecretBlocked()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "stub", BaseUrl = "https://api.example.com/v1", ApiKey = "sk-provider", Model = "m" }],
            SourceLang = "en",
            TargetLang = "de",
            QuickTranslateAction = QuickTranslateAction.PasteResult,
            QuickTranslateProtectSecrets = true,
            SecretProtectionLevel = SecretProtectionLevel.Standard,
            SkipSecretCheckForLocalProviders = false,
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var provider = new EchoProviderStub();
        using var translationCoord = new TranslationCoordinator(provider, settings, history);
        using var hotkeyService = new GlobalHotkeyService(
            settingsService,
            macOsPermissions: null,
            isNativeWaylandOverride: () => true,
            createWaylandDataControl: null,
            createPortalClient: null,
            desktopIntegration: null,
            shellBridge: NullHakataShellBridge.Instance);

        var clipHost = new Window();
        clipHost.Show();
        var clipboard = clipHost.Clipboard!;
        await clipboard.SetTextAsync("initial");

        var coord = new QuickTranslateCoordinator(
            settingsService,
            hotkeyService,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settingsService, translationCoord, history)
            {
                AutoRetranslateDelayMs = 0,
            }),
            () => clipboard,
            isClosed: () => false,
            openInMain: (_, _, _, _, _, _, _, _) => { },
            openSettings: _ => { },
            isNativeWaylandOverride: () => true);

        try
        {
            // 1. Non-secret text -> translates headlessly, copies output to clipboard, shows Wayland toast, no popup
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger("hello world", IntPtr.Zero, default, FromDoubleCopy: false));
            await coord.WhenIdleAsync();

            Assert.Null(coord.QuickPopup);
            Assert.Equal("[en->de] hello world", await clipboard.TryGetTextAsync());

            var toastField = typeof(QuickTranslateCoordinator).GetField("quickToast", BindingFlags.Instance | BindingFlags.NonPublic);
            var toast = toastField?.GetValue(coord) as QuickStatusToastWindow;
            if (toast is not null)
            {
                var statusLabel = toast.FindControl<TextBlock>("StatusLabel");
                Assert.Equal(Loc.T("Quick_ToastCopiedWayland"), statusLabel?.Text);
            }

            // 2. Secret-blocked input -> NOT copied to clipboard, falls back to QuickTranslateWindow popup
            await clipboard.SetTextAsync("untouched-sentinel");
            await coord.HandleQuickTranslateAsync(new QuickTranslateTrigger(
                "sk-proj-1234567890abcdefghijklmnopqrstuvwxyz1234",
                IntPtr.Zero,
                default,
                FromDoubleCopy: false));
            await coord.WhenIdleAsync();

            Assert.Equal("untouched-sentinel", await clipboard.TryGetTextAsync());
            Assert.NotNull(coord.QuickPopup);
            var popupVm = Assert.IsType<QuickTranslateViewModel>(coord.QuickPopup!.DataContext);
            Assert.True(popupVm.IsSecretBlocked);
        }
        finally
        {
            coord.CloseAll();
            clipHost.Close();
        }
    }

    [AvaloniaFact]
    public void TrayController_WhenTrayHostUnavailable_KeepsIsActiveTrueAndDisablesMinimizeToTray()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers.Add(new ProviderConfig
            {
                Name = "OpenAI",
                BaseUrl = "https://api.example.com/v1",
                Model = "gpt-4o",
            });
            settingsService.Settings.ShowTrayIcon = true;
            settingsService.Settings.MinimizeToTray = true;

            var main = services.GetRequiredService<MainWindow>();
            using var controller = new TrayController(
                Application.Current!,
                forceShowForSession: false,
                onExitRequested: () => { },
                isTrayHostAvailable: () => false);
            controller.Attach(main, settingsService, Profiles.DefaultName);

            try
            {
                Assert.True(controller.IsActive);
                Assert.False(controller.IsTrayHostAvailable);
                Assert.NotNull(main.CanMinimizeToTrayHost);
                Assert.False(main.CanMinimizeToTrayHost!());
                Assert.False(main.ShouldHideToTrayOnClose(WindowCloseReason.WindowClosing));
            }
            finally
            {
                main.ForceClose();
            }
        });
    }

    [Fact]
    public void CapabilityViewModels_ReflectInjectedLinuxDesktopCapabilities()
    {
        var svc = new SettingsService(new AppSettings { PersistenceDisabled = true });
        using var http = new HttpClient();

        var waylandNoPortal = new LinuxDesktopCapabilities(
            DisplayServer: LinuxDisplayServer.Wayland,
            IsNativeWayland: true,
            HasWaylandSocket: true,
            HasX11Display: false,
            GlobalShortcutsSupported: false,
            BackgroundClipboard: WaylandClipboardCapability.AvailableExtDataControl,
            CanCaptureSelection: true,
            CanMonitorDoubleCopy: true,
            CanSynthesizeInput: false,
            TrayWatcherAvailable: false);

        using (var settingsVm = new SettingsViewModel(svc, http, getCapabilities: () => waylandNoPortal))
        using (var onboardingVm = new OnboardingViewModel(svc, http, getCapabilities: () => waylandNoPortal))
        {
            Assert.False(settingsVm.IsGlobalHotkeySupported);
            Assert.True(settingsVm.IsDoubleCopySupported);
            Assert.True(settingsVm.IsQuickTriggerSupported);
            Assert.True(settingsVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandPortalNotice"), settingsVm.PlatformHotkeyNoticeText);
            Assert.True(settingsVm.ShowTrayHostNotice);

            Assert.False(onboardingVm.IsGlobalHotkeySupported);
            Assert.True(onboardingVm.IsDoubleCopySupported);
            Assert.True(onboardingVm.IsQuickTriggerSupported);
            Assert.True(onboardingVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandPortalNotice"), onboardingVm.PlatformHotkeyNoticeText);
        }

        var waylandNoDataControl = new LinuxDesktopCapabilities(
            DisplayServer: LinuxDisplayServer.Wayland,
            IsNativeWayland: true,
            HasWaylandSocket: true,
            HasX11Display: false,
            GlobalShortcutsSupported: true,
            BackgroundClipboard: WaylandClipboardCapability.UnsupportedByCompositor,
            CanCaptureSelection: false,
            CanMonitorDoubleCopy: false,
            CanSynthesizeInput: false,
            TrayWatcherAvailable: true);

        using (var settingsVm = new SettingsViewModel(svc, http, getCapabilities: () => waylandNoDataControl))
        using (var onboardingVm = new OnboardingViewModel(svc, http, getCapabilities: () => waylandNoDataControl))
        {
            Assert.True(settingsVm.IsGlobalHotkeySupported);
            Assert.False(settingsVm.IsDoubleCopySupported);
            Assert.True(settingsVm.IsQuickTriggerSupported);
            Assert.True(settingsVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandNoDataControlNotice"), settingsVm.PlatformHotkeyNoticeText);
            Assert.False(settingsVm.ShowTrayHostNotice);

            Assert.True(onboardingVm.IsGlobalHotkeySupported);
            Assert.False(onboardingVm.IsDoubleCopySupported);
            Assert.True(onboardingVm.IsQuickTriggerSupported);
            Assert.True(onboardingVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandNoDataControlNotice"), onboardingVm.PlatformHotkeyNoticeText);
        }

        var waylandFull = new LinuxDesktopCapabilities(
            DisplayServer: LinuxDisplayServer.Wayland,
            IsNativeWayland: true,
            HasWaylandSocket: true,
            HasX11Display: false,
            GlobalShortcutsSupported: true,
            BackgroundClipboard: WaylandClipboardCapability.AvailableExtDataControl,
            CanCaptureSelection: true,
            CanMonitorDoubleCopy: true,
            CanSynthesizeInput: false,
            TrayWatcherAvailable: true);

        using (var settingsVm = new SettingsViewModel(svc, http, getCapabilities: () => waylandFull))
        using (var onboardingVm = new OnboardingViewModel(svc, http, getCapabilities: () => waylandFull))
        {
            Assert.True(settingsVm.IsGlobalHotkeySupported);
            Assert.True(settingsVm.IsDoubleCopySupported);
            Assert.True(settingsVm.IsQuickTriggerSupported);
            Assert.True(settingsVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandLimitedPasteNotice"), settingsVm.PlatformHotkeyNoticeText);
            Assert.False(settingsVm.ShowTrayHostNotice);

            Assert.True(onboardingVm.IsGlobalHotkeySupported);
            Assert.True(onboardingVm.IsDoubleCopySupported);
            Assert.True(onboardingVm.IsQuickTriggerSupported);
            Assert.True(onboardingVm.ShowPlatformHotkeyNotice);
            Assert.Equal(Loc.T("Settings_Quick_WaylandLimitedPasteNotice"), onboardingVm.PlatformHotkeyNoticeText);
        }
    }

    // ---- 6. Round 1 Regression & GlobalHotkeyService Lifecycle Tests ----

    [Fact]
    public async Task WaylandDataControlClient_InFlightSendAfterSourceDestroy_ClosesDeadFdAndKeepsFifoInSync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeWaylandTransport();
        transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
        transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

        var fd1Closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fd2Written = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        const int fd1 = 501;
        const int fd2 = 502;
        transport.OnFdClosed = fd =>
        {
            if (fd == fd1) fd1Closed.TrySetResult();
        };
        transport.OnPipeWritten = (fd, bytes) =>
        {
            if (fd == fd2) fd2Written.TrySetResult(bytes);
        };

        await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
        Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, await client.ConnectAsync("/run/user/1000/wayland-0", ct));

        Assert.True(await client.TrySetSelectionTextAsync("first", ct: ct));
        Assert.True(await client.TrySetSelectionTextAsync("second", ct: ct));

        var createdSourceIds = transport.SentMessages
            .Where(m => m.Header.ObjectId == transport.ObservedManagerId &&
                        m.Header.Opcode == WaylandDataControlClient.ManagerCreateDataSourceOpcode &&
                        m.Payload.Length == 4)
            .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
            .ToList();
        Assert.Equal(2, createdSourceIds.Count);
        var source1Id = createdSourceIds[0];
        var source2Id = createdSourceIds[1];

        transport.EnqueueServerMessage(
            WaylandWireProtocol.BuildMessage(source1Id, WaylandDataControlClient.SourceSendEventOpcode, w => w.WriteString("text/plain")),
            [fd1]);
        transport.EnqueueServerMessage(
            WaylandWireProtocol.BuildMessage(source2Id, WaylandDataControlClient.SourceSendEventOpcode, w => w.WriteString("text/plain")),
            [fd2]);
        transport.EnqueueServerMessage(
            WaylandWireProtocol.BuildMessage(WaylandWireProtocol.DisplayObjectId, WaylandWireProtocol.DisplayDeleteIdEventOpcode, w => w.WriteUInt32(source1Id)));

        await WithTimeout(fd1Closed.Task, "fd1 closed immediately on dead source1");
        var writtenBytes = await fd2Written.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(transport.WrittenPipeData.ContainsKey(fd1));
        Assert.Equal("second", Encoding.UTF8.GetString(writtenBytes));
        Assert.Contains(fd1, transport.ClosedFds);
    }

    [Fact]
    public async Task WaylandDataControlClient_ClearOwnText_LeavesEverythingElseAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeWaylandTransport();
        transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
        transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);
        await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
        await client.ConnectAsync("/run/user/1000/wayland-0", ct);

        Assert.True(await client.TrySetSelectionTextAsync("secret", sensitive: true, ct));
        Assert.True(await client.TryClearOwnTextAsync("secret", ct));
        Assert.Equal(0u, SelectionSourceIds().Last()); // 0 = empty clipboard

        // Hakata has copied something newer.
        Assert.True(await client.TrySetSelectionTextAsync("secret", sensitive: true, ct));
        Assert.True(await client.TrySetSelectionTextAsync("newer", ct: ct));
        Assert.False(await client.TryClearOwnTextAsync("secret", ct));

        // Another app has taken the clipboard over.
        Assert.True(await client.TrySetSelectionTextAsync("secret", sensitive: true, ct));
        var sourceId = SelectionSourceIds().Last();
        transport.EnqueueServerMessage(
            WaylandWireProtocol.BuildMessage(sourceId, WaylandDataControlClient.SourceCancelledEventOpcode));
        for (var i = 0; i < 200 && !IsDestroyed(sourceId); i++)
            await Task.Delay(10, ct);
        Assert.False(await client.TryClearOwnTextAsync("secret", ct));
        Assert.Equal(sourceId, SelectionSourceIds().Last());

        List<uint> SelectionSourceIds() => transport.SentMessages
            .Where(m => m.Header.ObjectId == transport.ObservedDeviceId &&
                        m.Header.Opcode == WaylandDataControlClient.DeviceSetSelectionOpcode)
            .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
            .ToList();

        bool IsDestroyed(uint id) => transport.SentMessages
            .Any(m => m.Header.ObjectId == id && m.Header.Opcode == WaylandDataControlClient.SourceDestroyOpcode);
    }

    [Fact]
    public async Task WaylandDataControlClient_ConcurrentSelectionOpsRollbackAndDisposeRace_StaySerializedAndSafe()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Concurrent TrySetSelectionTextAsync("A"), ("B"), and TryClearSelectionAsync serialize cleanly
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);
            transport.OnBeforeSendAsync = async (hdr, _, token) =>
            {
                if (hdr.Opcode is WaylandDataControlClient.SourceOfferOpcode or WaylandDataControlClient.DeviceSetSelectionOpcode)
                    await Task.Delay(5, token).ConfigureAwait(false);
            };

            await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, await client.ConnectAsync("/run/user/1000/wayland-0", ct));

            var results = await Task.WhenAll(
                client.TrySetSelectionTextAsync("A", ct: ct),
                client.TrySetSelectionTextAsync("B", ct: ct),
                client.TryClearSelectionAsync(ct));
            Assert.All(results, Assert.True);

            var msgs = transport.SentMessages;
            var sourceIds = msgs
                .Where(m => m.Header.ObjectId == transport.ObservedManagerId &&
                            m.Header.Opcode == WaylandDataControlClient.ManagerCreateDataSourceOpcode &&
                            m.Payload.Length == 4)
                .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
                .ToList();
            Assert.Equal(2, sourceIds.Count);

            foreach (var srcId in sourceIds)
            {
                var destroyIndex = msgs
                    .Select((m, idx) => (m, idx))
                    .Where(x => x.m.Header.ObjectId == srcId && x.m.Header.Opcode == WaylandDataControlClient.SourceDestroyOpcode)
                    .Select(x => x.idx)
                    .DefaultIfEmpty(-1)
                    .First();
                Assert.True(destroyIndex >= 0, $"Source {srcId} should be destroyed");

                var lastOfferOrSet = msgs
                    .Select((m, idx) => (m, idx))
                    .Where(x =>
                        (x.m.Header.ObjectId == srcId && x.m.Header.Opcode == WaylandDataControlClient.SourceOfferOpcode) ||
                        (x.m.Header.ObjectId == transport.ObservedDeviceId &&
                         x.m.Header.Opcode == WaylandDataControlClient.DeviceSetSelectionOpcode &&
                         x.m.Payload.Length == 4 &&
                         WaylandWireProtocol.ReadUInt32Host(x.m.Payload) == srcId))
                    .Max(x => x.idx);

                Assert.True(lastOfferOrSet < destroyIndex, $"SourceDestroy preceded SourceOffer/SetSelection for source {srcId}");
            }
        }

        // 2. Failure after CreateDataSource rolls back failed source and keeps previous source intact
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

            await using var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, await client.ConnectAsync("/run/user/1000/wayland-0", ct));

            Assert.True(await client.TrySetSelectionTextAsync("keep-me", ct: ct));
            var source1Id = transport.SentMessages
                .Where(m => m.Header.ObjectId == transport.ObservedManagerId &&
                            m.Header.Opcode == WaylandDataControlClient.ManagerCreateDataSourceOpcode)
                .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
                .Single();

            transport.OnBeforeSendAsync = (hdr, _, _) =>
            {
                if (hdr.ObjectId != transport.ObservedManagerId &&
                    hdr.ObjectId != source1Id &&
                    hdr.Opcode == WaylandDataControlClient.SourceOfferOpcode)
                {
                    return Task.FromException(new IOException("simulated send failure"));
                }
                return Task.CompletedTask;
            };

            Assert.False(await client.TrySetSelectionTextAsync("fail-me", ct: ct));
            transport.OnBeforeSendAsync = null;

            var source2Id = transport.SentMessages
                .Where(m => m.Header.ObjectId == transport.ObservedManagerId &&
                            m.Header.Opcode == WaylandDataControlClient.ManagerCreateDataSourceOpcode)
                .Select(m => WaylandWireProtocol.ReadUInt32Host(m.Payload))
                .Last();
            Assert.NotEqual(source1Id, source2Id);

            Assert.Contains(transport.SentMessages, m => m.Header.ObjectId == source2Id && m.Header.Opcode == WaylandDataControlClient.SourceDestroyOpcode);
            Assert.DoesNotContain(transport.SentMessages, m => m.Header.ObjectId == source1Id && m.Header.Opcode == WaylandDataControlClient.SourceDestroyOpcode);

            var keepFdWritten = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            const int keepFd = 601;
            transport.OnPipeWritten = (fd, bytes) =>
            {
                if (fd == keepFd) keepFdWritten.TrySetResult(bytes);
            };
            transport.EnqueueServerMessage(
                WaylandWireProtocol.BuildMessage(source1Id, WaylandDataControlClient.SourceSendEventOpcode, w => w.WriteString("text/plain")),
                [keepFd]);
            Assert.Equal("keep-me", Encoding.UTF8.GetString(await keepFdWritten.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)));
        }

        // 3a. DisposeAsync() while ConnectAsync is in flight never throws ObjectDisposedException
        using (var transport = new FakeWaylandTransport { AutoHandshake = false })
        {
            var syncEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.OnBeforeSendAsync = async (hdr, _, token) =>
            {
                if (hdr.ObjectId == WaylandWireProtocol.DisplayObjectId && hdr.Opcode == WaylandWireProtocol.DisplaySyncOpcode)
                {
                    syncEntered.TrySetResult();
                    using var reg = token.Register(() => releaseSync.TrySetCanceled(token));
                    await releaseSync.Task.ConfigureAwait(false);
                }
            };

            var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            var connectTask = client.ConnectAsync("/run/user/1000/wayland-0", ct);
            await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await client.DisposeAsync();
            var cap = await connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(WaylandClipboardCapability.Disconnected, cap);
        }

        // 3b. DisposeAsync() while TrySetSelectionTextAsync holds selectionOpGate never throws ObjectDisposedException
        using (var transport = new FakeWaylandTransport())
        {
            transport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            transport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

            var client = new WaylandDataControlClient(transport: transport, capabilityCallback: _ => { });
            Assert.Equal(WaylandClipboardCapability.AvailableExtDataControl, await client.ConnectAsync("/run/user/1000/wayland-0", ct));

            var offerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOffer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.OnBeforeSendAsync = async (hdr, _, token) =>
            {
                if (hdr.Opcode == WaylandDataControlClient.SourceOfferOpcode)
                {
                    offerEntered.TrySetResult();
                    using var reg = token.Register(() => releaseOffer.TrySetCanceled(token));
                    await releaseOffer.Task.ConfigureAwait(false);
                }
            };

            var setTask = client.TrySetSelectionTextAsync("in-flight", ct: ct);
            await offerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var disposeTask = client.DisposeAsync().AsTask();
            await Task.WhenAll(setTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(await setTask);
        }
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_MultiProfileIsolationAndDisposeWhilePending_DoNotThrowOrCrossDeliver()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Multi-profile token & request path isolation + session-scoped signal filtering
        var (req1, sess1) = XdgPortalGlobalShortcutsClient.CreateDistinctTokens();
        var (req2, sess2) = XdgPortalGlobalShortcutsClient.CreateDistinctTokens();
        Assert.Contains($"_{Environment.ProcessId}_", req1, StringComparison.Ordinal);
        Assert.Contains($"_{Environment.ProcessId}_", sess1, StringComparison.Ordinal);
        Assert.NotEqual(req1, req2);
        Assert.NotEqual(sess1, sess2);

        var ownReqPath = XdgPortalGlobalShortcutsClient.BuildRequestObjectPath(":1.42", req1);
        var foreignReqPath = XdgPortalGlobalShortcutsClient.BuildRequestObjectPath(":1.99", req1);
        Assert.NotEqual(ownReqPath, foreignReqPath);
        Assert.EndsWith("/" + req1, ownReqPath, StringComparison.Ordinal);
        Assert.EndsWith("/" + req1, foreignReqPath, StringComparison.Ordinal);

        var transport = new FakeXdgShortcutsTransport
        {
            Available = true,
            SessionToReturn = new ObjectPath("/org/freedesktop/portal/desktop/session/_1_42/hakata_sess_own"),
            ListedShortcuts = [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick Translate", "CTRL+ALT+t")],
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(transport, _ => { }))
        {
            Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));
            Assert.True(await client.EnsureRegisteredAsync(binding, ct: ct));

            var activatedTokens = new List<string?>();
            var shortcutsChangedCount = 0;
            client.Activated += tok => activatedTokens.Add(tok);
            client.ShortcutsChanged += _ => shortcutsChangedCount++;

            var foreignSession = new ObjectPath("/org/freedesktop/portal/desktop/session/_1_99/hakata_sess_other");
            transport.RaiseActivated(foreignSession, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "foreign-tok");
            transport.RaiseShortcutsChanged(foreignSession, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Other", "CTRL+ALT+q")]);
            Assert.Empty(activatedTokens);
            Assert.Equal(0, shortcutsChangedCount);

            transport.RaiseActivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "own-tok");
            Assert.Equal(["own-tok"], activatedTokens);

            // Keys still held: GNOME repeats Activated until Deactivated.
            for (var i = 0; i < 5; i++)
                transport.RaiseActivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "repeat");
            Assert.Equal(["own-tok"], activatedTokens);
            transport.RaiseDeactivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId);
            transport.RaiseActivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "second-press");
            Assert.Equal(["own-tok", "second-press"], activatedTokens);

            var contextTokens = new List<string?>();
            client.ContextActivated += tok => contextTokens.Add(tok);
            transport.RaiseActivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.ContextShortcutId, "context-tok");
            transport.RaiseActivated(transport.SessionToReturn, XdgPortalGlobalShortcutsClient.ContextShortcutId, "repeat");
            Assert.Equal(["context-tok"], contextTokens);
            Assert.Equal(["own-tok", "second-press"], activatedTokens);
        }

        // 2. DisposeAsync() while BindShortcutsAsync is pending unwinds cleanly without ObjectDisposedException or RegistrationError
        var bindEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingTransport = new FakeXdgShortcutsTransport
        {
            Available = true,
            ListedShortcuts = [],
            BindAsyncOverride = async token =>
            {
                bindEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                return (0u, []);
            },
        };

        var pendingClient = new XdgPortalGlobalShortcutsClient(pendingTransport, _ => { });
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var pendingBinding, out _));
        var registerTask = pendingClient.EnsureRegisteredAsync(pendingBinding, ct: ct);
        await bindEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await pendingClient.DisposeAsync();
        var regResult = await registerTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(regResult);
        Assert.Null(pendingClient.RegistrationError);
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandLifecycle_CoversOnboardingDeferralErrorsSuspendResumeSecretHintSingleInstanceAndRapidDetach()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. BuildSensitiveDataTransfer attaches x-kde-passwordManagerHint ("secret") alongside UTF-8 text
        using (var transfer = GlobalHotkeyService.BuildSensitiveDataTransfer("api-key-secret"))
        {
            Assert.Contains(DataFormat.Text, transfer.Formats);
            Assert.Contains(GlobalHotkeyService.SecretHintFormat, transfer.Formats);
            Assert.Equal("api-key-secret", transfer.TryGetText());
            var hintBytes = transfer.TryGetValue(GlobalHotkeyService.SecretHintFormat);
            Assert.NotNull(hintBytes);
            Assert.Equal(WaylandDataControlClient.SecretHintValue, Encoding.UTF8.GetString(hintBytes!));
        }

        // 2. Onboarding deferral -> BindShortcuts after OnboardingCompleted -> SuspendHotkey / ResumeHotkey -> SingleInstanceBridge -> Rapid Attach/Detach
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = false,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "", // the default on Wayland
                DoubleCopyEnabled = true,
            };
            var settingsService = new SettingsService(settings);

            var waylandTransport = new FakeWaylandTransport();
            waylandTransport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
            waylandTransport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

            var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var boundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var portalTransport = new FakeXdgShortcutsTransport
            {
                Available = true,
                ListedShortcuts = [],
                BoundShortcuts = [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick Translate", "CTRL+ALT+t")],
                OnProbe = () => probed.TrySetResult(),
                OnBind = () => boundTcs.TrySetResult(),
                OnCloseSession = () => closedTcs.TrySetResult(),
            };

            var hostWindow = new Window { Width = 200, Height = 120 };
            hostWindow.Show();
            Pump(4);

            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, waylandTransport, _ => { }),
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(portalTransport, _ => { }));

            try
            {
                service.Attach(hostWindow);
                await probed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Pump(4);

                Assert.True(settings.NeedsOnboarding);
                Assert.Equal(0, portalTransport.BindShortcutsCallCount);
                Assert.Null(service.RegistrationError);

                // Completing onboarding and saving triggers BindShortcuts
                settings.OnboardingCompleted = true;
                settingsService.Save();
                for (var i = 0; i < 40 && !boundTcs.Task.IsCompleted; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                await boundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(1, portalTransport.BindShortcutsCallCount);
                Assert.Null(service.RegistrationError);

                // SuspendHotkey closes the active portal session; ResumeHotkey re-registers
                service.SuspendHotkey();
                await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(1, portalTransport.CloseSessionCallCount);

                var rebindTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                portalTransport.ListedShortcuts = [];
                portalTransport.OnBind = () => rebindTcs.TrySetResult();
                service.ResumeHotkey();
                await rebindTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(2, portalTransport.BindShortcutsCallCount);

                // SingleInstanceBridge.RequestQuickTranslate("tok-123") -> QuickTranslateRequested carries ActivationToken == "tok-123"
                var qtTcs = new TaskCompletionSource<QuickTranslateTrigger>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnQuickTranslate(QuickTranslateTrigger trig) => qtTcs.TrySetResult(trig);
                service.QuickTranslateRequested += OnQuickTranslate;
                try
                {
                    SingleInstanceBridge.RequestQuickTranslate("tok-123");
                    for (var i = 0; i < 40 && !qtTcs.Task.IsCompleted; i++)
                    {
                        Pump(1);
                        await Task.Delay(10, ct);
                    }
                    var trigger = await qtTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.Equal("tok-123", trigger.ActivationToken);
                }
                finally
                {
                    service.QuickTranslateRequested -= OnQuickTranslate;
                }

                // Rapid Attach/Detach/Dispose cycles never throw ObjectDisposedException
                for (var cycle = 0; cycle < 8; cycle++)
                {
                    service.Attach(hostWindow);
                    service.ApplySettings();
                    service.Detach();
                    Pump(1);
                }
            }
            finally
            {
                hostWindow.Close();
            }
        });

        // 3. Portal unavailable sets RegistrationError == null; user bind cancel sets Services_Hotkey_WaylandBindCancelled
        var readySettings = new SettingsService(new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
            GlobalHotkeyEnabled = true,
            GlobalHotkey = "Ctrl+Alt+T",
        });

        var host2 = new Window { Width = 200, Height = 120 };
        host2.Show();
        Pump(4);
        try
        {
            var unavailableProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unavailablePortal = new FakeXdgShortcutsTransport
            {
                Available = false,
                OnProbe = () => unavailableProbe.TrySetResult(),
            };
            using (var svcUnavailable = new GlobalHotkeyService(
                readySettings,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, new FakeWaylandTransport(), _ => { }),
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(unavailablePortal, _ => { })))
            {
                svcUnavailable.Attach(host2);
                await unavailableProbe.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Pump(4);
                Assert.Null(svcUnavailable.RegistrationError);
            }

            var cancelStatusTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledPortal = new FakeXdgShortcutsTransport
            {
                Available = true,
                ListedShortcuts = [],
                BindResponse = 1,
            };
            using (var svcCancelled = new GlobalHotkeyService(
                readySettings,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, new FakeWaylandTransport(), _ => { }),
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(cancelledPortal, _ => { })))
            {
                svcCancelled.RegistrationStatusChanged += err =>
                {
                    if (!string.IsNullOrEmpty(err))
                        cancelStatusTcs.TrySetResult(err);
                };
                svcCancelled.Attach(host2);
                for (var i = 0; i < 40 && !cancelStatusTcs.Task.IsCompleted; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                var errorText = await cancelStatusTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(Loc.T("Services_Hotkey_WaylandBindCancelled"), errorText);
                Assert.Equal(Loc.T("Services_Hotkey_WaylandBindCancelled"), svcCancelled.RegistrationError);
            }
        }
        finally
        {
            host2.Close();
        }
    }

    [Fact]
    public async Task AsyncClients_ConcurrentDisposeAndCreateLinkedTokenSourceRace_NeverThrowObjectDisposedException()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));

        for (var i = 0; i < 25; i++)
        {
            // 1. WaylandDataControlClient: concurrent ConnectAsync + two DisposeAsync() calls
            using (var connectTransport = new FakeWaylandTransport { AutoHandshake = false })
            {
                var waylandConnectClient = new WaylandDataControlClient(transport: connectTransport, capabilityCallback: _ => { });
                var connectTask = waylandConnectClient.ConnectAsync("/run/user/1000/wayland-0", ct);
                var d1 = waylandConnectClient.DisposeAsync().AsTask();
                var d2 = waylandConnectClient.DisposeAsync().AsTask();
                await Task.WhenAll(connectTask, d1, d2).WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // 2. WaylandDataControlClient: connected client with concurrent TrySetSelectionTextAsync + two DisposeAsync() calls
            using (var setTransport = new FakeWaylandTransport())
            {
                setTransport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
                setTransport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);
                var waylandSetClient = new WaylandDataControlClient(transport: setTransport, capabilityCallback: _ => { });
                await waylandSetClient.ConnectAsync("/run/user/1000/wayland-0", ct);

                var setTask = waylandSetClient.TrySetSelectionTextAsync("race", ct: ct);
                var d1 = waylandSetClient.DisposeAsync().AsTask();
                var d2 = waylandSetClient.DisposeAsync().AsTask();
                await Task.WhenAll(setTask, d1, d2).WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            // 3. XdgPortalGlobalShortcutsClient: concurrent ProbeAvailabilityAsync + EnsureRegisteredAsync + two DisposeAsync() calls
            var portalTransport = new FakeXdgShortcutsTransport
            {
                Available = true,
                ListedShortcuts = [],
                BindResponse = 0,
            };
            var portalClient = new XdgPortalGlobalShortcutsClient(portalTransport, _ => { });
            var probeTask = portalClient.ProbeAvailabilityAsync(ct);
            var regTask = portalClient.EnsureRegisteredAsync(binding, ct: ct);
            var pd1 = portalClient.DisposeAsync().AsTask();
            var pd2 = portalClient.DisposeAsync().AsTask();
            await Task.WhenAll(probeTask, regTask, pd1, pd2).WaitAsync(TimeSpan.FromSeconds(5), ct);

            // 4. LinuxTrayWatcherProbe: concurrent StartAsync + ProbeOnceAsync + two DisposeAsync() calls
            var trayProbe = new LinuxTrayWatcherProbe(
                customProbe: async token =>
                {
                    await Task.Yield();
                    return token.IsCancellationRequested ? null : true;
                },
                availabilityCallback: _ => { });
            var startTask = trayProbe.StartAsync(ct);
            var onceTask = trayProbe.ProbeOnceAsync(ct);
            var td1 = trayProbe.DisposeAsync().AsTask();
            var td2 = trayProbe.DisposeAsync().AsTask();
            await Task.WhenAll(startTask, onceTask, td1, td2).WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandPasteToWindowAsync_RejectsForeignHandleAndAcceptsZeroHandle()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            OnboardingCompleted = true,
        };
        var settingsService = new SettingsService(settings);
        var waylandTransport = new FakeWaylandTransport();
        waylandTransport.AddGlobal(1, WaylandDataControlClient.WlSeatInterface, 5);
        waylandTransport.AddGlobal(2, WaylandDataControlClient.ExtDataControlManagerInterface, 1);

        var clipHost = new Window { Width = 200, Height = 120 };
        clipHost.Show();
        Pump(4);
        var clipboard = clipHost.Clipboard!;
        await clipboard.SetTextAsync("sentinel");

        using var service = new GlobalHotkeyService(
            settingsService,
            isNativeWaylandOverride: () => true,
            createWaylandDataControl: (dc, own) => new WaylandDataControlClient(dc, own, waylandTransport, _ => { }),
            createPortalClient: () => new XdgPortalGlobalShortcutsClient(new FakeXdgShortcutsTransport { Available = false }, _ => { }));
        try
        {
            service.Attach(clipHost);
            Pump(4);

            // Non-zero foreign window handle on native Wayland cannot synthesize paste -> returns false without mutating clipboard
            var foreignOk = await service.PasteToWindowAsync(new IntPtr(0x123456), "hello", clipboard);
            Assert.False(foreignOk);
            Assert.Equal("sentinel", await clipboard.TryGetTextAsync());
            Assert.DoesNotContain(
                waylandTransport.SentMessages,
                m => m.Header.ObjectId == waylandTransport.ObservedDeviceId &&
                     m.Header.Opcode == WaylandDataControlClient.DeviceSetSelectionOpcode);

            // Zero window handle on native Wayland writes to clipboard and returns true
            var zeroOk = await service.PasteToWindowAsync(IntPtr.Zero, "hello", clipboard);
            Assert.True(zeroOk);
            Assert.Equal("hello", await clipboard.TryGetTextAsync());
        }
        finally
        {
            service.Detach();
            clipHost.Close();
        }
    }
}
