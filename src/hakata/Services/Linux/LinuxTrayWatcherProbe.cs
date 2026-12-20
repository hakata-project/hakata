using System;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Tmds.DBus.Protocol;

namespace Hakata.Services;

/// <summary>
/// Non-blocking D-Bus probe and live watcher for <c>org.kde.StatusNotifierWatcher</c>
/// on the Linux session bus. Updates <see cref="LinuxSession.SetTrayWatcherAvailable"/>
/// without throwing when D-Bus is unavailable (headless/sandbox/non-Linux).
/// </summary>
public sealed class LinuxTrayWatcherProbe : IAsyncDisposable, IDisposable
{
    const string DBusServiceName = "org.freedesktop.DBus";
    const string DBusObjectPath = "/org/freedesktop/DBus";
    const string DBusInterface = "org.freedesktop.DBus";
    public const string StatusNotifierWatcherBusName = "org.kde.StatusNotifierWatcher";

    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    readonly Func<CancellationToken, Task<bool?>>? customProbe;
    readonly Action<bool> availabilityCallback;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly CancellationTokenSource disposeCts = new();

    DBusConnection? connection;
    IDisposable? nameOwnerSub;
    int disposedFlag;

    bool disposed => Volatile.Read(ref disposedFlag) != 0;

    public LinuxTrayWatcherProbe(
        Func<CancellationToken, Task<bool?>>? customProbe = null,
        Action<bool>? availabilityCallback = null)
    {
        this.customProbe = customProbe;
        this.availabilityCallback = availabilityCallback ?? (available => _ = LinuxSession.SetTrayWatcherAvailable(available));
        IsAvailable = LinuxSession.CurrentCapabilities.TrayWatcherAvailable;
    }

    public bool IsAvailable { get; private set; }

    public event Action<bool>? AvailabilityChanged;

    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (disposed)
            return IsAvailable;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            if (customProbe is not null)
            {
                try
                {
                    var probed = await customProbe(linkedCt).ConfigureAwait(false);
                    if (probed is { } available)
                        UpdateAvailability(available);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                }
                return IsAvailable;
            }

            if (!OperatingSystem.IsLinux())
                return IsAvailable;

            await gate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (disposed)
                    return IsAvailable;

                var conn = await EnsureConnectedLockedAsync(linkedCt).ConfigureAwait(false);
                if (conn is null)
                    return IsAvailable;

                if (nameOwnerSub is null)
                {
                    var rule = new MatchRule
                    {
                        Type = MessageType.Signal,
                        Sender = DBusServiceName,
                        Path = DBusObjectPath,
                        Interface = DBusInterface,
                        Member = "NameOwnerChanged",
                        Arg0 = StatusNotifierWatcherBusName,
                    };

                    nameOwnerSub = await conn.AddMatchAsync(
                        rule,
                        static (Message msg, object? _) =>
                        {
                            var reader = msg.GetBodyReader();
                            var name = reader.ReadString();
                            var oldOwner = reader.ReadString();
                            var newOwner = reader.ReadString();
                            return (name, oldOwner, newOwner);
                        },
                        notification =>
                        {
                            try
                            {
                                if (notification.HasValue)
                                {
                                    var (name, oldOwner, newOwner) = notification.Value;
                                    HandleNameOwnerChanged(name, oldOwner, newOwner);
                                }
                            }
                            catch (Exception)
                            {
                            }
                        },
                        emitOnCapturedContext: false,
                        ObserverFlags.None).AsTask().WaitAsync(ProbeTimeout, linkedCt).ConfigureAwait(false);
                }

                var hasOwner = await QueryNameHasOwnerAsync(conn, linkedCt).ConfigureAwait(false);
                if (hasOwner is { } available)
                    UpdateAvailability(available);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Fail-safe: D-Bus session bus may be unavailable in headless or sandboxed environments.
            }
            finally
            {
                gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            return IsAvailable;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return IsAvailable;
        }
        finally
        {
            linked?.Dispose();
        }

        return IsAvailable;
    }

    public async Task<bool> ProbeOnceAsync(CancellationToken ct = default)
    {
        if (disposed)
            return IsAvailable;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            var linkedCt = linked.Token;

            if (customProbe is not null)
            {
                try
                {
                    var probed = await customProbe(linkedCt).ConfigureAwait(false);
                    if (probed is { } available)
                        UpdateAvailability(available);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                }
                return IsAvailable;
            }

            if (!OperatingSystem.IsLinux())
                return IsAvailable;

            await gate.WaitAsync(linkedCt).ConfigureAwait(false);
            try
            {
                if (disposed)
                    return IsAvailable;

                var conn = await EnsureConnectedLockedAsync(linkedCt).ConfigureAwait(false);
                if (conn is null)
                    return IsAvailable;

                var hasOwner = await QueryNameHasOwnerAsync(conn, linkedCt).ConfigureAwait(false);
                if (hasOwner is { } available)
                    UpdateAvailability(available);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            finally
            {
                gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            return IsAvailable;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return IsAvailable;
        }
        finally
        {
            linked?.Dispose();
        }

        return IsAvailable;
    }

    public void HandleNameOwnerChanged(string? name, string? oldOwner, string? newOwner)
    {
        if (disposed || !string.Equals(name, StatusNotifierWatcherBusName, StringComparison.Ordinal))
            return;

        UpdateAvailability(!string.IsNullOrWhiteSpace(newOwner));
    }

    async Task<DBusConnection?> EnsureConnectedLockedAsync(CancellationToken ct)
    {
        if (connection is not null)
            return connection;

        var sessionAddress = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
            return null;

        var conn = new DBusConnection(sessionAddress);
        try
        {
            await conn.ConnectAsync().AsTask().WaitAsync(ProbeTimeout, ct).ConfigureAwait(false);
            connection = conn;
            return conn;
        }
        catch (Exception)
        {
            conn.Dispose();
            return null;
        }
    }

    static async Task<bool?> QueryNameHasOwnerAsync(DBusConnection conn, CancellationToken ct)
    {
        try
        {
            MessageBuffer msg;
            using (var writer = conn.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: DBusServiceName,
                    path: DBusObjectPath,
                    @interface: DBusInterface,
                    member: "NameHasOwner",
                    signature: "s",
                    flags: MessageFlags.None);
                writer.WriteString(StatusNotifierWatcherBusName);
                msg = writer.CreateMessage();
            }

            return await conn.CallMethodAsync(
                msg,
                static (m, _) => m.GetBodyReader().ReadBool(),
                null).WaitAsync(ProbeTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    void UpdateAvailability(bool available)
    {
        var changed = IsAvailable != available;
        IsAvailable = available;
        availabilityCallback(available);
        if (changed)
            AvailabilityChanged?.Invoke(available);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
            return;

        try { disposeCts.Cancel(); } catch (Exception) { }
        nameOwnerSub?.Dispose();
        nameOwnerSub = null;

        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            connection?.Dispose();
            connection = null;
        }
        finally
        {
            gate.Release();
            gate.Dispose();
            disposeCts.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
