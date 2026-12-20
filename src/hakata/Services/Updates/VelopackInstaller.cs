using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Hakata.Services;

internal enum UpdateOutcome
{
    Succeeded,
    NothingToDo,
    Elevated,
    Failed,
}

/// <summary>
/// Stages, applies and discards a release package. Installed (Velopack layout) and non-elevated
/// builds can stage; a portable or dev build is link-only, an elevated one applies on a normal launch.
/// </summary>
internal interface IUpdateInstaller
{
    /// <summary>True when this copy lives in a Velopack install.</summary>
    bool IsAvailable { get; }

    /// <summary>False when elevated: an elevated session never stages or applies updates.</summary>
    bool CanStage { get; }

    bool HasPendingUpdate { get; }

    string? PendingVersion { get; }

    /// <summary>Downloads the newest release (progress 0–1) and returns its version, or null when nothing was staged.</summary>
    /// <summary>Asks the Velopack feed for a newer release; its version, or null when this build is current.</summary>
    Task<string?> CheckAsync(CancellationToken cancellationToken = default);

    Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default);

    /// <summary>Hands the staged package to Update.exe, which applies it once this process has exited.
    /// True only when armed; the caller must then exit.</summary>
    bool WaitExitThenApply();

    UpdateOutcome DiscardPending();
}

internal sealed record VelopackRelease(string Version, object Payload);

internal interface IVelopackManager
{
    bool IsInstalled { get; }
    bool HasPendingUpdate { get; }
    string? PendingVersion { get; }
    string? PendingFileName { get; }
    string? PackagesDir { get; }
    Task<VelopackRelease?> CheckForUpdatesAsync();
    Task DownloadUpdatesAsync(VelopackRelease release, Action<int> progress, CancellationToken cancellationToken);
    void WaitExitThenApplyPending(bool silent, bool restart);
}

internal sealed class VelopackInstaller : IUpdateInstaller
{
    const int MaxDiscardWalk = 8;

    internal sealed class InstallerState
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim DownloadSemaphore = new(1, 1);
        public IVelopackManager? Manager;
        public VelopackRelease? LastInfo;
    }

    // shared by production instances, so the window downloads what the check announced;
    // synchronized because startup check and UI actions run on different threads
    static readonly InstallerState ProductionState = new();
    static volatile AppSettings? configuredSettings;

    readonly AppMetadata metadata;
    readonly InstallerState state;
    readonly Func<IVelopackManager> managerFactory;
    readonly Func<bool> isElevated;
    readonly string? packagesDirOverride;

    public VelopackInstaller(AppMetadata metadata, AppSettings? settings = null)
    {
        this.metadata = metadata;
        state = ProductionState;
        managerFactory = () => new RealVelopackManager(
            new UpdateManager(new GithubSource(metadata.RepoUrl, null, false, new GuardedFileDownloader(metadata.Title))));
        isElevated = IsProcessElevated;
        packagesDirOverride = null;
        if (settings is not null) configuredSettings = settings;
    }

    internal VelopackInstaller(
        AppMetadata metadata,
        Func<IVelopackManager> managerFactory,
        Func<bool>? isElevated = null,
        string? packagesDirOverride = null,
        AppSettings? settings = null)
    {
        this.metadata = metadata;
        state = new InstallerState();
        this.managerFactory = managerFactory;
        this.isElevated = isElevated ?? IsProcessElevated;
        this.packagesDirOverride = packagesDirOverride;
        if (settings is not null) configuredSettings = settings;
    }

    IVelopackManager? Manager
    {
        get
        {
            try
            {
                IVelopackManager m;
                lock (state.Sync)
                {
                    m = state.Manager ??= managerFactory();
                }
                return m.IsInstalled ? m : null;
            }
            catch (Exception) { return null; }
        }
    }

    public bool IsAvailable => Manager is not null;

    public bool CanStage => IsAvailable && !isElevated();

    public bool HasPendingUpdate => Manager?.HasPendingUpdate == true;

    public string? PendingVersion => Manager?.PendingVersion;

    public async Task<string?> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Manager is not { } m) return null;
        try
        {
            // Velopack's check has no cancellation of its own; the token only shortens the wait
            var info = await WaitWithFaultObservation(m.CheckForUpdatesAsync(), cancellationToken).ConfigureAwait(false);
            lock (state.Sync) state.LastInfo = info;
            return info?.Version;
        }
        catch (Exception)
        {
            lock (state.Sync) state.LastInfo = null;
            throw;
        }
    }

    public async Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
    {
        // an elevated process never stages: the update applies on the next normal launch
        if (Manager is not { } m || isElevated()) return null;
        await state.DownloadSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            VelopackRelease? info;
            lock (state.Sync) info = state.LastInfo;
            if (info is null)
            {
                info = await WaitWithFaultObservation(m.CheckForUpdatesAsync(), cancellationToken).ConfigureAwait(false);
                if (info is null) return null;
                lock (state.Sync) state.LastInfo = info;
            }
            try
            {
                // Velopack verifies each package against the SHA-256 in RELEASES over HTTPS here;
                // it reports 0-100, the window works in 0-1
                await m.DownloadUpdatesAsync(info, p => progress.Report(p / 100.0), cancellationToken).ConfigureAwait(false);
                return info.Version;
            }
            catch (Exception)
            {
                // clear a potentially stale Release so a retry queries fresh release metadata
                lock (state.Sync)
                {
                    if (ReferenceEquals(state.LastInfo, info)) state.LastInfo = null;
                }
                throw;
            }
        }
        finally
        {
            state.DownloadSemaphore.Release();
        }
    }

    public bool WaitExitThenApply()
    {
        if (Manager is not { HasPendingUpdate: true } m || isElevated()) return false;
        try
        {
            m.WaitExitThenApplyPending(silent: true, restart: true);
            return true;
        }
        catch (Exception)
        {
            // Update.exe could not be armed: the caller must not exit, or the package would sit unapplied
            return false;
        }
    }

    public UpdateOutcome DiscardPending()
    {
        if (Manager is not { } m) return UpdateOutcome.NothingToDo;
        try
        {
            var packagesDir = packagesDirOverride ?? m.PackagesDir;
            if (packagesDir is not { Length: > 0 }) return UpdateOutcome.Failed;
            var removed = false;
            // the pending package is the newest on disk, so deleting it can expose an older one;
            // the walk is bounded because a file that cannot be deleted must not turn this into a loop
            for (var walk = 0; walk < MaxDiscardWalk && m.PendingFileName is { Length: > 0 } fileName; walk++)
            {
                var path = Path.Combine(packagesDir, fileName);
                if (!File.Exists(path)) break;
                File.Delete(path);
                removed = true;
            }
            if (!removed) return UpdateOutcome.NothingToDo;
            lock (state.Sync) state.LastInfo = null;
            return !m.HasPendingUpdate ? UpdateOutcome.Succeeded : UpdateOutcome.Failed;
        }
        catch (Exception)
        {
            return UpdateOutcome.Failed;
        }
    }

    static Task<T> WaitWithFaultObservation<T>(Task<T> task, CancellationToken ct)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task.WaitAsync(ct);
    }

    static bool IsProcessElevated() =>
        OperatingSystem.IsWindows()
        && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    sealed class RealVelopackManager(UpdateManager manager) : IVelopackManager
    {
        public bool IsInstalled => manager.IsInstalled;
        public bool HasPendingUpdate => manager.UpdatePendingRestart is not null;
        public string? PendingVersion => manager.UpdatePendingRestart?.Version.ToString();
        public string? PendingFileName => manager.UpdatePendingRestart?.FileName;
        public string? PackagesDir => VelopackLocator.Current.PackagesDir;

        public async Task<VelopackRelease?> CheckForUpdatesAsync()
        {
            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            return info is null ? null : new VelopackRelease(info.TargetFullRelease.Version.ToString(), info);
        }

        public Task DownloadUpdatesAsync(VelopackRelease release, Action<int> progress, CancellationToken cancellationToken)
        {
            if (release.Payload is not UpdateInfo info)
                throw new InvalidOperationException("Invalid Velopack release handle.");
            return manager.DownloadUpdatesAsync(info, progress, cancellationToken);
        }

        public void WaitExitThenApplyPending(bool silent, bool restart)
        {
            if (manager.UpdatePendingRestart is not { } pending)
                throw new InvalidOperationException("No pending update to apply.");
            manager.WaitExitThenApplyUpdates(pending, silent: silent, restart: restart);
        }
    }

    sealed class DynamicConfiguredProxy : IWebProxy
    {
        static ConfiguredProxy Current => new(configuredSettings ?? new AppSettings());
        public ICredentials? Credentials { get => Current.Credentials; set { } }
        public Uri? GetProxy(Uri destination) => Current.GetProxy(destination);
        public bool IsBypassed(Uri host) => Current.IsBypassed(host);
    }

    internal sealed class GuardedFileDownloader : IFileDownloader
    {
        const int MaxRedirects = 5;
        const int MaxStringBytes = 4 * 1024 * 1024;
        const int MaxBufferBytes = 64 * 1024 * 1024;
        const long MaxPackageBytes = 512L * 1024 * 1024;
        internal const double MaxTimeoutMinutes = 24 * 60;

        readonly string userAgent;
        readonly HttpClient http;

        internal GuardedFileDownloader(string userAgent)
            : this(userAgent, new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = true,
                Proxy = new DynamicConfiguredProxy(),
                ConnectCallback = ConnectHttpsPublicAsync,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            })
        {
        }

        internal GuardedFileDownloader(string userAgent, HttpClient http)
        {
            this.userAgent = string.IsNullOrWhiteSpace(userAgent) ? "Hakata" : userAgent;
            this.http = http;
        }

        public async Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        {
            using var cts = TimeoutCts(timeout, CancellationToken.None);
            try
            {
                using var res = await SendFollowingHttpsRedirectsAsync(url, headers, cts.Token).ConfigureAwait(false);
                var bytes = await ProviderHttp.ReadBytesCappedAsync(res.Content, MaxStringBytes, cts.Token).ConfigureAwait(false);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (OperationCanceledException ex)
            {
                throw new TimeoutException("Update request timed out.", ex);
            }
        }

        public async Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        {
            using var cts = TimeoutCts(timeout, CancellationToken.None);
            try
            {
                using var res = await SendFollowingHttpsRedirectsAsync(url, headers, cts.Token).ConfigureAwait(false);
                return await ProviderHttp.ReadBytesCappedAsync(res.Content, MaxBufferBytes, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                throw new TimeoutException("Update request timed out.", ex);
            }
        }

        public async Task DownloadFile(string url, string targetFile, Action<int> progress,
            IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default)
        {
            using var cts = TimeoutCts(timeout, cancelToken);
            var createdFile = false;
            var completed = false;
            try
            {
                using var res = await SendFollowingHttpsRedirectsAsync(url, headers, cts.Token).ConfigureAwait(false);
                var total = res.Content.Headers.ContentLength;
                if (total is > MaxPackageBytes)
                    throw new HttpRequestException($"Update package exceeds the {MaxPackageBytes / (1024 * 1024)} MB limit.");

                await using var src = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                await using (var dst = new FileStream(targetFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    createdFile = true;
                    var buffer = new byte[81920];
                    long written = 0;
                    var lastPercent = -1;
                    int read;
                    while ((read = await src.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                    {
                        written += read;
                        if (written > MaxPackageBytes)
                            throw new HttpRequestException($"Update package exceeds the {MaxPackageBytes / (1024 * 1024)} MB limit.");
                        await dst.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                        if (total is > 0)
                        {
                            var pct = (int)Math.Clamp(written * 100L / total.Value, 0, 100);
                            if (pct != lastPercent)
                            {
                                lastPercent = pct;
                                progress?.Invoke(pct);
                            }
                        }
                    }
                    if (total is > 0 && written < total.Value)
                        throw new HttpRequestException($"Update download truncated ({written} of {total.Value} bytes).");
                    completed = true;
                    if (lastPercent < 100) progress?.Invoke(100);
                }
            }
            catch (OperationCanceledException ex) when (!cancelToken.IsCancellationRequested)
            {
                throw new TimeoutException("Update download timed out.", ex);
            }
            finally
            {
                if (createdFile && !completed)
                    StoreFile.DeleteQuietly(targetFile);
            }
        }

        async Task<HttpResponseMessage> SendFollowingHttpsRedirectsAsync(
            string url, IDictionary<string, string>? headers, CancellationToken ct)
        {
            if (!LinkGuard.IsFetchableLink(url, out var currentUri, requireHttps: true))
                throw new HttpRequestException("Refusing insecure or local update URL.");

            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                var hasUa = false;
                if (headers is not null && hop == 0)
                {
                    foreach (var kv in headers)
                    {
                        var name = kv.Key?.Trim() ?? "";
                        var value = kv.Value ?? "";
                        if (!ProviderHttp.IsValidCustomHeader(name, value)) continue;
                        if (string.Equals(name, "User-Agent", StringComparison.OrdinalIgnoreCase)) hasUa = true;
                        req.Headers.TryAddWithoutValidation(name, value);
                    }
                }
                if (!hasUa) req.Headers.UserAgent.ParseAdd(userAgent);

                var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var code = (int)res.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location is { } loc)
                {
                    res.Dispose();
                    var next = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (!LinkGuard.IsFetchableLink(next.AbsoluteUri, out var validatedNext, requireHttps: true))
                        throw new HttpRequestException("Refusing redirect to an insecure or local update URL.");
                    currentUri = validatedNext;
                    continue;
                }
                if (!res.IsSuccessStatusCode)
                {
                    res.Dispose();
                    throw new HttpRequestException($"Update download failed with status {(int)res.StatusCode}.", null, res.StatusCode);
                }
                return res;
            }
            throw new HttpRequestException("Too many redirects while downloading update.");
        }

        // Velopack's IFileDownloader timeout parameter is expressed in minutes (default 30 min).
        internal static TimeSpan? TimeoutDuration(double timeoutMinutes)
        {
            if (timeoutMinutes <= 0 || double.IsNaN(timeoutMinutes) || double.IsInfinity(timeoutMinutes))
                return null;
            return TimeSpan.FromMinutes(Math.Min(timeoutMinutes, MaxTimeoutMinutes));
        }

        static CancellationTokenSource TimeoutCts(double timeoutMinutes, CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (TimeoutDuration(timeoutMinutes) is { } delay)
                cts.CancelAfter(delay);
            return cts;
        }

        static async ValueTask<Stream> ConnectHttpsPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            var request = context.InitialRequestMessage;
            var host = context.DnsEndPoint.Host;
            var isProxy = AppServices.IsConfiguredProxyEndPoint(context.DnsEndPoint, configuredSettings?.ProxyUrl);
            if (isProxy && !LinkGuard.IsValidCredentialProxyDestination(request.RequestUri))
                throw new HttpRequestException("Refusing insecure or local update destination through proxy.");

            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (!isProxy && !LinkGuard.IsValidCredentialDestination(request.RequestUri, addresses))
                throw new HttpRequestException("Refusing update connection to an insecure or non-public address.");

            Exception? last = null;
            foreach (var address in addresses)
            {
                var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                var socket = new Socket(mapped.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(mapped, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { socket.Dispose(); throw; }
                catch (Exception e) { last = e; socket.Dispose(); }
            }
            throw last ?? new HttpRequestException($"No address resolved for {host}");
        }
    }
}
