using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;
using Velopack;

namespace Hakata.Services;

/// <summary>A published release newer than the running build.</summary>
internal sealed record UpdateResponse(string Tag, string Url, string ReleaseNotes);

internal interface IUpdateService
{
    /// <summary>The newer release, or null when this build is current or no feed is configured.</summary>
    Task<UpdateResponse?> CheckForUpdates();

    /// <summary>The newer release, or null when this build is current or no feed is configured.</summary>
    Task<UpdateResponse?> CheckForUpdates(CancellationToken cancellationToken) => CheckForUpdates();

    /// <summary>The stable release this beta build can go back to, or null when there is none for this platform.</summary>
    Task<UpdateResponse?> FindStableRelease(CancellationToken cancellationToken) => Task.FromResult<UpdateResponse?>(null);

    /// <summary>Deletes a beta that was downloaded but not installed, which would otherwise install itself on
    /// the next launch. False when it is still there.</summary>
    bool DiscardDownloadedBeta() => true;
}

/// <summary>
/// Checks for updates: installed builds query the Velopack feed as the single source of truth
/// (and fetch release notes for that version from GitHub); portable and dev builds read the GitHub
/// releases API directly.
/// </summary>
internal sealed class UpdateService : IUpdateService
{
    const int MaxReleaseBytes = 256_000;
    // ten releases, each listing every asset of every platform
    const int MaxReleaseListBytes = 4 * 1024 * 1024;

    readonly AppMetadata metadata;
    readonly HttpClient http;
    readonly IUpdateInstaller installer;
    readonly IUpdateInstaller rollbackInstaller;
    readonly AppSettings? settings;

    public UpdateService(AppMetadata metadata, HttpClient http, IUpdateInstaller? installer = null, AppSettings? settings = null,
        IUpdateInstaller? rollbackInstaller = null)
    {
        this.metadata = metadata;
        this.http = http;
        this.settings = settings;
        this.installer = installer ?? new VelopackInstaller(metadata, settings);
        this.rollbackInstaller = rollbackInstaller ?? new VelopackInstaller(metadata, settings, rollback: true);
    }

    public Task<UpdateResponse?> CheckForUpdates() => CheckForUpdates(CancellationToken.None);

    public async Task<UpdateResponse?> CheckForUpdates(CancellationToken cancellationToken)
    {
        // the feed is tiny: bound the wait and cap the body, a hung or huge feed must not hang the check
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        if (installer.IsAvailable)
        {
            try
            {
                var version = await installer.CheckAsync(cts.Token).ConfigureAwait(false);
                if (version is null) return null;
                Log.Info($"update {version} found");

                var (tag, url, notes) = await FetchReleaseMetadataAsync(version, cts.Token, cancellationToken).ConfigureAwait(false);
                return new UpdateResponse(tag, url, notes);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                && installer.StageBlockReason == UpdateStageBlockReason.ReadOnlyLocation)
            {
                Log.Warn("updates cannot be installed from this location, only the release page is offered", ex);
                // Velopack's UpdateManager.CheckForUpdatesAsync calls GetOrCreateStagedUserId() -> PackagesDir
                // and throws when /var/tmp/velopack is unwritable; fall through to the GitHub latest-release
                // endpoint so UpdaterWindow can surface InfoReadOnly with the release link.
            }
        }

        if (metadata.APILink.Length == 0) return null;

        var release = metadata.WantsBetas(settings)
            ? await FetchNewestReleaseAsync(cts.Token).ConfigureAwait(false)
            : await FetchLatestStableAsync(cts.Token).ConfigureAwait(false);
        if (release is null || release.Version <= metadata.Version) return null;
        Log.Info($"update {release.Version} found");
        return release.Response;
    }

    public async Task<UpdateResponse?> FindStableRelease(CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        if (rollbackInstaller.IsAvailable)
        {
            try
            {
                var version = await rollbackInstaller.CheckAsync(cts.Token).ConfigureAwait(false);
                if (version is null) return null;

                var (tag, url, notes) = await FetchReleaseMetadataAsync(version, cts.Token, cancellationToken).ConfigureAwait(false);
                return new UpdateResponse(tag, url, notes);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                && rollbackInstaller.StageBlockReason == UpdateStageBlockReason.ReadOnlyLocation)
            {
                // same as in CheckForUpdates: the window can still show the release link
            }
        }

        if (metadata.APILink.Length == 0) return null;
        var release = await FetchLatestStableAsync(cts.Token).ConfigureAwait(false);
        return release is not null && release.Version < metadata.Version ? release.Response : null;
    }

    /// <summary>True on the first run after an update. Going back to an older version is not an update.</summary>
    internal static bool IsNewVersion(AppSettings settings, AppMetadata metadata) =>
        !SemanticVersion.TryParse(settings.LastNotesVersion, out var last) || metadata.Version > last;

    /// <summary>The release of the running version with its notes, or null when it is not published.</summary>
    public async Task<UpdateResponse?> FetchRunningRelease()
    {
        if (metadata.APILink.Length == 0) return null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var json = await SendGitHubGetAsync(metadata.ReleaseApiLink($"v{metadata.Version}"), throwOnErrorStatus: false, cts.Token)
            .ConfigureAwait(false);
        return json is not null && Jsons.TryParse(json) is { } root ? ReadRelease(root)?.Response : null;
    }

    public bool DiscardDownloadedBeta()
    {
        return !AppMetadata.IsBetaTag(installer.PendingVersion ?? "")
            || installer.DiscardPending() == UpdateOutcome.Succeeded;
    }

    sealed record GitHubRelease(SemanticVersion Version, UpdateResponse Response);

    async Task<GitHubRelease?> FetchLatestStableAsync(CancellationToken ct)
    {
        var json = await SendGitHubGetAsync(metadata.APILink, throwOnErrorStatus: true, ct).ConfigureAwait(false);
        return json is not null && Jsons.TryParse(json) is { } root ? ReadRelease(root) : null;
    }

    /// <summary>The highest version among the recent releases, betas included.</summary>
    async Task<GitHubRelease?> FetchNewestReleaseAsync(CancellationToken ct)
    {
        var json = await SendGitHubGetAsync(metadata.RecentReleasesApiLink, throwOnErrorStatus: true, ct, MaxReleaseListBytes)
            .ConfigureAwait(false);
        if (json is null || Jsons.TryParse(json) is not { ValueKind: JsonValueKind.Array } list) return null;

        GitHubRelease? newest = null;
        foreach (var item in list.EnumerateArray())
        {
            var release = ReadRelease(item);
            if (release is not null && (newest is null || release.Version > newest.Version))
                newest = release;
        }
        return newest;
    }

    /// <summary>Null for an unreadable tag: it claims no update instead of failing the whole check.</summary>
    GitHubRelease? ReadRelease(JsonElement json)
    {
        if (!TryParseRelease(json, out var rawTag, out var url, out var notes)) return null;
        var tag = TrimTagPrefix(rawTag);
        if (!SemanticVersion.TryParse(tag, out var version)) return null;
        if (url.Length > 0 && !IsTrustedReleaseUrl(url, metadata))
            url = metadata.ReleaseByTagLink(Uri.EscapeDataString(rawTag));
        return new GitHubRelease(version, new UpdateResponse(tag, url, notes));
    }

    async Task<(string Tag, string Url, string Notes)> FetchReleaseMetadataAsync(string version, CancellationToken ct, CancellationToken callerCt)
    {
        var fallbackTag = TrimTagPrefix(version);
        var fallbackUrl = metadata.ReleaseByTagLink(Uri.EscapeDataString($"v{fallbackTag}"));
        if (metadata.APILink.Length == 0) return (fallbackTag, fallbackUrl, "");

        foreach (var candidate in new[] { $"v{fallbackTag}", fallbackTag })
        {
            try
            {
                var json = await SendGitHubGetAsync(metadata.ReleaseApiLink(candidate), throwOnErrorStatus: false, ct)
                    .ConfigureAwait(false);
                if (json is null || Jsons.TryParse(json) is not { } root ||
                    !TryParseRelease(root, out var rawTag, out var url, out var notes)) continue;
                var tag = TrimTagPrefix(rawTag);
                var safeUrl = IsTrustedReleaseUrl(url, metadata)
                    ? url
                    : metadata.ReleaseByTagLink(Uri.EscapeDataString(candidate));
                return (
                    tag.Length > 0 ? tag : fallbackTag,
                    safeUrl,
                    notes);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // notes and URL are presentation only: an already-succeeded Velopack check is never aborted
                break;
            }
        }

        return (fallbackTag, fallbackUrl, "");
    }

    internal static bool IsTrustedReleaseUrl(string? url, AppMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!Uri.TryCreate(metadata.RepoUrl, UriKind.Absolute, out var repo)) return false;
        if (!string.Equals(uri.Host, repo.Host, StringComparison.OrdinalIgnoreCase)) return false;
        var repoPrefix = repo.AbsolutePath.TrimEnd('/') + "/releases/";
        return uri.AbsolutePath.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase);
    }

    async Task<string?> SendGitHubGetAsync(string url, bool throwOnErrorStatus, CancellationToken ct,
        int maxBytes = MaxReleaseBytes)
    {
        // the client is the app-wide one shared with provider traffic, so the User-Agent travels on
        // this request instead of becoming a default header every other call would inherit
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(metadata.Title);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (throwOnErrorStatus)
            {
                throw new HttpRequestException(
                    Loc.T("Services_Updates_UnexpectedResponse", response.StatusCode),
                    null,
                    response.StatusCode);
            }
            return null;
        }
        return await ProviderHttp.ReadTextCappedAsync(response.Content, maxBytes, ct).ConfigureAwait(false);
    }

    static bool TryParseRelease(JsonElement root, out string tag, out string url, out string notes)
    {
        tag = url = notes = "";
        if (root.ValueKind != JsonValueKind.Object) return false;
        tag = Jsons.Str(root, "tag_name").Trim();
        url = Jsons.Str(root, "html_url");
        notes = Jsons.Str(root, "body");
        return true;
    }

    static string TrimTagPrefix(string tag) => tag.TrimStart('v', 'V');
}
