using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>The speech half of <see cref="OpenAiCompatibleProvider"/>: the WAV upload with its
/// base64 fallback and the speech render. The audio URLs live in <see cref="ProviderUrls"/>,
/// the audio model catalog in <see cref="CatalogApi"/>.</summary>
public sealed partial class OpenAiCompatibleProvider
{
    // fetched once per provider for the prices they publish; a provider without one answers 404 and that failed fetch is
    // dropped again, so the next speech call asks once more
    readonly ConcurrentDictionary<string, Task<List<ModelListing>?>> catalogs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One rendered clip past this is refused: a file link is not a place to stream bytes into memory.</summary>
    internal const int MaxSpeechBytes = 32_000_000;
    static readonly TimeSpan CatalogProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>True when two absolute URLs share scheme, host, and port so credentials and custom headers stay on the same origin.</summary>
    internal static bool SameOrigin(string urlA, string urlB) =>
        Uri.TryCreate(urlA, UriKind.Absolute, out var a) &&
        Uri.TryCreate(urlB, UriKind.Absolute, out var b) &&
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    /// <summary>Uploads one WAV recording and returns the transcript text.</summary>
    public async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null)
    {
        var route = settings.SpeechRoute;
        // a chat-only surface has no transcription route at all, so the user can name the endpoint instead
        var url = ProviderUrls.OrOverride(settings.SpeechUrl, () => ProviderUrls.AudioUrl(route.BaseUrl));
        var sameOrigin = string.IsNullOrWhiteSpace(settings.SpeechUrl) || SameOrigin(url, route.BaseUrl);
        var apiKey = sameOrigin ? route.ApiKey : "";
        var headers = sameOrigin ? settings.CustomHeaders : null;
        var model = settings.EffectiveSpeechModel;

        double? reported;
        string text;
        using (var upload = await ProviderHttp.PostAsync(http, url, WavForm(wav, model), apiKey, ct, headers))
        {
            // 400/404/415: the route is there but wants base64 audio in a JSON body instead of a file part
            // (some surfaces take {audio: data-uri, model}, OpenRouter {input_audio}); OpenAI, Groq and local
            // servers take the multipart form and answer 200 straight away
            if (upload.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnsupportedMediaType)
            {
                using var json = await ProviderHttp.PostAsync(http, url, WavJson(wav, model), apiKey, ct, headers);
                if (upload.StatusCode == HttpStatusCode.BadRequest &&
                    json.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnsupportedMediaType)
                {
                    await ProviderHttp.EnsureOk(upload, ct);
                }
                (text, reported) = await TranscriptAsync(json, ct);
            }
            else
            {
                (text, reported) = await TranscriptAsync(upload, ct);
            }
        }

        // the provider's own number wins; then its published per-minute rate; then the manual price
        // the user typed for providers that publish nothing
        var perMinute = (sameOrigin ? (await ListingAsync(route, model, tts: false, ct))?.PricePerMinute : null)
                        ?? (settings.SpeechPricePerMinute > 0 ? settings.SpeechPricePerMinute : null);
        onCost?.Invoke(reported ?? Pricing.PerMinutes(Wav.Seconds(wav), perMinute) ?? 0);
        return text;
    }

    static HttpContent WavForm(byte[] wav, string model)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        if (model.Length > 0) form.Add(new StringContent(model), "model");
        return form;
    }

    static HttpContent WavJson(byte[] wav, string model)
    {
        var payload = new
        {
            model = model.Length > 0 ? model : null,
            audio = "data:audio/wav;base64," + Convert.ToBase64String(wav),
        };
        return ProviderHttp.JsonContent(payload);
    }

    static async Task<(string Text, double? ReportedCost)> TranscriptAsync(HttpResponseMessage res, CancellationToken ct)
    {
        await ProviderHttp.EnsureOk(res, ct);
        string body;
        try
        {
            body = await ProviderHttp.ReadTextCappedAsync(res.Content, ProviderHttp.MaxBody, ct);
        }
        catch (HttpRequestException ex)
        {
            ProviderHttp.AttachRequestUrl(ex, res.RequestMessage?.RequestUri);
            throw;
        }
        var root = Jsons.TryParse(body);
        // an OpenAI-compatible endpoint answers {"text": "…"}; a raw body is the transcript itself
        var transcript = root is { } parsed && Jsons.TryProp(parsed, "text", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        var text = (transcript ?? body).Trim();
        // some providers bill the call and say so (`usage` carrying `cost` and `seconds`)
        double? cost = root is { } billed ? Jsons.ReportedCost(billed) : null;
        return (text, cost);
    }

    /// <summary>The catalog entry for a speech model; the published prices live there. The fetch is cached per provider,
    /// and a failed one is dropped so the next call retries: concurrent callers normally share one task.</summary>
    Task<ModelListing?> ListingAsync(ProviderRoute route, string model, bool tts, CancellationToken ct)
    {
        var key = (tts ? "tts|" : "stt|") + route.BaseUrl + "|" + route.ApiKey;
        return Fetch();

        async Task<ModelListing?> Fetch()
        {
            // the cached task must not capture any one caller's token: one cancel would hand every
            // concurrent waiter a null ("free"); the fetch runs on a bounded probe timeout, each caller
            // cancels only its own wait
            var task = catalogs.GetOrAdd(key, _ => FetchCatalog(route, tts, CancellationToken.None));
            List<ModelListing>? list;
            try { list = await task.WaitAsync(ct); }
            catch (OperationCanceledException)
            {
                _ = task.ContinueWith(
                    t => { if (!t.IsCompletedSuccessfully || t.Result is null) catalogs.TryRemove(KeyValuePair.Create(key, t)); },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return null;
            }
            // a failed or timed-out fetch must not cache its null forever, so drop the entry for a retry (#0057);
            // done after the await because GetOrAdd inserts only once the factory returns
            if (list is null) catalogs.TryRemove(KeyValuePair.Create(key, task));
            return list?.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase));
        }
    }

    async Task<List<ModelListing>?> FetchCatalog(ProviderRoute route, bool tts, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(CatalogProbeTimeout);
        try
        {
            return await CatalogApi.ListAudioModelsAsync(http, route.BaseUrl, route.ApiKey, probeCts.Token, tts ? "tts" : null, settings.CustomHeaders)
                .WaitAsync(probeCts.Token);
        }
        catch (Exception)
        {
            // no catalog (yet) or probe timed out means no published price, which the caller reads as "this one is free to us"
            return null;
        }
    }

    /// <summary>Renders text to speech. The compat route answers raw MP3; the native route beside it answers a
    /// JSON envelope carrying base64 audio (or a URL to fetch it), so both shapes are unwrapped here.</summary>
    public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
    {
        var route = settings.SoundRoute;
        // a chat-only surface has no speech route at all, so the user can name the endpoint instead
        var url = ProviderUrls.OrOverride(settings.SoundUrl, () => ProviderUrls.SpeakUrl(route.BaseUrl));
        var sameOrigin = string.IsNullOrWhiteSpace(settings.SoundUrl) || SameOrigin(url, route.BaseUrl);
        var apiKey = sameOrigin ? route.ApiKey : "";
        var headers = sameOrigin ? settings.CustomHeaders : null;
        // no response_format on purpose: the provider then answers in a format its model supports, and the
        // response says which one (a wav-only model asked for mp3 just fails); an empty voice omits the field
        // so the provider uses its own default
        var model = settings.EffectiveSoundModel;
        var voice = settings.EffectiveSoundVoice;
        var payload = new
        {
            model = model.Length > 0 ? model : null,
            input = text,
            voice = voice.Length > 0 ? voice : null,
        };
        using var res = await ProviderHttp.PostJsonOkAsync(http, url, payload, apiKey, ct, headers);
        var rawMime = res.Content.Headers.ContentType?.MediaType?.Trim();
        var mime = string.IsNullOrEmpty(rawMime) ? "audio/mpeg" : rawMime;
        byte[] body;
        try
        {
            body = await ProviderHttp.ReadBytesCappedAsync(res.Content, MaxSpeechBytes, ct);
        }
        catch (HttpRequestException ex)
        {
            ProviderHttp.AttachRequestUrl(ex, res.RequestMessage?.RequestUri);
            throw;
        }
        if (body.Length == 0) throw new HttpRequestException(Loc.T("Errors_ProviderEmptyAudio"));
        var isJsonOrText = mime.Contains("json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mime, "text/plain", StringComparison.OrdinalIgnoreCase)
            || ((string.IsNullOrEmpty(rawMime) || string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                && LooksLikeJsonObject(body));
        if (!isJsonOrText)
            return (body, mime, await SynthesisCostAsync(route, text, reported: null, sameOrigin, ct));

        var json = Encoding.UTF8.GetString(body);
        var envelope = await EnvelopeAsync(json, ct) ?? throw new HttpRequestException(ProviderHttp.Describe(json));
        if (envelope.Audio.Length == 0) throw new HttpRequestException(Loc.T("Errors_ProviderEmptyAudio"));
        return (envelope.Audio, envelope.MimeType, await SynthesisCostAsync(route, text, envelope.ReportedCost, sameOrigin, ct));
    }

    static bool LooksLikeJsonObject(ReadOnlySpan<byte> body)
    {
        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            body = body[3..];
        foreach (var b in body)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return b == (byte)'{';
        }
        return false;
    }

    /// <summary>The provider's own price for the render, else its published per-character rate,
    /// else the manual price from settings.</summary>
    async Task<double> SynthesisCostAsync(ProviderRoute route, string text, double? reported, bool lookupCatalog, CancellationToken ct)
    {
        if (reported is { } amount) return amount;
        var perMChars = (lookupCatalog ? (await ListingAsync(route, settings.EffectiveSoundModel, tts: true, ct))?.PricePerMChars : null)
                        ?? (settings.SoundPricePerMChars > 0 ? settings.SoundPricePerMChars : null);
        return Pricing.PerChars(text.Length, perMChars) ?? 0;
    }

    /// <summary>The audio inside a JSON speech envelope, or null when the body is not one.</summary>
    async Task<(byte[] Audio, string MimeType, double? ReportedCost)?> EnvelopeAsync(string json, CancellationToken ct)
    {
        if (Jsons.TryParse(json) is not { ValueKind: JsonValueKind.Object } root) return null;
        var audio = root.TryGetProperty("audio", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        var mime = Jsons.Str(audio, "mime_type");

        var cost = Jsons.ReportedCost(root);

        var base64 = Jsons.Str(audio, "b64_json");
        if (base64.Length > 0)
        {
            if (mime.Length == 0) mime = "audio/mpeg";
            // refused before decoding: the allocation happens inside Convert, not after a length check
            if (base64.Length > MaxSpeechBytes * 4 / 3 + 4) throw ProviderHttp.TooBig(MaxSpeechBytes);
            try { return (Convert.FromBase64String(base64), mime, cost); }
            catch (FormatException) { return null; }
        }

        // a stored file is handed back as a link; it is signed, so the provider key stays here.
        // The link client carries no credentials, follows no redirects and connects only to the
        // address it validated, so a rebinding DNS answer cannot turn this into an internal probe.
        if (Jsons.Str(audio, "url").Trim() is { Length: > 0 } link)
        {
            if (!LinkGuard.IsFetchableLink(link, out var uri, requireHttps: true))
                throw new HttpRequestException(Loc.T("Errors_SpeechUnsafeAudioUrl"));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var fetched = await ProviderHttp.SendAsync(LinkGuard.LinkHttp, req, ct);
            await ProviderHttp.EnsureOk(fetched, ct);
            if (mime.Length == 0)
                mime = fetched.Content.Headers.ContentType?.MediaType ?? "audio/mpeg";
            try
            {
                return (await ProviderHttp.ReadBytesCappedAsync(fetched.Content, MaxSpeechBytes, ct), mime, cost);
            }
            catch (HttpRequestException ex)
            {
                ProviderHttp.AttachRequestUrl(ex, uri);
                throw;
            }
        }
        return null;
    }
}
