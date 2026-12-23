using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>
/// Pure Wayland data-control client supporting <c>ext_data_control_manager_v1</c> (preferred)
/// and <c>zwlr_data_control_manager_v1</c> (fallback) over <see cref="WaylandWireProtocol"/>.
/// Provides background clipboard read/write/clear, lazy primary-selection capture, secret-hint
/// exclusion, and double-copy detection without X11/XWayland.
/// </summary>
public sealed class WaylandDataControlClient : IAsyncDisposable, IDisposable
{
    public const string WlSeatInterface = "wl_seat";
    public const string ExtDataControlManagerInterface = "ext_data_control_manager_v1";
    public const string WlrDataControlManagerInterface = "zwlr_data_control_manager_v1";
    public const string SecretHintMimeType = "x-kde-passwordManagerHint";
    public const string SecretHintValue = "secret";
    public const int MaxClipboardReadBytes = 512 * 1024;
    public static readonly TimeSpan ClipboardReadTimeout = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan ClipboardWriteTimeout = TimeSpan.FromMilliseconds(500);

    // Manager requests (identical opcodes for ext_data_control_manager_v1 and zwlr_data_control_manager_v1)
    public const ushort ManagerCreateDataSourceOpcode = 0;
    public const ushort ManagerGetDataDeviceOpcode = 1;
    public const ushort ManagerDestroyOpcode = 2;

    // Device requests
    public const ushort DeviceSetSelectionOpcode = 0;
    public const ushort DeviceDestroyOpcode = 1;
    public const ushort DeviceSetPrimarySelectionOpcode = 2;

    // Device events
    public const ushort DeviceDataOfferEventOpcode = 0;
    public const ushort DeviceSelectionEventOpcode = 1;
    public const ushort DeviceFinishedEventOpcode = 2;
    public const ushort DevicePrimarySelectionEventOpcode = 3;

    // Offer requests & events
    public const ushort OfferReceiveOpcode = 0;
    public const ushort OfferDestroyOpcode = 1;
    public const ushort OfferMimeEventOpcode = 0;

    // Source requests & events
    public const ushort SourceOfferOpcode = 0;
    public const ushort SourceDestroyOpcode = 1;
    public const ushort SourceSendEventOpcode = 0;
    public const ushort SourceCancelledEventOpcode = 1;

    sealed class OfferState
    {
        public required uint Id { get; init; }
        public HashSet<string> MimeTypes { get; } = new(StringComparer.Ordinal);
        public int ActiveReads;
        public bool Superseded;
        public bool Destroyed;
    }

    sealed class SourceState
    {
        public required uint Id { get; init; }
        public required byte[] TextBytes { get; init; }
        public required bool Sensitive { get; init; }
        public bool Cancelled;
        public bool Destroyed;
    }

    readonly DoubleCopyDetector? doubleCopyDetector;
    readonly Func<bool>? isOwnWindowActive;
    readonly IWaylandTransport transport;
    readonly bool ownsTransport;
    readonly Action<WaylandClipboardCapability> capabilityCallback;
    readonly SemaphoreSlim sendGate = new(1, 1);
    readonly SemaphoreSlim selectionOpGate = new(1, 1);
    readonly CancellationTokenSource disposeCts = new();
    readonly Lock stateGate = new();
    readonly Dictionary<uint, OfferState> offers = new();
    readonly Dictionary<uint, SourceState> sources = new();
    readonly Queue<int> pendingReceivedFds = new();
    readonly List<Task> backgroundTasks = new();

    uint nextObjectId = 2; // 1 is wl_display
    uint registryId;
    uint seatGlobalName;
    uint seatMaxVersion;
    uint seatId;
    uint extManagerGlobalName;
    uint extManagerMaxVersion;
    uint wlrManagerGlobalName;
    uint wlrManagerMaxVersion;
    uint managerId;
    uint managerVersion;
    uint deviceId;
    OfferState? currentSelectionOffer;
    OfferState? currentPrimaryOffer;
    SourceState? activeSource;

    TaskCompletionSource? handshakeSyncTcs;
    uint handshakeSyncCallbackId;
    CancellationTokenSource? loopCts;
    Task? receiveLoopTask;
    int disposedFlag;

    bool disposed => Volatile.Read(ref disposedFlag) != 0;

    public WaylandDataControlClient(
        DoubleCopyDetector? doubleCopyDetector = null,
        Func<bool>? isOwnWindowActive = null,
        IWaylandTransport? transport = null,
        Action<WaylandClipboardCapability>? capabilityCallback = null)
    {
        this.doubleCopyDetector = doubleCopyDetector;
        this.isOwnWindowActive = isOwnWindowActive;
        if (transport is null)
        {
            this.transport = OperatingSystem.IsLinux()
                ? new UnixWaylandTransport()
                : new NoOpWaylandTransport();
            ownsTransport = true;
        }
        else
        {
            this.transport = transport;
            ownsTransport = false;
        }

        this.capabilityCallback = capabilityCallback ?? (c => LinuxSession.SetBackgroundClipboardCapability(c));
    }

    public WaylandClipboardCapability Capability { get; private set; } = WaylandClipboardCapability.Disconnected;

    public bool IsConnected => !disposed && transport.IsConnected;

    public bool HasDataControl =>
        Capability is WaylandClipboardCapability.AvailableExtDataControl
            or WaylandClipboardCapability.AvailableWlrDataControl;

    public bool MonitorDoubleCopy { get; set; } = true;

    public event Action<WaylandClipboardCapability>? CapabilityChanged;

    public event Action<string>? DoubleCopyTriggered;

    public async Task<WaylandClipboardCapability> ConnectAsync(string? socketPath = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await DisconnectCoreAsync().ConfigureAwait(false);
            if (disposed)
                return WaylandClipboardCapability.Disconnected;

            if (!transport.IsConnected)
            {
                var resolvedPath = socketPath ?? LinuxSession.ResolveWaylandSocketPath();
                if (string.IsNullOrWhiteSpace(resolvedPath))
                {
                    SetCapability(WaylandClipboardCapability.Disconnected);
                    return Capability;
                }

                try
                {
                    await transport.ConnectAsync(resolvedPath, linkedCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    SetCapability(WaylandClipboardCapability.Disconnected);
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warn("connecting to the Wayland clipboard failed", ex);
                    SetCapability(WaylandClipboardCapability.Disconnected);
                    return Capability;
                }
            }

            try
            {
                uint regId;
                uint syncId;
                TaskCompletionSource syncTcs;
                lock (stateGate)
                {
                    regId = AllocateObjectIdLocked();
                    syncId = AllocateObjectIdLocked();
                    registryId = regId;
                    handshakeSyncCallbackId = syncId;
                    syncTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    handshakeSyncTcs = syncTcs;
                }

                await SendWireMessageAsync(WaylandWireProtocol.EncodeDisplayGetRegistry(regId), ct: linkedCt).ConfigureAwait(false);
                await SendWireMessageAsync(WaylandWireProtocol.EncodeDisplaySync(syncId), ct: linkedCt).ConfigureAwait(false);

                loopCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
                receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(loopCts.Token), CancellationToken.None);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await syncTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);

                WaylandClipboardCapability selectedCapability;
                uint selectedGlobalName;
                string selectedInterface;
                uint selectedVersion;
                uint bindSeatGlobal;
                uint bindSeatVersion;

                lock (stateGate)
                {
                    bindSeatGlobal = seatGlobalName;
                    bindSeatVersion = seatMaxVersion == 0 ? 1u : Math.Min(seatMaxVersion, 1u);

                    if (extManagerGlobalName != 0)
                    {
                        selectedCapability = WaylandClipboardCapability.AvailableExtDataControl;
                        selectedGlobalName = extManagerGlobalName;
                        selectedInterface = ExtDataControlManagerInterface;
                        selectedVersion = Math.Min(Math.Max(extManagerMaxVersion, 1u), 1u);
                    }
                    else if (wlrManagerGlobalName != 0)
                    {
                        selectedCapability = WaylandClipboardCapability.AvailableWlrDataControl;
                        selectedGlobalName = wlrManagerGlobalName;
                        selectedInterface = WlrDataControlManagerInterface;
                        selectedVersion = Math.Min(Math.Max(wlrManagerMaxVersion, 1u), 2u);
                    }
                    else
                    {
                        selectedCapability = WaylandClipboardCapability.UnsupportedByCompositor;
                        selectedGlobalName = 0;
                        selectedInterface = "";
                        selectedVersion = 0;
                    }
                }

                if (selectedCapability == WaylandClipboardCapability.UnsupportedByCompositor || bindSeatGlobal == 0)
                {
                    var finalCap = selectedCapability == WaylandClipboardCapability.UnsupportedByCompositor
                        ? WaylandClipboardCapability.UnsupportedByCompositor
                        : WaylandClipboardCapability.Disconnected;
                    SetCapability(finalCap);
                    return Capability;
                }

                uint newSeatId;
                uint newManagerId;
                uint newDeviceId;
                lock (stateGate)
                {
                    newSeatId = AllocateObjectIdLocked();
                    newManagerId = AllocateObjectIdLocked();
                    newDeviceId = AllocateObjectIdLocked();
                    seatId = newSeatId;
                    managerId = newManagerId;
                    managerVersion = selectedVersion;
                    deviceId = newDeviceId;
                }

                await SendWireMessageAsync(
                    WaylandWireProtocol.EncodeRegistryBind(regId, bindSeatGlobal, WlSeatInterface, bindSeatVersion, newSeatId),
                    ct: linkedCt).ConfigureAwait(false);

                await SendWireMessageAsync(
                    WaylandWireProtocol.EncodeRegistryBind(regId, selectedGlobalName, selectedInterface, selectedVersion, newManagerId),
                    ct: linkedCt).ConfigureAwait(false);

                await SendWireMessageAsync(
                    WaylandWireProtocol.BuildMessage(newManagerId, ManagerGetDataDeviceOpcode, w =>
                    {
                        w.WriteUInt32(newDeviceId);
                        w.WriteUInt32(newSeatId);
                    }),
                    ct: linkedCt).ConfigureAwait(false);

                SetCapability(selectedCapability);
                return Capability;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await DisconnectCoreAsync().ConfigureAwait(false);
                SetCapability(WaylandClipboardCapability.Disconnected);
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("setting up the Wayland clipboard failed", ex);
                await DisconnectCoreAsync().ConfigureAwait(false);
                SetCapability(WaylandClipboardCapability.Disconnected);
                return Capability;
            }
        }
        catch (ObjectDisposedException)
        {
            SetCapability(WaylandClipboardCapability.Disconnected);
            return WaylandClipboardCapability.Disconnected;
        }
        finally
        {
            linked?.Dispose();
        }
    }

    public Task<string?> TryReadSelectionTextAsync(CancellationToken ct = default)
    {
        OfferState? offer;
        lock (stateGate)
        {
            if (disposed || !HasDataControl)
                return Task.FromResult<string?>(null);
            offer = currentSelectionOffer;
            if (offer is null || offer.Destroyed)
                return Task.FromResult<string?>(null);
            offer.ActiveReads++;
        }

        return ReadOfferTextWithReleaseAsync(offer, isPrimarySelection: false, ct);
    }

    public Task<string?> TryReadPrimarySelectionTextAsync(CancellationToken ct = default)
    {
        OfferState? offer;
        lock (stateGate)
        {
            if (disposed || !HasDataControl)
                return Task.FromResult<string?>(null);
            offer = currentPrimaryOffer;
            if (offer is null || offer.Destroyed)
                return Task.FromResult<string?>(null);
            offer.ActiveReads++;
        }

        return ReadOfferTextWithReleaseAsync(offer, isPrimarySelection: true, ct);
    }

    public async Task<bool> TrySetSelectionTextAsync(string text, bool sensitive = false, CancellationToken ct = default)
    {
        if (disposed || !IsConnected || !HasDataControl || string.IsNullOrEmpty(text))
            return false;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await selectionOpGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (disposed || !IsConnected || !HasDataControl)
                    return false;

                uint currentManagerId;
                uint currentDeviceId;
                uint newSourceId;
                SourceState? previousSource;

                var utf8Bytes = Encoding.UTF8.GetBytes(text);
                SourceState newSource;

                lock (stateGate)
                {
                    if (disposed || managerId == 0 || deviceId == 0)
                    {
                        CryptographicOperations.ZeroMemory(utf8Bytes);
                        return false;
                    }

                    currentManagerId = managerId;
                    currentDeviceId = deviceId;
                    newSourceId = AllocateObjectIdLocked();
                    newSource = new SourceState
                    {
                        Id = newSourceId,
                        TextBytes = utf8Bytes,
                        Sensitive = sensitive,
                    };

                    previousSource = activeSource;
                    sources[newSourceId] = newSource;
                }

                var createdOnServer = false;
                try
                {
                    await SendWireMessageAsync(
                        WaylandWireProtocol.BuildMessage(currentManagerId, ManagerCreateDataSourceOpcode, w => w.WriteUInt32(newSourceId)),
                        ct: linkedCt).ConfigureAwait(false);
                    createdOnServer = true;

                    await SendWireMessageAsync(
                        WaylandWireProtocol.BuildMessage(newSourceId, SourceOfferOpcode, w => w.WriteString("text/plain;charset=utf-8")),
                        ct: linkedCt).ConfigureAwait(false);

                    await SendWireMessageAsync(
                        WaylandWireProtocol.BuildMessage(newSourceId, SourceOfferOpcode, w => w.WriteString("text/plain")),
                        ct: linkedCt).ConfigureAwait(false);

                    if (sensitive)
                    {
                        await SendWireMessageAsync(
                            WaylandWireProtocol.BuildMessage(newSourceId, SourceOfferOpcode, w => w.WriteString(SecretHintMimeType)),
                            ct: linkedCt).ConfigureAwait(false);
                    }

                    doubleCopyDetector?.SuppressFor(TimeSpan.FromMilliseconds(600), DateTimeOffset.UtcNow);

                    await SendWireMessageAsync(
                        WaylandWireProtocol.BuildMessage(currentDeviceId, DeviceSetSelectionOpcode, w => w.WriteUInt32(newSourceId)),
                        ct: linkedCt).ConfigureAwait(false);

                    lock (stateGate)
                    {
                        if (!disposed && !newSource.Cancelled && !newSource.Destroyed)
                            activeSource = newSource;
                    }

                    if (previousSource is not null && !ReferenceEquals(previousSource, newSource))
                        await DestroyAndZeroSourceAsync(previousSource, sendDestroyIfNeeded: true).ConfigureAwait(false);

                    doubleCopyDetector?.SuppressFor(TimeSpan.FromMilliseconds(450), DateTimeOffset.UtcNow);
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Debug($"writing to the Wayland clipboard failed: {ex.Message}");
                    await DestroyAndZeroSourceAsync(newSource, sendDestroyIfNeeded: createdOnServer).ConfigureAwait(false);
                    return false;
                }
            }
            finally
            {
                selectionOpGate.Release();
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

    public Task<bool> TryClearSelectionAsync(CancellationToken ct = default) =>
        ClearSelectionAsync(onlyIfText: null, ct);

    /// <summary>Clears the clipboard only while it still holds this text, written by this client.</summary>
    public Task<bool> TryClearOwnTextAsync(string text, CancellationToken ct = default) =>
        ClearSelectionAsync(onlyIfText: text, ct);

    async Task<bool> ClearSelectionAsync(string? onlyIfText, CancellationToken ct)
    {
        if (disposed || !IsConnected || !HasDataControl)
            return false;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            await selectionOpGate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (disposed || !IsConnected || !HasDataControl)
                    return false;

                uint currentDeviceId;
                SourceState? previousSource;
                lock (stateGate)
                {
                    if (disposed || deviceId == 0)
                        return false;
                    if (onlyIfText is not null && !OwnsSelectionLocked(onlyIfText))
                        return false;
                    currentDeviceId = deviceId;
                    previousSource = activeSource;
                }

                try
                {
                    doubleCopyDetector?.SuppressFor(TimeSpan.FromMilliseconds(450), DateTimeOffset.UtcNow);

                    await SendWireMessageAsync(
                        WaylandWireProtocol.BuildMessage(currentDeviceId, DeviceSetSelectionOpcode, w => w.WriteUInt32(0)),
                        ct: linkedCt).ConfigureAwait(false);

                    lock (stateGate)
                    {
                        if (ReferenceEquals(activeSource, previousSource))
                            activeSource = null;
                    }

                    if (previousSource is not null)
                        await DestroyAndZeroSourceAsync(previousSource, sendDestroyIfNeeded: true).ConfigureAwait(false);

                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
            finally
            {
                selectionOpGate.Release();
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

    /// <summary>False as well when another app has taken the clipboard over: the compositor cancels the source then.</summary>
    bool OwnsSelectionLocked(string text) =>
        activeSource is { Cancelled: false, Destroyed: false } source &&
        source.TextBytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(text));

    internal async Task ProcessMessageAsync(
        WaylandMessageHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default,
        bool awaitMonitoring = true)
    {
        var payloadSpan = payload.Span;

        if (header.ObjectId == WaylandWireProtocol.DisplayObjectId)
        {
            if (header.Opcode == WaylandWireProtocol.DisplayErrorEventOpcode)
            {
                _ = WaylandWireProtocol.TryParseDisplayError(payloadSpan, out _, out _, out _);
                TaskCompletionSource? sync;
                lock (stateGate)
                {
                    sync = handshakeSyncTcs;
                    handshakeSyncTcs = null;
                }
                sync?.TrySetException(new InvalidOperationException("Wayland compositor protocol error."));
            }
            else if (header.Opcode == WaylandWireProtocol.DisplayDeleteIdEventOpcode &&
                     WaylandWireProtocol.TryParseDisplayDeleteId(payloadSpan, out var deletedId))
            {
                lock (stateGate)
                {
                    if (sources.TryGetValue(deletedId, out var deletedSource) && deletedSource.Destroyed)
                        sources.Remove(deletedId);
                }
            }
            return;
        }

        uint regId;
        uint syncId;
        uint devId;
        lock (stateGate)
        {
            regId = registryId;
            syncId = handshakeSyncCallbackId;
            devId = deviceId;
        }

        if (syncId != 0 && header.ObjectId == syncId && header.Opcode == WaylandWireProtocol.CallbackDoneEventOpcode)
        {
            TaskCompletionSource? sync;
            lock (stateGate)
            {
                sync = handshakeSyncTcs;
                handshakeSyncTcs = null;
                handshakeSyncCallbackId = 0;
            }
            sync?.TrySetResult();
            return;
        }

        if (regId != 0 && header.ObjectId == regId)
        {
            if (header.Opcode == WaylandWireProtocol.RegistryGlobalEventOpcode &&
                WaylandWireProtocol.TryParseRegistryGlobal(payloadSpan, out var global))
            {
                lock (stateGate)
                {
                    if (string.Equals(global.Interface, WlSeatInterface, StringComparison.Ordinal) && seatGlobalName == 0)
                    {
                        seatGlobalName = global.Name;
                        seatMaxVersion = global.Version;
                    }
                    else if (string.Equals(global.Interface, ExtDataControlManagerInterface, StringComparison.Ordinal) && extManagerGlobalName == 0)
                    {
                        extManagerGlobalName = global.Name;
                        extManagerMaxVersion = global.Version;
                    }
                    else if (string.Equals(global.Interface, WlrDataControlManagerInterface, StringComparison.Ordinal) && wlrManagerGlobalName == 0)
                    {
                        wlrManagerGlobalName = global.Name;
                        wlrManagerMaxVersion = global.Version;
                    }
                }
            }
            else if (header.Opcode == WaylandWireProtocol.RegistryGlobalRemoveEventOpcode &&
                     WaylandWireProtocol.TryParseRegistryGlobalRemove(payloadSpan, out var removedName))
            {
                lock (stateGate)
                {
                    if (removedName == extManagerGlobalName) extManagerGlobalName = 0;
                    if (removedName == wlrManagerGlobalName) wlrManagerGlobalName = 0;
                    if (removedName == seatGlobalName) seatGlobalName = 0;
                }
            }
            return;
        }

        if (devId != 0 && header.ObjectId == devId)
        {
            await HandleDeviceEventAsync(header.Opcode, payload, ct, awaitMonitoring).ConfigureAwait(false);
            return;
        }

        OfferState? offerMatch = null;
        SourceState? sourceMatch = null;
        lock (stateGate)
        {
            offers.TryGetValue(header.ObjectId, out offerMatch);
            if (offerMatch is null)
                sources.TryGetValue(header.ObjectId, out sourceMatch);
        }

        if (offerMatch is not null)
        {
            if (header.Opcode == OfferMimeEventOpcode)
            {
                var reader = new WaylandWireReader(payloadSpan);
                if (reader.TryReadString(out var mime) && !string.IsNullOrWhiteSpace(mime))
                {
                    lock (stateGate)
                    {
                        offerMatch.MimeTypes.Add(mime);
                    }
                }
            }
            return;
        }

        if (sourceMatch is not null)
        {
            await HandleSourceEventAsync(sourceMatch, header.Opcode, payload, ct).ConfigureAwait(false);
        }
    }

    internal async Task WaitForPendingTasksAsync()
    {
        Task[] snapshot;
        lock (stateGate)
        {
            snapshot = backgroundTasks.ToArray();
        }

        if (snapshot.Length > 0)
            await Task.WhenAll(snapshot).ConfigureAwait(false);
    }

    async Task HandleDeviceEventAsync(
        ushort opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct,
        bool awaitMonitoring)
    {
        var reader = new WaylandWireReader(payload.Span);
        switch (opcode)
        {
            case DeviceDataOfferEventOpcode:
            {
                if (!reader.TryReadUInt32(out var offerId) || offerId == 0)
                    return;

                OfferState? evicted = null;
                lock (stateGate)
                {
                    if (!offers.ContainsKey(offerId))
                    {
                        offers[offerId] = new OfferState { Id = offerId };
                    }
                    // Bound unreferenced pending offers defensively against a misbehaving compositor.
                    if (offers.Count > 32)
                    {
                        foreach (var kv in offers)
                        {
                            if (!ReferenceEquals(kv.Value, currentSelectionOffer) &&
                                !ReferenceEquals(kv.Value, currentPrimaryOffer) &&
                                kv.Value.ActiveReads == 0)
                            {
                                evicted = kv.Value;
                                evicted.Superseded = true;
                                break;
                            }
                        }
                    }
                }

                if (evicted is not null)
                    await TryDestroyOfferIfReadyAsync(evicted).ConfigureAwait(false);
                break;
            }

            case DeviceSelectionEventOpcode:
            {
                if (!reader.TryReadUInt32(out var offerId))
                    return;

                OfferState? previous;
                OfferState? next = null;
                OfferState? unusedOffer = null;
                bool shouldMonitor;

                lock (stateGate)
                {
                    previous = currentSelectionOffer;
                    if (offerId != 0 && offers.TryGetValue(offerId, out next))
                    {
                        if (!HasAnyTextMimeTypeLocked(next))
                        {
                            currentSelectionOffer = null;
                            next.Superseded = true;
                            unusedOffer = next;
                            next = null;
                        }
                        else
                        {
                            currentSelectionOffer = next;
                        }
                    }
                    else
                    {
                        currentSelectionOffer = null;
                    }

                    if (previous is not null &&
                        !ReferenceEquals(previous, next) &&
                        !ReferenceEquals(previous, currentPrimaryOffer))
                    {
                        previous.Superseded = true;
                    }
                    else
                    {
                        previous = null;
                    }

                    shouldMonitor = next is not null &&
                        MonitorDoubleCopy &&
                        doubleCopyDetector is not null &&
                        !(isOwnWindowActive?.Invoke() ?? false);

                    if (shouldMonitor && next is not null)
                        next.ActiveReads++;
                }

                if (previous is not null)
                    await TryDestroyOfferIfReadyAsync(previous).ConfigureAwait(false);
                if (unusedOffer is not null)
                    await TryDestroyOfferIfReadyAsync(unusedOffer).ConfigureAwait(false);

                if (shouldMonitor && next is not null)
                {
                    if (awaitMonitoring)
                    {
                        await HandleSelectionDoubleCopyAsync(next, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        TrackBackgroundTask(Task.Run(() => HandleSelectionDoubleCopyAsync(next, ct), CancellationToken.None));
                    }
                }
                break;
            }

            case DevicePrimarySelectionEventOpcode:
            {
                // Primary selection MUST NEVER feed DoubleCopyDetector or raise DoubleCopyTriggered.
                if (!reader.TryReadUInt32(out var offerId))
                    return;

                OfferState? previous;
                OfferState? next = null;
                OfferState? unusedOffer = null;

                lock (stateGate)
                {
                    previous = currentPrimaryOffer;
                    if (offerId != 0 && offers.TryGetValue(offerId, out next))
                    {
                        if (!HasAnyTextMimeTypeLocked(next))
                        {
                            currentPrimaryOffer = null;
                            next.Superseded = true;
                            unusedOffer = next;
                        }
                        else
                        {
                            currentPrimaryOffer = next;
                        }
                    }
                    else
                    {
                        currentPrimaryOffer = null;
                    }

                    if (previous is not null &&
                        !ReferenceEquals(previous, next) &&
                        !ReferenceEquals(previous, currentSelectionOffer))
                    {
                        previous.Superseded = true;
                    }
                    else
                    {
                        previous = null;
                    }
                }

                if (previous is not null)
                    await TryDestroyOfferIfReadyAsync(previous).ConfigureAwait(false);
                if (unusedOffer is not null)
                    await TryDestroyOfferIfReadyAsync(unusedOffer).ConfigureAwait(false);
                break;
            }

            case DeviceFinishedEventOpcode:
            {
                await CleanupAllOffersAndSourcesAsync(sendDestroy: false).ConfigureAwait(false);
                SetCapability(WaylandClipboardCapability.UnsupportedByCompositor);
                break;
            }
        }
    }

    async Task HandleSourceEventAsync(
        SourceState source,
        ushort opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        switch (opcode)
        {
            case SourceSendEventOpcode:
            {
                var fd = DequeuePendingFd();
                bool isDead;
                lock (stateGate)
                    isDead = source.Cancelled || source.Destroyed;

                if (isDead)
                {
                    if (fd >= 0) transport.CloseFd(fd);
                    return;
                }

                var reader = new WaylandWireReader(payload.Span);
                if (!reader.TryReadString(out var mimeType) || string.IsNullOrEmpty(mimeType))
                {
                    if (fd >= 0) transport.CloseFd(fd);
                    return;
                }

                if (fd < 0)
                    return;

                byte[]? toWrite = null;
                var zeroAfterWrite = false;
                lock (stateGate)
                {
                    if (!source.Cancelled && !source.Destroyed)
                    {
                        if (source.Sensitive && string.Equals(mimeType, SecretHintMimeType, StringComparison.Ordinal))
                        {
                            toWrite = Encoding.UTF8.GetBytes(SecretHintValue);
                        }
                        else if (IsTextMimeType(mimeType))
                        {
                            toWrite = (byte[])source.TextBytes.Clone();
                            zeroAfterWrite = source.Sensitive;
                        }
                    }
                }

                if (toWrite is null)
                {
                    transport.CloseFd(fd);
                    return;
                }

                TrackBackgroundTask(Task.Run(async () =>
                {
                    try
                    {
                        await transport.WritePipeBytesAndCloseAsync(fd, toWrite, ClipboardWriteTimeout, ct).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        transport.CloseFd(fd);
                    }
                    finally
                    {
                        if (zeroAfterWrite)
                            CryptographicOperations.ZeroMemory(toWrite);
                    }
                }, CancellationToken.None));
                break;
            }

            case SourceCancelledEventOpcode:
            {
                await DestroyAndZeroSourceAsync(source, sendDestroyIfNeeded: true).ConfigureAwait(false);
                break;
            }
        }
    }

    async Task HandleSelectionDoubleCopyAsync(OfferState offer, CancellationToken ct)
    {
        try
        {
            var text = await ReadOfferTextCoreAsync(offer, isPrimarySelection: false, ct).ConfigureAwait(false);
            if (disposed || string.IsNullOrWhiteSpace(text))
                return;

            if (isOwnWindowActive?.Invoke() ?? false)
                return;

            if (doubleCopyDetector?.OnClipboardText(text, DateTimeOffset.UtcNow) == true)
                DoubleCopyTriggered?.Invoke(text.Trim());
        }
        finally
        {
            await ReleaseOfferReadAsync(offer).ConfigureAwait(false);
        }
    }

    async Task<string?> ReadOfferTextWithReleaseAsync(OfferState offer, bool isPrimarySelection, CancellationToken ct)
    {
        try
        {
            return await ReadOfferTextCoreAsync(offer, isPrimarySelection, ct).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseOfferReadAsync(offer).ConfigureAwait(false);
        }
    }

    async Task<string?> ReadOfferTextCoreAsync(OfferState offer, bool isPrimarySelection, CancellationToken ct)
    {
        bool hasSecretHint;
        string? textMime;
        lock (stateGate)
        {
            if (disposed || offer.Destroyed)
                return null;

            hasSecretHint = offer.MimeTypes.Contains(SecretHintMimeType);
            textMime = SelectPreferredTextMimeLocked(offer);
        }

        if (textMime is null)
            return null;

        if (hasSecretHint)
        {
            var hint = await ReadOfferMimeStringAsync(offer.Id, SecretHintMimeType, maxBytes: 256, ct).ConfigureAwait(false);
            if (string.Equals(hint?.Trim(), SecretHintValue, StringComparison.Ordinal))
            {
                lock (stateGate)
                {
                    if (isPrimarySelection && ReferenceEquals(currentPrimaryOffer, offer))
                        currentPrimaryOffer = null;
                    else if (!isPrimarySelection && ReferenceEquals(currentSelectionOffer, offer))
                        currentSelectionOffer = null;
                    offer.Superseded = true;
                }
                return null;
            }
        }

        return await ReadOfferMimeStringAsync(offer.Id, textMime, MaxClipboardReadBytes, ct).ConfigureAwait(false);
    }

    async Task<string?> ReadOfferMimeStringAsync(uint offerId, string mimeType, int maxBytes, CancellationToken ct)
    {
        if (!transport.IsConnected || !transport.TryCreatePipe(out var readFd, out var writeFd))
            return null;

        try
        {
            var msg = WaylandWireProtocol.BuildMessage(offerId, OfferReceiveOpcode, w => w.WriteString(mimeType));
            await SendWireMessageAsync(msg, fdToSend: writeFd, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn("reading the Wayland clipboard failed", ex);
            transport.CloseFd(writeFd);
            transport.CloseFd(readFd);
            return null;
        }

        // Local writeFd must be closed immediately after SCM_RIGHTS transfer so readFd sees EOF when source finishes.
        transport.CloseFd(writeFd);

        var bytes = await transport.ReadPipeBytesAsync(readFd, maxBytes, ClipboardReadTimeout, ct).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
            return null;

        return Encoding.UTF8.GetString(bytes);
    }

    async Task ReleaseOfferReadAsync(OfferState offer)
    {
        var shouldDestroy = false;
        lock (stateGate)
        {
            if (offer.ActiveReads > 0)
                offer.ActiveReads--;

            shouldDestroy = offer.Superseded && offer.ActiveReads == 0 && !offer.Destroyed;
        }

        if (shouldDestroy)
            await TryDestroyOfferIfReadyAsync(offer).ConfigureAwait(false);
    }

    async Task TryDestroyOfferIfReadyAsync(OfferState offer)
    {
        uint idToDestroy = 0;
        lock (stateGate)
        {
            if (!offer.Destroyed && offer.Superseded && offer.ActiveReads == 0)
            {
                offer.Destroyed = true;
                idToDestroy = offer.Id;
                offers.Remove(offer.Id);
            }
        }

        if (idToDestroy != 0 && IsConnected)
        {
            try
            {
                await SendWireMessageAsync(WaylandWireProtocol.BuildMessage(idToDestroy, OfferDestroyOpcode)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort cleanup if socket closed concurrently.
            }
        }
    }

    async Task DestroyAndZeroSourceAsync(SourceState source, bool sendDestroyIfNeeded)
    {
        uint idToDestroy = 0;
        lock (stateGate)
        {
            source.Cancelled = true;
            ZeroSourceLocked(source);

            if (ReferenceEquals(activeSource, source))
                activeSource = null;

            if (!source.Destroyed)
            {
                source.Destroyed = true;
                if (sendDestroyIfNeeded)
                    idToDestroy = source.Id;
                else
                    sources.Remove(source.Id);
            }
        }

        if (idToDestroy != 0)
        {
            var sentDestroy = false;
            if (IsConnected)
            {
                try
                {
                    await SendWireMessageAsync(WaylandWireProtocol.BuildMessage(idToDestroy, SourceDestroyOpcode)).ConfigureAwait(false);
                    sentDestroy = true;
                }
                catch (Exception)
                {
                    // Socket closed; remove tombstone since delete_id will never arrive.
                }
            }

            if (!sentDestroy)
            {
                lock (stateGate)
                    sources.Remove(idToDestroy);
            }
        }
    }

    static void ZeroSourceLocked(SourceState source)
    {
        if (source.TextBytes.Length > 0)
            CryptographicOperations.ZeroMemory(source.TextBytes);
    }

    async Task RunReceiveLoopAsync(CancellationToken ct)
    {
        var readChunk = new byte[16 * 1024];
        var pending = new List<byte>(16 * 1024);

        try
        {
            while (!ct.IsCancellationRequested && transport.IsConnected)
            {
                var result = await transport.ReceiveAsync(readChunk, ct).ConfigureAwait(false);
                if (result.ReceivedFds.Length > 0)
                {
                    lock (stateGate)
                    {
                        foreach (var fd in result.ReceivedFds)
                            pendingReceivedFds.Enqueue(fd);
                    }
                }

                if (result.BytesRead <= 0)
                    break;

                for (var i = 0; i < result.BytesRead; i++)
                    pending.Add(readChunk[i]);

                var consumed = 0;
                while (pending.Count - consumed >= WaylandMessageHeader.ByteSize)
                {
                    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending)[consumed..];
                    if (!WaylandWireProtocol.TryReadHeader(span, out var header))
                    {
                        pending.Clear();
                        return;
                    }

                    if (span.Length < header.Size)
                        break;

                    var payload = span.Slice(WaylandMessageHeader.ByteSize, header.PayloadSize).ToArray();
                    consumed += header.Size;

                    await ProcessMessageAsync(header, payload, ct, awaitMonitoring: false).ConfigureAwait(false);
                }

                if (consumed > 0)
                    pending.RemoveRange(0, consumed);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose/disconnect.
        }
        catch (Exception ex)
        {
            // Socket disconnected or transport error; degrade cleanly.
            if (!ct.IsCancellationRequested) Log.Warn("the Wayland clipboard connection was lost", ex);
        }
        finally
        {
            TaskCompletionSource? sync;
            lock (stateGate)
            {
                sync = handshakeSyncTcs;
                handshakeSyncTcs = null;
            }
            sync?.TrySetCanceled();

            if (!disposed)
                SetCapability(WaylandClipboardCapability.Disconnected);
        }
    }

    async Task SendWireMessageAsync(byte[] message, int? fdToSend = null, CancellationToken ct = default)
    {
        try
        {
            await sendGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException("Wayland client is disposed.");
        }

        try
        {
            await transport.SendAsync(message, fdToSend, ct).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    async Task DisconnectCoreAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (stateGate)
        {
            cts = loopCts;
            loop = receiveLoopTask;
            loopCts = null;
            receiveLoopTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (Exception) { }
            cts.Dispose();
        }

        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch (Exception) { }
        }

        await WaitForPendingTasksAsync().ConfigureAwait(false);
        await CleanupAllOffersAndSourcesAsync(sendDestroy: false).ConfigureAwait(false);

        lock (stateGate)
        {
            while (pendingReceivedFds.Count > 0)
                transport.CloseFd(pendingReceivedFds.Dequeue());

            registryId = 0;
            seatGlobalName = 0;
            seatMaxVersion = 0;
            seatId = 0;
            extManagerGlobalName = 0;
            extManagerMaxVersion = 0;
            wlrManagerGlobalName = 0;
            wlrManagerMaxVersion = 0;
            managerId = 0;
            managerVersion = 0;
            deviceId = 0;
            handshakeSyncCallbackId = 0;
            handshakeSyncTcs = null;
        }
    }

    async Task CleanupAllOffersAndSourcesAsync(bool sendDestroy)
    {
        OfferState[] allOffers;
        SourceState[] allSources;

        lock (stateGate)
        {
            allOffers = new OfferState[offers.Count];
            offers.Values.CopyTo(allOffers, 0);
            allSources = new SourceState[sources.Count];
            sources.Values.CopyTo(allSources, 0);

            currentSelectionOffer = null;
            currentPrimaryOffer = null;
            activeSource = null;
            foreach (var offer in allOffers)
                offer.Superseded = true;
        }

        foreach (var offer in allOffers)
        {
            if (sendDestroy)
                await TryDestroyOfferIfReadyAsync(offer).ConfigureAwait(false);
            else
            {
                lock (stateGate)
                {
                    offer.Destroyed = true;
                    offers.Remove(offer.Id);
                }
            }
        }

        foreach (var source in allSources)
            await DestroyAndZeroSourceAsync(source, sendDestroyIfNeeded: sendDestroy).ConfigureAwait(false);
    }

    uint AllocateObjectIdLocked()
    {
        var id = nextObjectId;
        nextObjectId = id >= 0xFEFFFFFEu ? 2u : id + 1u;
        return id;
    }

    int DequeuePendingFd()
    {
        lock (stateGate)
            return pendingReceivedFds.Count > 0 ? pendingReceivedFds.Dequeue() : -1;
    }

    void TrackBackgroundTask(Task task)
    {
        lock (stateGate)
        {
            backgroundTasks.RemoveAll(t => t.IsCompleted);
            backgroundTasks.Add(task);
        }
    }

    void SetCapability(WaylandClipboardCapability capability)
    {
        if (Capability == capability)
            return;

        Capability = capability;
        capabilityCallback(capability);
        CapabilityChanged?.Invoke(capability);
    }

    static bool HasAnyTextMimeTypeLocked(OfferState offer) =>
        SelectPreferredTextMimeLocked(offer) is not null;

    static string? SelectPreferredTextMimeLocked(OfferState offer)
    {
        if (offer.MimeTypes.Contains("text/plain;charset=utf-8"))
            return "text/plain;charset=utf-8";
        if (offer.MimeTypes.Contains("text/plain;charset=UTF-8"))
            return "text/plain;charset=UTF-8";
        if (offer.MimeTypes.Contains("text/plain"))
            return "text/plain";
        if (offer.MimeTypes.Contains("UTF8_STRING"))
            return "UTF8_STRING";
        return null;
    }

    static bool IsTextMimeType(string mimeType) =>
        string.Equals(mimeType, "text/plain;charset=utf-8", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mimeType, "text/plain", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mimeType, "UTF8_STRING", StringComparison.Ordinal);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
            return;

        try { disposeCts.Cancel(); } catch (Exception) { }

        await DisconnectCoreAsync().ConfigureAwait(false);
        if (ownsTransport)
            await transport.DisposeAsync().ConfigureAwait(false);

        // Drain any unwinding gate holders before disposing the semaphores.
        await selectionOpGate.WaitAsync().ConfigureAwait(false);
        selectionOpGate.Release();
        await sendGate.WaitAsync().ConfigureAwait(false);
        sendGate.Release();

        selectionOpGate.Dispose();
        sendGate.Dispose();
        disposeCts.Dispose();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    sealed class NoOpWaylandTransport : IWaylandTransport
    {
        public bool IsConnected => false;
        public Task ConnectAsync(string socketPath, CancellationToken ct = default) =>
            throw new PlatformNotSupportedException("Native Wayland socket transport is only available on Linux.");
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, int? fdToSend = null, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
        public ValueTask<WaylandReadResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(new WaylandReadResult(0, []));
        public bool TryCreatePipe(out int readFd, out int writeFd) { readFd = -1; writeFd = -1; return false; }
        public ValueTask<byte[]?> ReadPipeBytesAsync(int readFd, int maxBytes, TimeSpan timeout, CancellationToken ct = default) =>
            ValueTask.FromResult<byte[]?>(null);
        public ValueTask<bool> WritePipeBytesAndCloseAsync(int writeFd, ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken ct = default) =>
            ValueTask.FromResult(false);
        public void CloseFd(int fd) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
