using System;
using System.Net;
using System.Net.Http;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>Maps a provider-call failure to a short status line that names the fix. The raw exception
/// message is not lost: the caller keeps it on the status tooltip (<c>StatusDetail</c>).</summary>
internal static class ProviderErrors
{
    internal const string RequestUrlDataKey = "Hakata.RequestUrl";

    /// <summary>Marks an exception whose message quotes the model's answer, which may be the user's text.</summary>
    internal const string QuotesAnswerDataKey = "Hakata.QuotesAnswer";

    /// <summary>The status line for <paramref name="ex"/>. <paramref name="what"/> prefixes the
    /// passthrough case ("Sound failed: …"); <paramref name="url"/> is the fallback request URL when
    /// the exception does not carry the actual failing request URL.</summary>
    internal static string StatusMessage(Exception ex, string what, string? url = null)
    {
        var effectiveUrl = ex.Data[RequestUrlDataKey] as string is { Length: > 0 } actualUrl ? actualUrl : url;
        return ex switch
        {
            HttpRequestException { StatusCode: { } code } when code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                Loc.T("Errors_ProviderUnauthorized"),
            HttpRequestException { StatusCode: { } code } when code == HttpStatusCode.NotFound =>
                effectiveUrl is { Length: > 0 }
                    ? Loc.T("Errors_ProviderNotFoundUrl", Clip(effectiveUrl))
                    : Loc.T("Errors_ProviderNotFound"),
            HttpRequestException { StatusCode: { } code } when code == HttpStatusCode.TooManyRequests =>
                Loc.T("Errors_ProviderRateLimited"),
            HttpRequestException { StatusCode: { } code } when (int)code >= 500 =>
                Loc.T("Errors_ProviderServerError", (int)code),
            HttpRequestException { StatusCode: { } code } =>
                Loc.T("Errors_ProviderHttpStatus", (int)code),
            // no HTTP status but a transport-level cause: the host never answered at all
            HttpRequestException { InnerException: not null } =>
                effectiveUrl is { Length: > 0 }
                    ? Loc.T("Errors_ProviderUnreachableHost", Host(effectiveUrl))
                    : Loc.T("Errors_ProviderUnreachable"),
            _ => Loc.T("Errors_ProviderGeneric", what, ex.Message),
        };
    }

    /// <summary>The request URL for messages, or null when the settings hold something unparsable -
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

    /// <summary>The Settings tab that fixes a speech/sound provider failure, or null when no settings change helps.</summary>
    public static int? SettingsTabForSpeech(Exception ex, bool hasCustomUrl) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => ProvidersTab,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => SpeechTab,
        HttpRequestException { StatusCode: { } code } when (int)code >= 500 => null,
        HttpRequestException { StatusCode: not null } => hasCustomUrl ? SpeechTab : ProvidersTab,
        HttpRequestException { InnerException: not null } => hasCustomUrl ? SpeechTab : ProvidersTab,
        _ => null,
    };

    internal static string Host(string url) =>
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
