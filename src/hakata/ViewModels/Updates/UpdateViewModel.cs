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
    /// <summary>Installed in a read-only location: updates cannot be applied in place, use the release page.</summary>
    InfoReadOnly,
    Ready,
    Downloading,
    DownloadFailed,
    Staged,
    RestartFailed,
    DiscardFailed,
}

/// <summary>The update window: the found release, and - for an installed build - download, restart and discard.</summary>
internal sealed partial class UpdateViewModel : Observable, IDisposable
{
    readonly UpdateResponse resp;
    readonly AppMetadata metadata;
    readonly IUpdateInstaller installer;
    readonly Action<string>? ignore;
    readonly bool rollback;
    readonly CancellationTokenSource cancellation = new();
    string? stagedVersion;
    bool disposed;

    /// <summary>Why a link did not open; empty until the first failed attempt.</summary>
    [ObservableProperty] private string status = "";

    [ObservableProperty] private UpdateViewState state;

    /// <summary>Download progress, 0–100.</summary>
    [ObservableProperty] private double progress;

    /// <summary>Raised when the window should close.</summary>
    internal event Action? CloseRequested;

    /// <summary>Raised after Update.exe is armed: the app must exit so the package can be applied.</summary>
    internal event Action? ExitRequested;

    /// <summary>Optional confirmation gate run before arming Update.exe (e.g. unsaved Settings discard).</summary>
    internal Func<Task<bool>>? ConfirmBeforeRestart { get; set; }

    /// <param name="rollback">True when <paramref name="resp"/> is an older stable release to go back to.</param>
    internal UpdateViewModel(UpdateResponse resp, AppMetadata metadata, IUpdateInstaller? installer = null,
        Action<string>? ignore = null, AppSettings? settings = null, bool rollback = false)
    {
        this.rollback = rollback;
        this.resp = resp;
        this.metadata = metadata;
        this.installer = installer ?? new VelopackInstaller(metadata, settings, rollback);
        this.ignore = ignore;
        // a package staged before this window opened already names its version (including when elevated)
        if (this.installer.HasPendingUpdate) stagedVersion = this.installer.PendingVersion;
        Render(this.installer.StageBlockReason switch
        {
            UpdateStageBlockReason.None => this.installer.HasPendingUpdate ? UpdateViewState.Staged : UpdateViewState.Ready,
            UpdateStageBlockReason.Elevated => UpdateViewState.InfoElevated,
            UpdateStageBlockReason.ReadOnlyLocation => UpdateViewState.InfoReadOnly,
            _ => UpdateViewState.InfoPortable,
        });

        Loc.BindProperties(this, nameof(Heading), nameof(WindowTitle), nameof(VersionSummary), nameof(StateText),
            nameof(IgnoreText), nameof(CloseButtonText), nameof(DownloadButtonLabel),
            nameof(ReleaseNotes), nameof(Notes));
    }

    public string Heading => rollback ? Loc.T("VM_Update_RollbackHeading") : Loc.T("VM_Update_Heading");
    public string WindowTitle => rollback ? Loc.T("VM_Update_RollbackHeading") : Loc.T("Updater_Title");
    public string NewVersion => $"v{resp.Tag.TrimStart('v', 'V')}";
    public string CurrentVersion => $"v{metadata.Version}";
    public string VersionSummary => Loc.T("VM_Update_VersionSummary", CurrentVersion);

    /// <summary>The notes as plain text (the fallback and what tests read); the window draws <see cref="Notes"/>.</summary>
    public string ReleaseNotes => ReleaseNotesFormatter.ToPlainText(resp.ReleaseNotes);

    public System.Collections.Generic.IReadOnlyList<NoteLine> Notes => ReleaseNotesFormatter.Parse(resp.ReleaseNotes);

    public bool HasStatus => Status.Length > 0;

    partial void OnStatusChanged(string value) => Notify(nameof(HasStatus));

    // what the current state says, apart from Status (a refused link)
    public string StateText => State switch
    {
        UpdateViewState.InfoPortable when rollback => Loc.T("VM_Update_StateRollbackPortable"),
        UpdateViewState.InfoPortable => Loc.T("VM_Update_StateInfoPortable"),
        UpdateViewState.InfoElevated => stagedVersion is { Length: > 0 }
            ? Loc.T("VM_Update_StateInfoElevatedStaged", stagedVersion)
            : Loc.T("VM_Update_StateInfoElevated"),
        UpdateViewState.InfoReadOnly => Loc.T("VM_Update_StateInfoReadOnly"),
        UpdateViewState.Downloading => Progress > 0
            ? Loc.T("VM_Update_StateDownloadingPercent", (int)Math.Round(Progress))
            : Loc.T("VM_Update_StateDownloading"),
        UpdateViewState.DownloadFailed => Loc.T("VM_Update_StateDownloadFailed"),
        // an older package is never picked up on its own: only Restart now installs it
        UpdateViewState.Staged when rollback => Loc.T("VM_Update_StateRollbackStaged", stagedVersion, Loc.T("Updater_RestartNow")),
        UpdateViewState.Staged => Loc.T("VM_Update_StateStaged", stagedVersion),
        UpdateViewState.RestartFailed => Loc.T("VM_Update_StateRestartFailed"),
        UpdateViewState.DiscardFailed => Loc.T("VM_Update_StateDiscardFailed"),
        _ => "",
    };

    public bool HasStateText => StateText.Length > 0;

    bool IsStagedState => State is UpdateViewState.Staged or UpdateViewState.RestartFailed or UpdateViewState.DiscardFailed;

    public bool ShowDownload => State is UpdateViewState.Ready or UpdateViewState.Downloading or UpdateViewState.DownloadFailed;
    public bool CanDownload => State is UpdateViewState.Ready or UpdateViewState.DownloadFailed;
    public bool ShowRestart => IsStagedState;
    public bool ShowProgress => State is UpdateViewState.Downloading or UpdateViewState.Staged;
    public bool IsProgressIndeterminate => State == UpdateViewState.Downloading && Progress <= 0;
    public bool ShowIgnoreOrDiscard => !rollback || IsStagedState;
    public bool CanIgnoreOrDiscard => State != UpdateViewState.Downloading;
    public string CloseButtonText => State == UpdateViewState.Downloading ? Loc.T("Common_Cancel") : Loc.T("Common_Close");
    public string IgnoreText => IsStagedState ? Loc.T("VM_Update_DiscardDownload") : Loc.T("VM_Update_Ignore");
    public string DownloadButtonLabel => State == UpdateViewState.DownloadFailed
        ? Loc.T("Updater_RetryDownload")
        : rollback ? Loc.T("VM_Update_RollbackDownload") : Loc.T("Updater_DownloadUpdate");

    public bool IsOpenLinkEnabled => UpdateService.IsTrustedReleaseUrl(resp.Url, metadata);

    void Render(UpdateViewState value)
    {
        State = value;
        if (value == UpdateViewState.Staged) Progress = 100;
    }

    partial void OnProgressChanged(double value) =>
        Notify(nameof(IsProgressIndeterminate), nameof(StateText));

    partial void OnStateChanged(UpdateViewState value) =>
        Notify(nameof(StateText), nameof(HasStateText), nameof(ShowDownload), nameof(CanDownload),
            nameof(ShowRestart), nameof(ShowProgress), nameof(IsProgressIndeterminate),
            nameof(ShowIgnoreOrDiscard), nameof(CanIgnoreOrDiscard), nameof(CloseButtonText), nameof(IgnoreText),
            nameof(DownloadButtonLabel));

    /// <summary>The window closed: an in-flight download has no UI left to report to.</summary>
    internal void Cancel()
    {
        if (!disposed) Cts.SafeCancel(cancellation);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cts.SafeCancel(cancellation);
        cancellation.Dispose();
    }

    [RelayCommand]
    async Task Download()
    {
        if (disposed || !CanDownload) return;
        Status = "";
        Render(UpdateViewState.Downloading);
        Progress = 0;
        var token = cancellation.Token;
        try
        {
            var staged = await installer.DownloadAsync(new Progress<double>(f =>
            {
                if (!disposed && !token.IsCancellationRequested && State == UpdateViewState.Downloading)
                    Progress = Math.Clamp(f * 100, 0, 100);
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
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Log.Warn("downloading the update failed", ex);
                Status = ex.Message;
                Render(UpdateViewState.DownloadFailed);
            }
        }
    }

    [RelayCommand]
    async Task RestartAsync()
    {
        Status = "";
        if (ConfirmBeforeRestart is not null && !await ConfirmBeforeRestart())
            return;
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
        if (!CanIgnoreOrDiscard) return;
        Status = "";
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
            Status = Loc.T("VM_Update_OpenLinkFailed");
    }
}
