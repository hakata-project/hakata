using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>A published release newer than the running build.</summary>
internal sealed record UpdateResponse(string Tag, string Url, string ReleaseNotes);

internal interface IUpdateService
{
    /// <summary>The newer release, or null when this build is current or no feed is configured.</summary>
    Task<UpdateResponse?> CheckForUpdates();

    /// <summary>The newer release, or null when this build is current or no feed is configured.</summary>
    Task<UpdateResponse?> CheckForUpdates(CancellationToken cancellationToken) => CheckForUpdates();
}

/// <summary>
/// Checks for updates: installed builds query the Velopack feed as the single source of truth
/// (and fetch release notes for that version from GitHub); portable and dev builds read the GitHub
/// "latest release" endpoint directly.
/// </summary>
internal sealed class UpdateService : IUpdateService
{
    readonly AppMetadata metadata;
    readonly HttpClient http;
    readonly IUpdateInstaller installer;

    public UpdateService(AppMetadata metadata, HttpClient http, IUpdateInstaller? installer = null, AppSettings? settings = null)
    {
        this.metadata = metadata;
        this.http = http;
        this.installer = installer ?? new VelopackInstaller(metadata, settings);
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

                var (tag, url, notes) = await FetchReleaseMetadataAsync(version, cts.Token, cancellationToken).ConfigureAwait(false);
                return new UpdateResponse(tag, url, notes);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                && installer.StageBlockReason == UpdateStageBlockReason.ReadOnlyLocation)
            {
                // Velopack's UpdateManager.CheckForUpdatesAsync calls GetOrCreateStagedUserId() -> PackagesDir
                // and throws when /var/tmp/velopack is unwritable; fall through to the GitHub latest-release
                // endpoint so UpdaterWindow can surface InfoReadOnly with the release link.
            }
        }

        if (metadata.APILink.Length == 0) return null;

        var json = await SendGitHubGetAsync(metadata.APILink, throwOnErrorStatus: true, cts.Token).ConfigureAwait(false);
        if (json is null) return null;

        if (!TryParseRelease(json, out var rawTag, out var releaseUrl, out var releaseNotes) || rawTag.Length == 0)
            return null;
        var parsedVersion = TagVersion(rawTag);
        // an unreadable tag claims no update instead of failing the whole check
        if (parsedVersion is null || NormalizeVersion(metadata.Version) >= NormalizeVersion(parsedVersion)) return null;
        if (releaseUrl.Length > 0 && !IsTrustedReleaseUrl(releaseUrl, metadata))
            releaseUrl = metadata.ReleaseByTagLink(Uri.EscapeDataString(rawTag));
        return new UpdateResponse(TrimTagPrefix(rawTag), releaseUrl, releaseNotes);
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
                if (json is null || !TryParseRelease(json, out var rawTag, out var url, out var notes)) continue;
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

    async Task<string?> SendGitHubGetAsync(string url, bool throwOnErrorStatus, CancellationToken ct)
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
        return await ProviderHttp.ReadTextCappedAsync(response.Content, 256_000, ct).ConfigureAwait(false);
    }

    static bool TryParseRelease(string json, out string tag, out string url, out string notes)
    {
        tag = url = notes = "";
        if (Jsons.TryParse(json) is not { ValueKind: JsonValueKind.Object } root) return false;
        tag = Jsons.Str(root, "tag_name").Trim();
        url = Jsons.Str(root, "html_url");
        notes = Jsons.Str(root, "body");
        return true;
    }

    static string TrimTagPrefix(string tag) => tag.TrimStart('v', 'V');

    static Version NormalizeVersion(Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>"v1.2.3" or "1.2.3-rc1": only the leading numbers compare, a suffix never throws.</summary>
    static Version? TagVersion(string tag)
    {
        var text = TrimTagPrefix(tag);
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
        return Version.TryParse(text[..end].TrimEnd('.'), out var version) ? version : null;
    }
}
