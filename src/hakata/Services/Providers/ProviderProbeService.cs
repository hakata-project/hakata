using System;
using System.Collections.Generic;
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
    IReadOnlyList<ModelListing> Speech,
    IReadOnlyList<ModelListing> Sound,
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
        if (!SettingsValidator.IsHttp(url))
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
        return ProviderErrors.StatusMessage(ex, Loc.T("Onboarding_Provider_Failed", "").TrimEnd(' ', ':'), requestUrl);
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
        var url = baseUrl.Trim();
        var key = apiKey?.Trim() ?? "";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        IReadOnlyList<ModelListing>? chat = null;
        IReadOnlyList<ModelListing> speech = Array.Empty<ModelListing>();
        IReadOnlyList<ModelListing> sound = Array.Empty<ModelListing>();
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
        catch (OperationCanceledException)
        {
            timedOut = true;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        var audioTimedOut = false;
        if (includeAudio && failure is null && !timedOut && !ct.IsCancellationRequested)
        {
            try
            {
                speech = await AudioCatalogAsync(http, url, key, type: null, headers, timeoutCts.Token);
                sound = await AudioCatalogAsync(http, url, key, type: "tts", headers, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Optional audio routes timing out must not turn a successful /models probe into a failure
                // or cache empty audio lists for 24h.
                audioTimedOut = true;
            }
        }

        if (chat is not null && !audioTimedOut)
        {
            settingsService.SetCachedCatalogs(url, key,
                new CachedCatalogs(chat, speech, sound, DateTimeOffset.UtcNow));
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

    /// <summary>An audio listing, or an empty one: a provider without those routes (OpenAI, Groq) answers 404.</summary>
    static async Task<IReadOnlyList<ModelListing>> AudioCatalogAsync(
        HttpClient http,
        string url,
        string apiKey,
        string? type,
        IReadOnlyList<CustomHeader>? headers,
        CancellationToken ct)
    {
        try
        {
            return await CatalogApi.ListAudioModelsAsync(http, url, apiKey, ct, type, headers);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return Array.Empty<ModelListing>();
        }
    }
}
