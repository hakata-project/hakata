using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>What the update window shows; every control's visibility and text derives from this.</summary>
internal enum UpdateViewState
{
    /// <summary>Portable or dev build: updates are only announced, the release page is the way.</summary>
    InfoPortable,
    /// <summary>Installed but elevated: the update applies on the next launch without admin rights.</summary>
    InfoElevated,
    Ready,
    Downloading,
    DownloadFailed,
    Staged,
    RestartFailed,
    DiscardFailed,
}

/// <summary>The update window: the found release, and - for an installed build - download, restart and discard.</summary>
internal sealed partial class UpdateViewModel : Observable
{
    readonly UpdateResponse resp;
    readonly AppMetadata metadata;
    readonly IUpdateInstaller installer;
    readonly Action<string>? ignore;
    readonly CancellationTokenSource cancellation = new();
    string? stagedVersion;

    /// <summary>Why a link did not open; empty until the first failed attempt.</summary>
    [ObservableProperty] private string status = "";

    [ObservableProperty] private UpdateViewState state;

    /// <summary>Download progress, 0–100.</summary>
    [ObservableProperty] private double progress;

    /// <summary>Raised when the window should close.</summary>
    internal event Action? CloseRequested;

    /// <summary>Raised after Update.exe is armed: the app must exit so the package can be applied.</summary>
    internal event Action? ExitRequested;

    internal UpdateViewModel(UpdateResponse resp, AppMetadata metadata, IUpdateInstaller? installer = null,
        Action<string>? ignore = null, AppSettings? settings = null)
    {
        this.resp = resp;
        this.metadata = metadata;
        this.installer = installer ?? new VelopackInstaller(metadata, settings);
        this.ignore = ignore;
        // a package staged before this window opened already names its version (including when elevated)
        if (this.installer.HasPendingUpdate) stagedVersion = this.installer.PendingVersion;
        Render(this.installer.CanStage
            ? this.installer.HasPendingUpdate ? UpdateViewState.Staged : UpdateViewState.Ready
            : this.installer.IsAvailable ? UpdateViewState.InfoElevated : UpdateViewState.InfoPortable);
    }

    public string Heading => "A new version is available";
    public string NewVersion => $"v{resp.Tag}";
    public string CurrentVersion => $"v{metadata.Version}";
    public string VersionSummary => $"You are running {CurrentVersion}.";

    /// <summary>The notes as plain text (the fallback and what tests read); the window draws <see cref="Notes"/>.</summary>
    public string ReleaseNotes => ReleaseNotesFormatter.ToPlainText(resp.ReleaseNotes);

    public System.Collections.Generic.IReadOnlyList<NoteLine> Notes => ReleaseNotesFormatter.Parse(resp.ReleaseNotes);

    public bool HasStatus => Status.Length > 0;

    partial void OnStatusChanged(string value) => Notify(nameof(HasStatus));

    // what the current state says, apart from Status (a refused link)
    public string StateText => State switch
    {
        UpdateViewState.InfoPortable =>
            "Portable: verify the zip against SHA256SUMS.txt on the release page, then unpack it over this folder. Settings are kept.",
        UpdateViewState.InfoElevated => stagedVersion is { Length: > 0 }
            ? $"v{stagedVersion} downloaded - applies on the next launch without admin rights."
            : "Running as administrator - relaunch normally to download and install updates, or use the release page.",
        UpdateViewState.Downloading => "Downloading…",
        UpdateViewState.DownloadFailed => "The download could not be completed - try again, or use the release page.",
        UpdateViewState.Staged => $"v{stagedVersion} downloaded - applies on next restart.",
        UpdateViewState.RestartFailed => "The restart could not be started.",
        UpdateViewState.DiscardFailed => "The downloaded update could not be removed.",
        _ => "",
    };

    public bool HasStateText => StateText.Length > 0;

    bool IsStagedState => State is UpdateViewState.Staged or UpdateViewState.RestartFailed or UpdateViewState.DiscardFailed;

    public bool ShowDownload => State is UpdateViewState.Ready or UpdateViewState.Downloading or UpdateViewState.DownloadFailed;
    public bool CanDownload => State is UpdateViewState.Ready or UpdateViewState.DownloadFailed;
    public bool ShowRestart => IsStagedState;
    public bool ShowProgress => State == UpdateViewState.Downloading || IsStagedState;
    public string IgnoreText => IsStagedState ? "Discard download" : "Ignore";

    public bool IsOpenLinkEnabled => LinkGuard.IsFetchableLink(resp.Url, out _);

    void Render(UpdateViewState value)
    {
        State = value;
        if (IsStagedState) Progress = 100;
    }

    partial void OnStateChanged(UpdateViewState value) =>
        Notify(nameof(StateText), nameof(HasStateText), nameof(ShowDownload), nameof(CanDownload),
            nameof(ShowRestart), nameof(ShowProgress), nameof(IgnoreText));

    /// <summary>The window closed: an in-flight download has no UI left to report to.</summary>
    internal void Cancel() => Cts.SafeCancel(cancellation);

    [RelayCommand]
    async Task Download()
    {
        if (!CanDownload) return;
        Render(UpdateViewState.Downloading);
        Progress = 0;
        var token = cancellation.Token;
        try
        {
            var staged = await installer.DownloadAsync(new Progress<double>(f =>
            {
                if (!token.IsCancellationRequested) Progress = Math.Clamp(f * 100, 0, 100);
            }), token);
            if (token.IsCancellationRequested) return;
            if (staged is not null)
            {
                stagedVersion = staged;
                Render(UpdateViewState.Staged);
                return;
            }
            Render(UpdateViewState.DownloadFailed);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) Render(UpdateViewState.DownloadFailed);
        }
    }

    [RelayCommand]
    void Restart()
    {
        // Update.exe waits for this process to exit, then applies the staged package and relaunches
        if (!installer.WaitExitThenApply())
        {
            Render(UpdateViewState.RestartFailed);
            return;
        }
        ExitRequested?.Invoke();
    }

    [RelayCommand]
    void IgnoreOrDiscard()
    {
        // once a package is staged this removes the download instead of ignoring the release:
        // a package that cannot be applied would otherwise be retried on every launch
        if (IsStagedState)
        {
            switch (installer.DiscardPending())
            {
                case UpdateOutcome.Succeeded:
                    CloseRequested?.Invoke();
                    return;
                default:
                    Render(UpdateViewState.DiscardFailed);
                    return;
            }
        }
        ignore?.Invoke(resp.Tag);
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    void OpenUpdateLink()
    {
        // resp.Url must be a trusted HTTPS release page for the app repository before reaching the OS handler
        if (!UpdateService.IsTrustedReleaseUrl(resp.Url, metadata) || !LinkGuard.OpenExternal(resp.Url))
            Status = "Could not open the release page: unsafe or unopenable link.";
    }
}
