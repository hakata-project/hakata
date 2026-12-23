using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Outcome of probing a provider's /models (and optionally audio) catalog endpoints.</summary>
internal sealed record ProviderProbeResult(
    bool Succeeded,
    IReadOnlyList<ModelListing>? Chat,
    IReadOnlyList<ModelListing>? Speech,
    IReadOnlyList<ModelListing>? Sound,
    bool TimedOut,
    string? ErrorStatus,
    string? ErrorDetail);

/// <summary>Shared /models probing: URL validation, 10s timeout, catalog caching, and status formatting.</summary>
internal static class ProviderProbeService
{
    // The shared HttpClient timeout is 5 minutes; probing must fail fast so UI actions do not hang.
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    internal static bool ValidateBaseUrl(
        string? rawBaseUrl,
        string? providerLabel,
        out string url,
        out string? errorMessage,
        string? missingUrlMessage = null)
    {
        url = rawBaseUrl?.Trim() ?? "";
        if (url.Length == 0)
        {
            errorMessage = missingUrlMessage ?? Loc.T("Validation_ProviderMissingBaseUrl");
            return false;
        }
        if (!SettingsValidator.IsHttp(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            var label = string.IsNullOrWhiteSpace(providerLabel) ? url : providerLabel.Trim();
            errorMessage = Loc.T("Validation_ProviderInvalidBaseUrl", label);
            return false;
        }
        errorMessage = null;
        return true;
    }

    internal static string FormatFailureStatus(string baseUrl, Exception ex)
    {
        var requestUrl = ProviderErrors.SafeUrl(() => ProviderUrls.ModelsUrl(baseUrl));
        return ProviderErrors.StatusMessage(ex, Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':', '\uFF1A'), requestUrl);
    }

    internal static async Task<ProviderProbeResult> ProbeAsync(
        HttpClient http,
        SettingsService settingsService,
        string baseUrl,
        string? apiKey,
        IReadOnlyList<CustomHeader>? headers = null,
        bool includeAudio = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var url = baseUrl.Trim();
        var key = apiKey?.Trim() ?? "";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        IReadOnlyList<ModelListing>? chat = null;
        IReadOnlyList<ModelListing>? speech = null;
        IReadOnlyList<ModelListing>? sound = null;
        var timedOut = false;
        Exception? failure = null;

        try
        {
            chat = await CatalogApi.ListModelCatalogAsync(http, url, key, timeoutCts.Token, headers);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Log.Warn($"the model list of {ProviderErrors.Host(url)} did not load in time", ex);
            timedOut = true;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Log.Warn($"the model list of {ProviderErrors.Host(url)} did not load", ex);
            failure = ex;
        }

        ct.ThrowIfCancellationRequested();

        if (includeAudio && failure is null && !timedOut)
        {
            try
            {
                speech = await AudioCatalogAsync(http, url, key, type: null, headers, timeoutCts.Token, ct);
                ct.ThrowIfCancellationRequested();
                sound = await AudioCatalogAsync(http, url, key, type: "tts", headers, timeoutCts.Token, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Optional audio routes timing out must not turn a successful /models probe into a failure
                // or wipe/cache empty audio lists.
            }
        }

        ct.ThrowIfCancellationRequested();

        if (chat is not null)
        {
            if (includeAudio && speech is not null && sound is not null)
            {
                settingsService.SetCachedCatalogs(url, key,
                    new CachedCatalogs(chat, speech, sound, DateTimeOffset.UtcNow, HasAudio: true));
            }
            else if (settingsService.GetCachedCatalogs(url, key) is { } existing)
            {
                settingsService.SetCachedCatalogs(url, key,
                    new CachedCatalogs(chat, speech ?? existing.Speech, sound ?? existing.Sound, DateTimeOffset.UtcNow, HasAudio: existing.HasAudio));
            }
            else if (!includeAudio)
            {
                settingsService.SetCachedCatalogs(url, key,
                    new CachedCatalogs(chat, Array.Empty<ModelListing>(), Array.Empty<ModelListing>(), DateTimeOffset.UtcNow, HasAudio: false));
            }
        }

        if (timedOut)
        {
            return new ProviderProbeResult(false, chat, speech, sound, TimedOut: true,
                ErrorStatus: Loc.T("SettingsVM_Providers_ConnectionFailedTimedOut"),
                ErrorDetail: null);
        }
        if (failure is not null)
        {
            return new ProviderProbeResult(false, chat, speech, sound, TimedOut: false,
                ErrorStatus: FormatFailureStatus(url, failure),
                ErrorDetail: failure.Message);
        }
        return new ProviderProbeResult(true, chat, speech, sound, TimedOut: false, ErrorStatus: null, ErrorDetail: null);
    }

    /// <summary>An audio listing, empty when the provider has no such route (404/405/501), or null on transient failure.</summary>
    static async Task<IReadOnlyList<ModelListing>?> AudioCatalogAsync(
        HttpClient http,
        string url,
        string apiKey,
        string? type,
        IReadOnlyList<CustomHeader>? headers,
        CancellationToken timeoutCt,
        CancellationToken outerCt)
    {
        try
        {
            return await CatalogApi.ListAudioModelsAsync(http, url, apiKey, timeoutCt, type, headers);
        }
        catch (OperationCanceledException) when (outerCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return null; }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            outerCt.ThrowIfCancellationRequested();
            return Array.Empty<ModelListing>();
        }
        catch (Exception)
        {
            outerCt.ThrowIfCancellationRequested();
            return null;
        }
    }
}
