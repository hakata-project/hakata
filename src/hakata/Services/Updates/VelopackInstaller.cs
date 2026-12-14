using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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

internal sealed class VelopackInstaller : IUpdateInstaller
{
    const int MaxDiscardWalk = 8;

    readonly AppMetadata metadata;
    // shared by every instance, so the window downloads exactly what the check announced;
    // guarded by gate because startup check and UI actions run on different threads
    static readonly object gate = new();
    static UpdateManager? manager;
    static UpdateInfo? lastInfo;

    public VelopackInstaller(AppMetadata metadata) => this.metadata = metadata;

    UpdateManager? Manager
    {
        get
        {
            try
            {
                UpdateManager m;
                lock (gate)
                {
                    m = manager ??= new UpdateManager(new GithubSource(metadata.RepoUrl, null, false));
                }
                return m.IsInstalled ? m : null;
            }
            catch (Exception) { return null; }
        }
    }

    public bool IsAvailable => Manager is not null;

    public bool CanStage => IsAvailable && !IsElevated();

    public bool HasPendingUpdate => Manager?.UpdatePendingRestart is not null;

    public string? PendingVersion => Manager?.UpdatePendingRestart?.Version.ToString();

    public async Task<string?> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Manager is not { } m) return null;
        // Velopack's check has no cancellation of its own; the token only shortens the wait
        var info = await WaitWithFaultObservation(m.CheckForUpdatesAsync(), cancellationToken).ConfigureAwait(false);
        lock (gate) lastInfo = info;
        return info?.TargetFullRelease.Version.ToString();
    }

    public async Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
    {
        // an elevated process never stages: the update applies on the next normal launch
        if (Manager is not { } m || IsElevated()) return null;
        UpdateInfo? info;
        lock (gate) info = lastInfo;
        if (info is null)
        {
            info = await WaitWithFaultObservation(m.CheckForUpdatesAsync(), cancellationToken).ConfigureAwait(false);
            if (info is null) return null;
            lock (gate) lastInfo = info;
        }
        try
        {
            // Velopack verifies each package against the SHA-256 in RELEASES over HTTPS here;
            // it reports 0-100, the window works in 0-1
            await m.DownloadUpdatesAsync(info, p => progress.Report(p / 100.0), cancellationToken).ConfigureAwait(false);
            return info.TargetFullRelease.Version.ToString();
        }
        catch (Exception)
        {
            // clear a potentially stale UpdateInfo so a retry queries fresh release metadata
            lock (gate)
            {
                if (ReferenceEquals(lastInfo, info)) lastInfo = null;
            }
            throw;
        }
    }

    public bool WaitExitThenApply()
    {
        if (Manager is not { UpdatePendingRestart: { } pending } m || IsElevated()) return false;
        try
        {
            m.WaitExitThenApplyUpdates(pending, silent: true, restart: true);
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
            if (VelopackLocator.Current.PackagesDir is not { Length: > 0 } packagesDir) return UpdateOutcome.Failed;
            var removed = false;
            // the pending package is the newest on disk, so deleting it can expose an older one;
            // the walk is bounded because a file that cannot be deleted must not turn this into a loop
            for (var walk = 0; walk < MaxDiscardWalk && m.UpdatePendingRestart is { } pending; walk++)
            {
                var path = Path.Combine(packagesDir, pending.FileName);
                if (!File.Exists(path)) break;
                File.Delete(path);
                removed = true;
            }
            if (!removed) return UpdateOutcome.NothingToDo;
            lock (gate) lastInfo = null;
            return m.UpdatePendingRestart is null ? UpdateOutcome.Succeeded : UpdateOutcome.Failed;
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

    static bool IsElevated() =>
        OperatingSystem.IsWindows()
        && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}
