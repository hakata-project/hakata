using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.Infrastructure;

/// <summary>
/// Logs what goes to the provider and what comes back, only at <see cref="LogLevel.Max"/>: a numbered line in
/// hakata.log, and the bodies under the same number in requests.log. The answer reaches the caller unchanged and
/// without delay: it is copied while it is being read and written once it is closed.
/// </summary>
internal sealed class RequestLogHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    /// <summary>A bigger body is logged by its size only.</summary>
    const int MaxBodyBytes = 256 * 1024;

    /// <summary>A streamed answer wraps every few letters in JSON, so its text is much smaller than its bytes.</summary>
    const int MaxEventStreamBytes = ProviderHttp.MaxBody;

    static int lastNumber;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Log.HideKey(request.Headers.Authorization?.Parameter);
        if (Log.Level < LogLevel.Max)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // only a POST talks to a model; a model list is megabytes of no interest
        var requestBody = request is { Method.Method: "POST", Content: { } content }
            ? await ReadRequestAsync(content, cancellationToken).ConfigureAwait(false)
            : null;
        var exchange = new Exchange(request, requestBody);
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exchange.EndWithoutAnswer(ex);
            throw;
        }

        exchange.SetAnswer(response);
        if (requestBody is null)
            exchange.End();
        else
            response.Content = new LoggedContent(response.Content, exchange);
        return response;
    }

    static async Task<string> ReadRequestAsync(HttpContent content, CancellationToken ct)
    {
        if (content is MultipartContent form) // a recording with its model name
        {
            var parts = new List<string>();
            foreach (var part in form)
                parts.Add($"{part.Headers.ContentDisposition?.Name}: {await ReadRequestAsync(part, ct).ConfigureAwait(false)}");
            return string.Join(Environment.NewLine, parts);
        }
        var size = content.Headers.ContentLength;
        if (IsAudio(content.Headers)) return AudioNote(size);
        if (size is null or > MaxBodyBytes) return SizeNote(size);
        return await content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    static bool IsAudio(HttpContentHeaders headers) =>
        headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;

    static string AudioNote(long? bytes) => $"[audio, {bytes} bytes]";
    static string SizeNote(long? bytes) => $"[{bytes} bytes, too big for the log]";

    /// <summary>One request and its answer, collected while the caller reads it.</summary>
    sealed class Exchange(HttpRequestMessage request, string? requestBody)
    {
        static readonly JsonSerializerOptions Readable = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // non-Latin letters as they are
        };

        static readonly Regex LongBase64 = new(
            @"(data:[^"",;\s]*;base64,)?(?<![A-Za-z0-9+/])(?<audio>[A-Za-z0-9+/]{1000,}={0,2})");

        readonly string? logDir = Log.Dir;
        readonly string title = $"#{Interlocked.Increment(ref lastNumber)} {request.Method} {request.RequestUri?.Authority}{request.RequestUri?.AbsolutePath}";
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly MemoryStream copy = new();
        HttpStatusCode status;
        string? reason;
        string? mediaType;
        string? providerRequestId;
        bool isAudio;
        long bytesRead;
        long? firstByteMs;
        bool reachedEnd;
        Exception? failure;
        int ended;

        internal void SetAnswer(HttpResponseMessage response)
        {
            status = response.StatusCode;
            reason = response.ReasonPhrase;
            mediaType = response.Content.Headers.ContentType?.MediaType;
            isAudio = IsAudio(response.Content.Headers);
            providerRequestId = HeaderOf(response, "x-request-id") ?? HeaderOf(response, "request-id");
        }

        static string? HeaderOf(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

        bool IsEventStream => string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

        internal void Add(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
            {
                reachedEnd = true;
                return;
            }
            firstByteMs ??= clock.ElapsedMilliseconds;
            bytesRead += bytes.Length;
            var room = (IsEventStream ? MaxEventStreamBytes : MaxBodyBytes) - (int)copy.Length;
            copy.Write(bytes[..Math.Min(bytes.Length, room)]);
        }

        internal void Fail(Exception ex) => failure = ex;

        internal void EndWithoutAnswer(Exception ex)
        {
            var elapsed = clock.Elapsed;
            var cause = ex is not OperationCanceledException ? Log.Causes(ex)
                // the client's timer starts a moment before this clock
                : elapsed > AppServices.RequestTimeout - TimeSpan.FromSeconds(1) ? "timeout"
                : "cancelled or timed out"; // a request may have a shorter time limit of its own
            var result = $"no answer after {(long)elapsed.TotalMilliseconds} ms: {cause}";
            Write(() =>
            {
                Log.Debug($"{title} {result}");
                if (requestBody is not null)
                    Log.Request(logDir, title, FormatBody(requestBody), result);
            });
        }

        /// <summary>The answer is closed, read to the end or not.</summary>
        internal void End()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            var totalMs = clock.ElapsedMilliseconds;
            Write(() => WriteAnswer(totalMs));
        }

        // scrubbing a long text takes a while, and the caller may be the UI thread
        static void Write(Action write) => _ = Task.Run(write);

        void WriteAnswer(long totalMs)
        {
            if (requestBody is null)
            {
                Log.Debug($"{title} {(int)status}, {totalMs} ms");
                return;
            }

            var raw = Encoding.UTF8.GetString(copy.GetBuffer(), 0, (int)copy.Length);
            var (body, details, sawEnd) = IsEventStream ? ReadEvents(raw) : (FormatAnswer(raw), "", reachedEnd);
            var cut = sawEnd || reachedEnd ? ""
                : failure is null ? "not read to the end"
                : failure is OperationCanceledException ? "not read to the end: cancelled or timed out"
                : $"not read to the end: {Log.Causes(failure)}";

            Log.Debug($"{title} {(int)status}, {totalMs} ms{(cut.Length > 0 ? ", " + cut : "")}");
            var summary = $"{(int)status} {reason}, {mediaType}, first byte {firstByteMs} ms, total {totalMs} ms, {bytesRead} bytes";
            if (providerRequestId is not null) summary += $", request id {providerRequestId}";
            string[] sections = [title, FormatBody(requestBody), summary, details, body, cut];
            Log.Request(logDir, [.. sections.Where(s => s.Length > 0)]);
        }

        string FormatAnswer(string raw) =>
            isAudio || raw.Contains('\0') ? AudioNote(bytesRead)
            : bytesRead > MaxBodyBytes ? SizeNote(bytesRead)
            : FormatBody(raw);

        /// <summary>The text put together from a streamed answer; the raw lines when there is none.</summary>
        static (string Text, string Details, bool SawEnd) ReadEvents(string raw)
        {
            var text = new StringBuilder();
            var finish = "";
            var error = "";
            var sawEnd = false;
            TokenUsage? usage = null;
            foreach (var line in raw.Split('\n'))
            {
                SseParser.SseLineResult parsed;
                try { parsed = SseParser.ParseLine(line); }
                catch (InvalidOperationException) { return (FormatBody(raw), "a line holds half of an emoji, so the answer is shown as it came", false); }
                text.Append(parsed.Delta);
                if (parsed.FinishReason is { Length: > 0 }) finish = parsed.FinishReason;
                if (parsed.Error is { Length: > 0 }) error = parsed.Error;
                usage = parsed.Usage ?? usage;
                sawEnd |= parsed.IsDone;
            }
            var details = "finish reason: " + (finish.Length > 0 ? finish : sawEnd ? "none" : "none, the answer was cut");
            if (usage is not null) details += $", tokens: {usage.PromptTokens} in, {usage.CompletionTokens} out";
            if (error.Length > 0) details += $", error: {error}";
            return (FormatBody(text.Length > 0 ? text.ToString() : raw), details, sawEnd);
        }

        /// <summary>Indented JSON with readable letters and without audio; any other text stays as it is.</summary>
        static string FormatBody(string body)
        {
            try
            {
                body = JsonNode.Parse(body)?.ToJsonString(Readable) ?? body;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // not JSON, or JSON with half of an emoji, which cannot be written again
            }
            body = LongBase64.Replace(body, m => AudioNote(m.Groups["audio"].Length * 3L / 4));
            return body.Length <= MaxBodyBytes ? body : SizeNote(Encoding.UTF8.GetByteCount(body));
        }
    }

    /// <summary>The answer's own content with its headers, including the length a cut answer is told by.</summary>
    sealed class LoggedContent : HttpContent
    {
        readonly HttpContent inner;
        readonly Exchange exchange;

        internal LoggedContent(HttpContent inner, Exchange exchange)
        {
            this.inner = inner;
            this.exchange = exchange;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new LoggedStream(await inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), exchange);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var source = await CreateContentReadStreamAsync().ConfigureAwait(false);
            await source.CopyToAsync(stream).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = inner.Headers.ContentLength ?? 0;
            return inner.Headers.ContentLength is not null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                exchange.End();
            }
            base.Dispose(disposing);
        }
    }

    sealed class LoggedStream(Stream inner, Exchange exchange) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                var read = inner.Read(buffer, offset, count);
                exchange.Add(buffer.AsSpan(offset, read));
                return read;
            }
            catch (Exception ex)
            {
                exchange.Fail(ex);
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                exchange.Add(buffer.Span[..read]);
                return read;
            }
            catch (Exception ex)
            {
                exchange.Fail(ex);
                throw;
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                exchange.End();
            }
            base.Dispose(disposing);
        }
    }
}
