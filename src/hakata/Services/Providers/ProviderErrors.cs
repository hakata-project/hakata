using System;
using System.Net;
using System.Net.Http;

namespace Hakata.Services;

/// <summary>Maps a provider-call failure to a short status line that names the fix. The raw exception
/// message is not lost: the caller keeps it on the status tooltip (<c>StatusDetail</c>).</summary>
internal static class ProviderErrors
{
    /// <summary>The status line for <paramref name="ex"/>. <paramref name="what"/> prefixes the
    /// passthrough case ("Sound failed: …"); <paramref name="url"/> is the request URL when the caller
    /// knows it, so route and reachability failures can name what to check.</summary>
    internal static string StatusMessage(Exception ex, string what, string? url = null) => ex switch
    {
        HttpRequestException { StatusCode: { } code } when code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "The provider rejected the API key — check it in Settings → Providers",
        HttpRequestException { StatusCode: { } code } when code == HttpStatusCode.NotFound =>
            url is { Length: > 0 }
                ? $"No such route at {Clip(url)} — check the base URL in Settings → Providers"
                : "No such route at the provider — check the base URL in Settings → Providers",
        HttpRequestException { StatusCode: { } code } when code == HttpStatusCode.TooManyRequests =>
            "Rate limited by the provider — wait a moment or switch model/tier",
        HttpRequestException { StatusCode: { } code } when (int)code >= 500 =>
            $"The provider's server failed ({(int)code}) — try again shortly",
        HttpRequestException { StatusCode: { } code } =>
            $"The provider answered {(int)code} — check that provider's settings",
        // no HTTP status but a transport-level cause: the host never answered at all
        HttpRequestException { InnerException: not null } =>
            url is { Length: > 0 }
                ? $"Could not reach {Host(url)} — check the connection and the base URL in Settings → Providers"
                : "Could not reach the provider — check the connection and the base URL in Settings → Providers",
        _ => $"{what} failed: {ex.Message}",
    };

    /// <summary>The request URL for messages, or null when the settings hold something unparsable —
    /// naming the URL must never throw inside an error handler.</summary>
    internal static string? SafeUrl(Func<string> build)
    {
        try { return build(); }
        catch (Exception) { return null; }
    }

    // tab indexes of the TabControl in SettingsWindow.axaml (About is hidden on first run but keeps its index)
    internal const int ProvidersTab = 0, ModelsTab = 1, SpeechTab = 2;

    /// <summary>The Settings tab that fixes this failure, or null when no settings change helps.</summary>
    internal static int? SettingsTabFor(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => ProvidersTab,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => ProvidersTab,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => ModelsTab,
        HttpRequestException { StatusCode: { } code } when (int)code >= 500 => null,
        HttpRequestException { StatusCode: not null } => ProvidersTab,
        HttpRequestException { InnerException: not null } => ProvidersTab,
        _ => null,
    };

    static string Host(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : Clip(url);

    // Strip query, fragment, and userinfo before placing a URL in a user-facing status line.
    static string Clip(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var b = new UriBuilder(uri) { Query = "", Fragment = "", UserName = "", Password = "" };
            url = b.Uri.ToString().TrimEnd('/');
        }
        return url.Length <= 80 ? url : url[..79] + "…";
    }
}
