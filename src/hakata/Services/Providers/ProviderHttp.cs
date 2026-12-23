using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>The transport plumbing shared by every provider route: auth, status checks, capped
/// body reads with a deadline, and the line reader the SSE stream is parsed from.</summary>
internal static class ProviderHttp
{
    internal static readonly JsonSerializerOptions JsonOpts = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A whole JSON body past this is truncated: no real chat, listing or error body is bigger.</summary>
    internal const int MaxBody = 4_000_000;

    /// <summary>How long a non-streaming body may take to arrive before the read is cut.</summary>
    static readonly TimeSpan BodyDeadline = TimeSpan.FromMinutes(5);

    /// <summary>How long one read on the SSE stream may receive nothing before the stream is taken as
    /// stalled. Under ResponseHeadersRead the HttpClient timeout does not cover the response body, so a
    /// provider that sends its headers plus one chunk and then goes silent is cut here, not waited out.</summary>
    internal static readonly TimeSpan StreamIdle = TimeSpan.FromSeconds(60);

    /// <summary>Aggregate wall-clock limit for one SSE stream, even while chunks keep arriving.</summary>
    internal static readonly TimeSpan StreamDeadline = TimeSpan.FromMinutes(5);

    /// <summary>One SSE line longer than this reads as a broken stream, not as content.</summary>
    internal const int MaxSseLine = 1_000_000;

    static readonly HashSet<string> BlockedCustomHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Transfer-Encoding", "Connection",
        "Keep-Alive", "Upgrade", "TE", "Trailer", "Proxy-Authorization", "Proxy-Connection",
        "Authorization",
    };

    /// <summary>Bearer auth when a key is on file; a missing key stays headerless (local servers).</summary>
    internal static void WithAuth(HttpRequestMessage req, string? apiKey)
    {
        var key = apiKey?.Trim() ?? "";
        if (key.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>Applies user-defined headers to a provider request, skipping framing/host/newline-injected entries
    /// and never overwriting an Authorization header already set from the provider's API key.</summary>
    internal static void WithHeaders(HttpRequestMessage req, IReadOnlyList<CustomHeader>? headers)
    {
        if (headers is null || headers.Count == 0) return;
        foreach (var header in headers)
        {
            var name = header?.Name?.Trim() ?? "";
            var value = header?.Value ?? "";
            if (!IsValidCustomHeader(name, value)) continue;
            if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase) &&
                req.Headers.Authorization is not null)
                continue;
            req.Headers.TryAddWithoutValidation(name, value);
            // some providers take their key in a header of their own, such as "api-key"
            if (name.Contains("key", StringComparison.OrdinalIgnoreCase) || name.Contains("token", StringComparison.OrdinalIgnoreCase))
                Log.HideKey(value);
        }
    }

    internal static bool IsValidCustomHeader(string name, string value)
    {
        if (name.Length == 0 || BlockedCustomHeaders.Contains(name)) return false;
        if (name.IndexOfAny(['\r', '\n', ':', ' ', '\t']) >= 0) return false;
        if (value.IndexOfAny(['\r', '\n']) >= 0) return false;
        return true;
    }

    internal static bool TryParseProxyUri(string? raw, out Uri? uri)
    {
        uri = null;
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.IndexOfAny(['\r', '\n']) >= 0) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (string.IsNullOrEmpty(parsed.Host)) return false;
        if (parsed.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5")) return false;
        if (parsed.Scheme == "http" && !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        uri = parsed;
        return true;
    }

    /// <summary>A JSON request body: null fields are dropped, the encoding is always UTF-8.</summary>
    internal static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json");

    /// <summary>Sends a request and returns once the headers are in; the body is read by the caller.</summary>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            AttachRequestUrl(ex, req.RequestUri);
            throw;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout elapsed rather than caller cancellation: surface as a transport error with the failing host.
            var wrapped = new HttpRequestException(ex.Message, ex.InnerException ?? new TimeoutException(ex.Message, ex));
            AttachRequestUrl(wrapped, req.RequestUri);
            throw wrapped;
        }
    }

    internal static void AttachRequestUrl(HttpRequestException ex, Uri? uri)
    {
        if (uri is not null && !ex.Data.Contains(ProviderErrors.RequestUrlDataKey))
            ex.Data[ProviderErrors.RequestUrlDataKey] = ProviderUrls.SanitizeForDisplay(uri);
    }

    /// <summary>A POST with a body and the bearer key: the one send every provider route uses.</summary>
    internal static async Task<HttpResponseMessage> PostAsync(HttpClient http, string url, HttpContent content, string? apiKey, CancellationToken ct,
        IReadOnlyList<CustomHeader>? headers = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        WithAuth(req, apiKey);
        WithHeaders(req, headers);
        return await SendAsync(http, req, ct);
    }

    /// <summary>POSTs JSON with auth/headers and verifies a success status, disposing the response on failure.</summary>
    internal static async Task<HttpResponseMessage> PostJsonOkAsync(HttpClient http, string url, object payload, string? apiKey, CancellationToken ct,
        IReadOnlyList<CustomHeader>? headers = null)
    {
        var res = await PostAsync(http, url, JsonContent(payload), apiKey, ct, headers);
        try
        {
            await EnsureOk(res, ct);
            return res;
        }
        catch
        {
            res.Dispose();
            throw;
        }
    }

    /// <summary>A GET whose body is read as capped text: the shared catalog fetch (auth, status check included).</summary>
    internal static async Task<string> GetTextAsync(HttpClient http, string url, string? apiKey, CancellationToken ct,
        IReadOnlyList<CustomHeader>? headers = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        WithAuth(req, apiKey);
        WithHeaders(req, headers);
        using var res = await SendAsync(http, req, ct);
        await EnsureOk(res, ct);
        try
        {
            return await ReadTextCappedAsync(res.Content, MaxBody, ct);
        }
        catch (HttpRequestException ex)
        {
            AttachRequestUrl(ex, res.RequestMessage?.RequestUri);
            throw;
        }
    }

    internal static async Task EnsureOk(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = "";
        try
        {
            body = await ReadTextCappedAsync(res.Content, 64_000, ct);
        }
        catch (Exception readEx) when (readEx is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Keep the HTTP status code even when reading the error body stalls or drops mid-transfer.
        }
        // the status rides on the exception, so the UI can map it to a remediation hint without parsing the message text
        var ex = new HttpRequestException($"{(int)res.StatusCode} {res.ReasonPhrase}: {Describe(body)}", null, res.StatusCode);
        AttachRequestUrl(ex, res.RequestMessage?.RequestUri);
        throw ex;
    }

    /// <summary>A body read up to <paramref name="cap"/> bytes; the rest of the stream is dropped.</summary>
    internal static async Task<string> ReadTextCappedAsync(HttpContent content, int cap, CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadUpToAsync(content, cap, strict: false, ct));

    /// <summary>A body read up to <paramref name="cap"/> bytes; unlike text, an over-long one is an error,
    /// because a truncated file (audio, image) is garbage rather than a shorter answer.</summary>
    internal static Task<byte[]> ReadBytesCappedAsync(HttpContent content, int cap, CancellationToken ct) =>
        ReadUpToAsync(content, cap, strict: true, ct);

    internal static async Task<byte[]> ReadUpToAsync(HttpContent content, int cap, bool strict, CancellationToken ct, TimeSpan? bodyDeadline = null)
    {
        var effectiveDeadline = bodyDeadline ?? BodyDeadline;
        await using var stream = await content.ReadAsStreamAsync(ct);
        // a body that stalls or drips past the deadline is cut, not waited out
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(effectiveDeadline);
        using var collected = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        int read;
        var capped = false; // the loop ended on the cap, not on the end of the body
        try
        {
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, 16 * 1024), deadline.Token)) > 0)
            {
                var room = cap - (int)collected.Length;
                if (read <= room)
                {
                    collected.Write(buffer, 0, read);
                    continue;
                }
                if (room > 0) collected.Write(buffer, 0, room);
                if (strict) throw TooBig(cap);
                capped = true;
                break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // not a stop the user asked for: a connection reset mid-read surfaces as a
            // cancellation of the in-flight read (immediately, or only when the deadline fires,
            // depending on the OS); against a declared length that promised more than arrived,
            // either way it is a body cut mid-transfer, never playback
            var declared = content.Headers.ContentLength;
            if (declared is > 0 && collected.Length < declared.Value)
                throw CutShort(collected.Length, declared.Value);
            if (deadline.IsCancellationRequested)
                throw new HttpRequestException(Loc.T("Errors_ProviderBodyTimeout", effectiveDeadline.TotalMinutes));
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        // a body shorter than the length the response headers promised was cut mid-transfer
        if (!capped && content.Headers.ContentLength is > 0 && collected.Length < content.Headers.ContentLength)
            throw CutShort(collected.Length, content.Headers.ContentLength.Value);
        return collected.ToArray();
    }

    internal static HttpRequestException CutShort(long collected, long declared) =>
        new(Loc.T("Errors_ProviderBodyCutShort", collected, declared));

    internal static HttpRequestException TooBig(int cap) =>
        new(Loc.T("Errors_ProviderBodyTooBig", cap));

    /// <summary>Lines read in fixed chunks, so one line past <paramref name="cap"/> is discarded instead of
    /// buffered whole. Yields null for that line: a decoder fed one unbounded line would grow the process.
    /// With <paramref name="idleTimeout"/> set, a read that receives nothing for that long ends the stream
    /// as stalled; the deadline restarts after every chunk read.</summary>
    internal static async IAsyncEnumerable<string?> ReadLines(StreamReader reader, int cap,
        [EnumeratorCancellation] CancellationToken ct, TimeSpan? idleTimeout = null)
    {
        var buffer = ArrayPool<char>.Shared.Rent(8192);
        var pending = new StringBuilder();
        var dropped = false; // the line being collected went past the cap and is thrown away
        CancellationTokenSource? idleCts = idleTimeout is not null ? new CancellationTokenSource() : null;
        CancellationTokenRegistration ctReg = idleCts is not null
            ? ct.Register(static s => ((CancellationTokenSource)s!).Cancel(), idleCts)
            : default;
        try
        {
            while (true)
            {
                if (idleCts is not null && !idleCts.TryReset())
                {
                    ct.ThrowIfCancellationRequested();
                    ctReg.Dispose();
                    idleCts.Dispose();
                    idleCts = new CancellationTokenSource();
                    ctReg = ct.Register(static s => ((CancellationTokenSource)s!).Cancel(), idleCts);
                }
                var read = await ReadChunk(reader, buffer, idleCts, idleTimeout, ct);
                if (read <= 0) break;
                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != '\n') continue;
                    if (dropped)
                    {
                        yield return null;
                    }
                    else if (pending.Length == 0)
                    {
                        var span = buffer.AsSpan(start, i - start).TrimEnd('\r');
                        yield return span.Length > cap ? null : span.IsEmpty ? "" : new string(span);
                    }
                    else
                    {
                        var sliceLen = i - start;
                        if (pending.Length + sliceLen > cap)
                        {
                            var span = buffer.AsSpan(start, sliceLen).TrimEnd('\r');
                            if (span.IsEmpty)
                            {
                                while (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                                yield return pending.Length > cap ? null : pending.ToString();
                            }
                            else if (pending.Length + span.Length > cap)
                            {
                                yield return null;
                            }
                            else
                            {
                                pending.Append(span);
                                yield return pending.ToString();
                            }
                            pending.Clear();
                        }
                        else
                        {
                            pending.Append(buffer, start, sliceLen);
                            while (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                            yield return pending.ToString();
                            pending.Clear();
                        }
                    }
                    dropped = false;
                    start = i + 1;
                }
                if (dropped) continue;
                var rem = read - start;
                if (rem > 0)
                {
                    pending.Append(buffer, start, rem);
                    if (pending.Length > cap) { pending.Clear(); dropped = true; }
                }
            }
            if (dropped) yield return null;
            else if (pending.Length > 0)
            {
                while (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                yield return pending.ToString();
            }
        }
        finally
        {
            ctReg.Dispose();
            idleCts?.Dispose();
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>One chunk read. The idle deadline is re-armed on the shared CTS per read, so it restarts
    /// after every chunk without per-chunk CTS allocations; a deadline hit means the stream stalled.</summary>
    static async Task<int> ReadChunk(StreamReader reader, char[] buffer, CancellationTokenSource? idleCts,
        TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (idleCts is null || idleTimeout is not { } idle)
            return await reader.ReadAsync(buffer.AsMemory(0, 8192), ct);
        idleCts.CancelAfter(idle);
        try
        {
            return await reader.ReadAsync(buffer.AsMemory(0, 8192), idleCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException(Loc.T("Errors_ProviderStreamStalled", idle.TotalSeconds));
        }
        finally
        {
            // Disarm while the caller processes yielded lines so consumer work cannot trip the read idle timer.
            idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>One short, quotable line out of a provider error body, instead of the raw JSON blob.</summary>
    internal static string Describe(string body)
    {
        if (Jsons.TryParse(body) is { ValueKind: JsonValueKind.Object } root)
        {
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return Clip(error.GetString() ?? "");
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.String)
                    return Clip(nested.GetString() ?? "");
            }
            if (root.TryGetProperty("message", out var direct) && direct.ValueKind == JsonValueKind.String)
                return Clip(direct.GetString() ?? "");
        }
        return Clip(body);
    }

    /// <summary>The error for a successful answer without the expected content: the provider's message,
    /// or the beginning of the answer when it has none.</summary>
    internal static HttpRequestException UnexpectedAnswer(string body)
    {
        var ex = new HttpRequestException(Describe(body));
        if (ex.Message == Clip(body)) ex.Data[ProviderErrors.QuotesAnswerDataKey] = true;
        return ex;
    }

    static string Clip(string text)
    {
        var single = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (single.Length == 0) return Loc.T("Errors_ProviderNoDetails");
        if (single.Length <= 160) return single;
        // one back from the cut when it would split a surrogate pair
        var cut = char.IsHighSurrogate(single[159]) ? 159 : 160;
        return single[..cut] + "…";
    }
}
