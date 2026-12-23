using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The About tab: the build, its links and the update check ported from mpvmux. The check is a live
/// action, not a form field - it runs on click and reports beside the button, not through Save.
/// </summary>
public sealed partial class AboutViewModel : Observable, IDisposable
{
    readonly AppMetadata metadata;
    readonly IUpdateService updates;
    readonly Action<UpdateResponse?>? onUpdateChanged;
    readonly Func<UpdateChannel, bool>? saveChannel;

    CancellationTokenSource? checkCts;
    bool disposed;
    bool revertingBetaToggle;

    /// <summary>The release the last check found; null means this build is current.</summary>
    UpdateResponse? update;

    /// <summary>Raised when a check finds a release; the update window opens from it.</summary>
    internal event Action<UpdateResponse>? UpdateFound;

    /// <summary>Raised with the stable release a beta build can go back to.</summary>
    internal event Action<UpdateResponse>? StableReleaseFound;

    /// <summary>Warns about the beta before it is turned on; false leaves it off.</summary>
    internal Func<Task<bool>>? ConfirmBetas { get; set; }

    /// <summary>Result of the last check, success or failure. Empty before the first one.</summary>
    [ObservableProperty] private string status = "";
    [ObservableProperty] private bool statusIsError;
    [ObservableProperty] private bool isChecking;

    /// <summary>Persisted at Save: quiet check at launch, only a newer release shows itself.</summary>
    [ObservableProperty] private bool autoCheck;

    /// <summary>Persisted at Save: open the release notes once after an update.</summary>
    [ObservableProperty] private bool showNotesAfterUpdate;

    /// <summary>Persisted at Save: how much goes to the log files.</summary>
    [ObservableProperty] private LogLevelChoice selectedLogLevel;

    /// <summary>Shown beside the "Open logs" button when the folder did not open.</summary>
    [ObservableProperty] private string logFolderError = "";

    /// <summary>Whether betas are offered. Unlike the rest of the dialog it is saved right away, because
    /// the update check that follows reads it.</summary>
    [ObservableProperty] private bool receiveBetas;

    internal AboutViewModel(
        AppMetadata metadata,
        IUpdateService updates,
        AppSettings settings,
        UpdateResponse? initialUpdate = null,
        Action<UpdateResponse?>? onUpdateChanged = null,
        Func<UpdateChannel, bool>? saveChannel = null)
    {
        this.metadata = metadata;
        this.updates = updates;
        this.onUpdateChanged = onUpdateChanged;
        this.saveChannel = saveChannel;
        autoCheck = settings.CheckUpdatesOnLaunch;
        showNotesAfterUpdate = settings.ShowNotesAfterUpdate;
        selectedLogLevel = LogLevelChoices.First(c => c.Value == settings.LogLevel);
        receiveBetas = metadata.WantsBetas(settings);
        if (initialUpdate is not null && metadata.APILink.Length > 0 &&
            !IsSameTag(initialUpdate.Tag, settings.IgnoredUpdateTag))
        {
            update = initialUpdate;
        }
        Loc.BindProperties(this, nameof(VersionLabel), nameof(LicenseLabel), nameof(Copyright),
            nameof(UpdateSummary), nameof(CheckButtonLabel));
    }

    public sealed class LogLevelChoice(LogLevel value, string labelKey) : LocChoice<LogLevel>(value, labelKey);

    public static IReadOnlyList<LogLevelChoice> LogLevelChoices { get; } =
    [
        new(LogLevel.None, "Settings_About_LogLevel_None"),
        new(LogLevel.Errors, "Settings_About_LogLevel_Errors"),
        new(LogLevel.Warnings, "Settings_About_LogLevel_Warnings"),
        new(LogLevel.Normal, "Settings_About_LogLevel_Normal"),
        new(LogLevel.Max, "Settings_About_LogLevel_Max"),
    ];

    /// <summary>This level writes the translated texts to a file, so the page warns about it.</summary>
    public bool IsMaxLogLevel => SelectedLogLevel?.Value == LogLevel.Max;
    public bool HasLogFolderError => LogFolderError.Length > 0;

    public string SoftwareName => metadata.Title;
    public string VersionLabel => "v" + metadata.Version;

    /// <summary>True for a Hakata Midnight build: the badge and the night card.</summary>
    public bool IsBeta => metadata.IsBeta;

    /// <summary>A beta build that no longer receives betas: it can wait for the next stable release or go back now.</summary>
    public bool CanGoBack => IsBeta && !ReceiveBetas;

    /// <summary>Stated on the page, as AGPLv3 asks of a program that shows its own about box.</summary>
    public string LicenseLabel => "AGPL-3.0-or-later";

    /// <summary>© year holder, the holder being the project file's Company.</summary>
    public string Copyright => $"© {DateTime.Now.Year} {metadata.Author}";

    /// <summary>False while the build has no release feed: the button stays visible but disabled.</summary>
    public bool HasReleaseFeed => metadata.APILink.Length > 0;
    public bool NoReleaseFeed => !HasReleaseFeed;
    public bool HasRepository => metadata.RepositoryLink.Length > 0;

    public bool CanCheck => !IsChecking;
    public string CheckButtonLabel => StatusIsError
        ? Loc.T("Footer_Retry")
        : Loc.T("Settings_About_CheckUpdates_Label");

    public bool HasStatus => Status.Length > 0;
    public bool HasUpdate => update is not null;
    public string UpdateSummary => update is null
        ? ""
        : Loc.T("SettingsVM_About_UpdateAvailable", update.Tag.TrimStart('v', 'V'), VersionLabel);

    partial void OnStatusChanged(string value) => Notify(nameof(HasStatus));
    partial void OnSelectedLogLevelChanged(LogLevelChoice value) => Notify(nameof(IsMaxLogLevel));
    partial void OnLogFolderErrorChanged(string value) => Notify(nameof(HasLogFolderError));
    partial void OnStatusIsErrorChanged(bool value) => Notify(nameof(CheckButtonLabel));
    partial void OnIsCheckingChanged(bool value)
    {
        Notify(nameof(CanCheck));
        CheckCommand.NotifyCanExecuteChanged();
        GoBackCommand.NotifyCanExecuteChanged();
    }

    partial void OnReceiveBetasChanged(bool value)
    {
        Notify(nameof(CanGoBack));
        if (!revertingBetaToggle) ChangeChannelCommand.Execute(value);
    }

    internal static bool IsSameTag(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            left.Trim().TrimStart('v', 'V'),
            right.Trim().TrimStart('v', 'V'),
            StringComparison.OrdinalIgnoreCase);
    }

    void SetUpdate(UpdateResponse? value)
    {
        update = value;
        Notify(nameof(HasUpdate), nameof(UpdateSummary));
        ShowDetailsCommand.NotifyCanExecuteChanged();
        onUpdateChanged?.Invoke(value);
    }

    internal void ClearIgnoredUpdate(string tag)
    {
        if (update is not null && IsSameTag(update.Tag, tag))
            SetUpdate(null);
    }

    /// <summary>Reopens the update window for the release the last check found.</summary>
    [RelayCommand(CanExecute = nameof(HasUpdate))]
    void ShowDetails() => UpdateFound?.Invoke(update!);

    [RelayCommand(CanExecute = nameof(CanCheck))]
    async Task Check()
    {
        if (disposed || IsChecking) return;

        // no feed: the button still answers, instead of sitting disabled with no explanation
        if (!HasReleaseFeed)
        {
            SetUpdate(null);
            StatusIsError = false;
            Status = Loc.T("SettingsVM_About_NoReleaseFeed");
            return;
        }

        await RunCheck(async token =>
        {
            var found = await updates.CheckForUpdates(token);
            if (disposed || token.IsCancellationRequested) return;
            // the same release found again must not stack a second modal window; ShowDetails reopens it on demand
            var opensWindow = found is not null && (update is null || !IsSameTag(update.Tag, found.Tag));
            SetUpdate(found);
            // a found release also opens the update window (wired in SettingsWindow)
            if (opensWindow) UpdateFound?.Invoke(found!);
            // a found release explains itself in the card below the button
            StatusIsError = false;
            Status = update is null ? Loc.T("SettingsVM_About_LatestVersion") : "";
        });
    }

    /// <summary>Applies the beta toggle: turning it on asks first and then looks for a beta, turning it off
    /// keeps this version and drops a beta that is waiting to be installed.</summary>
    [RelayCommand]
    async Task ChangeChannel(bool betas)
    {
        // let the click finish first: the switch ignores a value put back while it is still changing
        await Task.Yield();
        if (disposed) return;
        if (betas && ConfirmBetas is not null && !await ConfirmBetas())
        {
            RevertBetaToggle();
            return;
        }
        if (disposed) return;
        StatusIsError = false;
        Status = "";
        if (!betas && !updates.DiscardDownloadedBeta())
        {
            RevertBetaToggle();
            StatusIsError = true;
            Status = Loc.T("VM_Update_StateDiscardFailed");
            return;
        }
        // a failed save has already reported itself
        if (saveChannel is not null && !saveChannel(betas ? UpdateChannel.Beta : UpdateChannel.Stable))
        {
            RevertBetaToggle();
            return;
        }
        if (betas) await Check();
        else if (update is not null && AppMetadata.IsBetaTag(update.Tag)) SetUpdate(null);
    }

    void RevertBetaToggle()
    {
        revertingBetaToggle = true;
        ReceiveBetas = !ReceiveBetas;
        revertingBetaToggle = false;
    }

    /// <summary>Looks up the stable release to go back to; the window confirms and installs it.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    async Task GoBack()
    {
        if (disposed || IsChecking) return;
        await RunCheck(async token =>
        {
            var stable = await updates.FindStableRelease(token);
            if (disposed || token.IsCancellationRequested) return;
            if (stable is not null)
            {
                Status = "";
                StableReleaseFound?.Invoke(stable);
                return;
            }
            // nothing older to go back to: a stable release newer than this beta may already be out
            var newer = await updates.CheckForUpdates(token);
            if (disposed || token.IsCancellationRequested) return;
            SetUpdate(newer);
            Status = newer is null ? Loc.T("SettingsVM_About_NoStableRelease") : "";
            if (newer is not null) UpdateFound?.Invoke(newer);
        });
    }

    /// <summary>Runs a request to the release feed, showing its progress and errors beside the button.</summary>
    async Task RunCheck(Func<CancellationToken, Task> request)
    {
        var cts = Cts.Replace(ref checkCts, cancelPrevious: true);
        var token = cts.Token;
        IsChecking = true;
        StatusIsError = false;
        Status = Loc.T("SettingsVM_About_Checking");
        try
        {
            await request(token);
        }
        catch (Exception) when (disposed || token.IsCancellationRequested)
        {
            // Window closed or check superseded: leave state quiet.
        }
        catch (OperationCanceledException ex)
        {
            ReportCheckFailure(Loc.T("SettingsVM_About_TimedOut"), ex);
        }
        catch (TimeoutException ex)
        {
            ReportCheckFailure(Loc.T("SettingsVM_About_TimedOut"), ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException)
        {
            ReportCheckFailure(Loc.T("SettingsVM_About_NoInternet"), ex);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            ReportCheckFailure(Loc.T("SettingsVM_About_RepoUnreachable"), ex);
        }
        catch (Exception ex)
        {
            ReportCheckFailure(Loc.T("SettingsVM_About_CheckFailed", ex.Message), ex);
        }
        finally
        {
            if (!disposed)
                IsChecking = false;
        }
    }

    void ReportCheckFailure(string message, Exception ex)
    {
        Log.Warn("the update check failed", ex);
        SetUpdate(null);
        StatusIsError = true;
        Status = message;
    }

    [RelayCommand]
    void OpenRepository() => Open(metadata.RepositoryLink);

    [RelayCommand]
    void OpenLicense() => Open("https://www.gnu.org/licenses/agpl-3.0.html");

    void Open(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!LinkGuard.IsFetchableLink(url, out var uri, requireHttps: true) ||
            !LinkGuard.OpenExternal(uri.AbsoluteUri))
        {
            StatusIsError = true;
            Status = Loc.T("SettingsVM_About_OpenBrowserFailed", url);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cts.CancelAndDispose(ref checkCts);
    }
}
