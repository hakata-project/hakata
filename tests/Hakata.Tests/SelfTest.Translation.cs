using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>The shared mock SSE answer: chunked text/event-stream, one write per chunk, then close.</summary>
    static async Task WriteSse(HttpListenerContext ctx, params string[] chunks)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.SendChunked = true;
        var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
        foreach (var chunk in chunks) await w.WriteAsync(chunk);
        await w.FlushAsync();
        w.Close();
    }

    /// <summary>#0035: alternatives and insights run concurrently without cancelling each other,    /// and Cancel() still stops an extra that is in flight.</summary>
    [Fact]
    public async Task ExtrasDontCancelEachOther()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var coordinator = new TranslationCoordinator(new ExtraStub(), new AppSettings(), new History(dir));
        try
        {
            var alt = coordinator.AlternativesAsync("hello", "hallo", "en", "de");
            var insights = coordinator.InsightsAsync("hello", "hallo", "en", "de");
            await Task.WhenAll(alt, insights);

            var inFlight = coordinator.AlternativesAsync("hello", "hallo", "en", "de");
            coordinator.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await inFlight);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    /// <summary>Content that promises more bytes than it sends, like a connection dropped mid-body.</summary>
    sealed class DeclaredContent : HttpContent
    {
        readonly byte[] payload;
        readonly long declared;
        internal DeclaredContent(byte[] payload, long declared) { this.payload = payload; this.declared = declared; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(payload).AsTask();
        protected override bool TryComputeLength(out long length) { length = declared; return true; }
    }

    [Fact]
    public void Sse()
    {
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}") == "Hi", "sse: delta");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[{\"message\":{\"content\":\"Plain\"}}]}") == "Plain", "sse: non-streaming body");
        Assert.True(SseParser.ParseSseDelta("data: [DONE]") == null, "sse: done marker");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[{\"delta\":{}}]}") == null, "sse: empty delta");
        Assert.True(SseParser.ParseSseDelta(": keepalive") == null, "sse: comment line");
        Assert.True(SseParser.ParseSseDelta("data: {broken") == null, "sse: malformed json");

        var usage = SseParser.ParseSseUsage("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7}}");
        Assert.True(usage is { PromptTokens: 12, CompletionTokens: 7, Estimated: false }, "sse: usage chunk parsed");
        Assert.True(SseParser.ParseSseUsage("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":\"42\",\"completion_tokens\":\"7\"}}")
              is { PromptTokens: 42, CompletionTokens: 7 },
            "sse: string usage counters are parsed, not thrown");
        Assert.True(SseParser.ParseSseUsage("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":42.0,\"completion_tokens\":7.9}}")
              is { PromptTokens: 42, CompletionTokens: 7 },
            "sse: float usage counters count, not dropped");
        Assert.True(SseParser.ParseSseUsage("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":true}}") is null,
            "sse: a non-numeric usage counter is ignored, not fatal");
        Assert.True(SseParser.ParseSseUsage("data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}") is null,
            "sse: a content chunk is not usage");
        Assert.True(SseParser.ParseSseUsage("data: [DONE]") is null, "sse: done marker is not usage");

        // a translation that stops mid-sentence has to be spotted: an exhausted output budget and a
        // dropped connection both end the stream, and only one of them says why
        Assert.True(SseParser.ParseSseFinish("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}") == "stop",
            "sse: finish_reason read");
        Assert.True(SseParser.ParseSseFinish("data: {\"choices\":[{\"delta\":{}}]}") == "", "sse: no finish_reason");
        Assert.True(SseParser.ParseSseFinish("data: [DONE]") == "", "sse: done marker has no finish_reason");
        Assert.True(!SseParser.StreamWasCut(sawDone: true, "stop"), "cut: a clean stop is not a cut");
        Assert.True(SseParser.StreamWasCut(sawDone: true, "length"), "cut: an exhausted budget is a cut");
        Assert.True(SseParser.StreamWasCut(sawDone: false, ""), "cut: a dropped stream is a cut");
        Assert.True(!SseParser.StreamWasCut(sawDone: false, "stop"), "cut: the last chunk may carry the reason");
    }

    /// <summary>Issue #0015: malformed provider JSON degrades instead of throwing InvalidOperationException.</summary>
    [Fact]
    public void MalformedJson()
    {
        using var arrayRoot = JsonDocument.Parse("[1,2]");
        Assert.True(Jsons.Str(arrayRoot.RootElement, "a") == "", "json: Str on a non-object element returns empty");
        Assert.True(Jsons.TryGet("[1,2]", "a") is null, "json: TryGet on an array root returns null");
        Assert.True(Jsons.TryGet("\"just text\"", "a") is null, "json: TryGet on a string root returns null");
        Assert.True(Jsons.Elements("5", "x").Count() == 0, "json: Elements on a scalar root yields none");
        Assert.True(Jsons.Elements("\"s\"", "x").Count() == 0, "json: Elements on a string root yields none");

        Assert.True(SseParser.ParseSseUsage("data: [1, \"usage\"]") is null, "sse: usage line with an array root is null");
        Assert.True(SseParser.ParseSseDelta("data: [1,2,3]") is null, "sse: delta line with an array root is null");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":\"x\"}") is null, "sse: choices as string is null");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[\"x\"]}") is null, "sse: string choice entry is null");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[{\"delta\":5}]}") is null, "sse: a scalar delta is null, not a crash");
        Assert.True(SseParser.ParseSseDelta("data: {\"choices\":[{\"message\":\"x\"}]}") is null, "sse: a scalar message is null, not a crash");
        Assert.True(SseParser.ParseSseFinish("data: [\"finish_reason\"]") == "", "sse: finish line with an array root is empty");
        Assert.True(SseParser.ParseSseFinish("data: {\"choices\":\"x\"}") == "", "sse: finish with choices as string is empty");
        Assert.True(SseParser.ParseSseFinish("data: {\"choices\":[\"x\"]}") == "", "sse: finish with a string choice is empty");

        var broken = CatalogApi.ParseCatalog("{\"data\":[1, null, true, [], {\"id\":\"ok\"}]}");
        Assert.True(broken.Count == 1 && broken[0].Id == "ok", "catalog: non-object entries are skipped");
        Assert.True(CatalogApi.ParseCatalog("{\"data\":[\"m1\", {\"id\":\"m2\"}]}").Count == 2,
            "catalog: bare string ids still parse alongside objects");
        Assert.True(CatalogApi.ParseCatalog("\"just a string\"").Count == 0, "catalog: a string root yields no models");
        Assert.True(CatalogApi.ParseCatalog("5").Count == 0, "catalog: a scalar root yields no models");
    }

    /// <summary>An endpoint that sends one endless SSE line must read as a cut stream, not blow up the memory.</summary>
    [Fact]
    public async Task SseOverflow()
    {
        // the padding sits inside a real delta, so an unbounded reader would yield "x" from this line
        var line = "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}],\"pad\":\"" + new string(' ', 2_000_000) + "\"}";
        var http = new HttpClient(new StubHandler(line + "\n\ndata: [DONE]\n\n"));
        var provider = new OpenAiCompatibleProvider(http, new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub", Model = "mock" }] });
        var got = 0;
        await foreach (var _ in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken)) got++;
        Assert.True(got == 0, $"sse overflow: a giant line ends the stream without deltas ({got})");

        // the same body split into normal chunks still streams: the reader is not simply broken
        var small = new HttpClient(new StubHandler(
            "data: {\"choices\":[{\"delta\":{\"content\":\"ab\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"cd\"}}]}\n\ndata: [DONE]\n\n"));
        var again = new OpenAiCompatibleProvider(small, new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub", Model = "mock" }] });
        var text = "";
        await foreach (var delta in again.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken)) text += delta;
        Assert.True(text == "abcd", $"sse overflow: normal chunks still stream ('{text}')");

        // the other way a stream read must be bounded: not one giant line, but no data at all
        await SseStall();
    }

    sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
    }

    /// <summary>The read-only boilerplate of a fake response stream.</summary>
    abstract class FakeStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A response stream that yields its payload once and then blocks forever: the stalled provider.</summary>
    sealed class StallStream(string payload) : FakeStream
    {
        readonly byte[] bytes = Encoding.UTF8.GetBytes(payload);
        int sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent < bytes.Length)
            {
                var n = Math.Min(buffer.Length, bytes.Length - sent);
                bytes.AsMemory(sent, n).CopyTo(buffer);
                sent += n;
                return n;
            }
            await Task.Delay(TimeSpan.FromMinutes(10), cancellationToken); // then nothing, ever
            return 0;
        }
    }

    /// <summary>A response stream that hands out one line per read, pausing between reads: slow but alive.</summary>
    sealed class DripStream : FakeStream
    {
        readonly byte[][] lines;
        readonly TimeSpan gap;
        int next;
        internal DripStream(TimeSpan gap, params string[] lines)
        {
            this.gap = gap;
            this.lines = lines.Select(Encoding.UTF8.GetBytes).ToArray();
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (next >= lines.Length) return 0;
            await Task.Delay(gap, cancellationToken);
            var line = lines[next++];
            line.AsMemory().CopyTo(buffer);
            return line.Length;
        }
    }

    sealed class StallHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new StallStream("data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\n")) });
    }

    /// <summary>No per-read idle deadline means a provider that sends one SSE line and then goes silent hangs
    /// the run forever (HttpClient.Timeout does not cover the body under ResponseHeadersRead): the read must
    /// end as a visible stall error within a bounded time, while a slow-but-alive stream must not be cut.</summary>
    static async Task SseStall()
    {
        var idle = TimeSpan.FromMilliseconds(300);

        // direct: one line, then silence - ReadLines must end with the stall error, not hang
        string? stallError = null;
        var hung = false;
        var direct = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(new StallStream("data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\n"), Encoding.UTF8);
                await foreach (var _ in ProviderHttp.ReadLines(reader, ProviderHttp.MaxSseLine, default, idle)) { }
            }
            catch (Exception e) { stallError = e.Message; }
        });
        if (await Task.WhenAny(direct, Task.Delay(TimeSpan.FromSeconds(6))) != direct) hung = true; else await direct;
        Assert.True(!hung && stallError?.Contains("stalled") == true,
            $"sse stall: a silent stream ends the read with a stall error within 6s ('{stallError}')");

        // through the provider: the run must fail visibly, not hang - a stall is an error, not a user cancel
        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub", Model = "mock" }] };
        var provider = new OpenAiCompatibleProvider(new HttpClient(new StallHandler()), settings) { StreamIdleTimeout = idle };
        string? runError = null;
        hung = false;
        var run = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, default)) { }
            }
            catch (Exception e) { runError = e.Message; }
        });
        if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(6))) != run) hung = true; else await run;
        Assert.True(!hung && runError?.Contains("stalled") == true,
            $"sse stall: a stalled stream fails the run with a visible error, not a hang ('{runError}')");

        // a slow but alive stream - every gap well inside the idle window, the total far past it - must complete
        using var drip = new StreamReader(new DripStream(TimeSpan.FromMilliseconds(150),
            "data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"c\"}}]}\n\n",
            "data: [DONE]\n\n"), Encoding.UTF8);
        var got = new List<string?>();
        await foreach (var line in ProviderHttp.ReadLines(drip, ProviderHttp.MaxSseLine, default, TimeSpan.FromMilliseconds(400)))
            got.Add(line);
        Assert.True(got.Count == 8 && got.Contains("data: [DONE]"),
            $"sse stall: the deadline restarts per read, a slow stream still completes ({got.Count} lines)");
    }

    /// <summary>Issue #0014: the final chunk can carry usage AND content - neither may swallow the other.</summary>
    [Fact]
    public async Task SseCombinedChunk()
    {
        var http = new HttpClient(new StubHandler(
            "data: {\"choices\":[{\"delta\":{\"content\":\"ab\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"cd\"}}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7}}\n\n" +
            "data: [DONE]\n\n"));
        var provider = new OpenAiCompatibleProvider(http, new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub", Model = "mock" }] });
        var text = "";
        TokenUsage? seen = null;
        await foreach (var delta in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken, u => seen = u))
            text += delta;
        Assert.True(text == "abcd", $"sse edge: usage and content on one line keeps both ('{text}')");
        Assert.True(seen is { PromptTokens: 12, CompletionTokens: 7 }, "sse edge: usage on the shared chunk is counted");
    }

    /// <summary>Issue #0014: [DONE] is terminal - the run must end there, not wait for EOF or read past it.</summary>
    [Fact]
    public async Task SseDoneTerminal()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync();
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true };
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"pre\"}}]}\n\n");
                await w.WriteAsync("data: [DONE]\n\n");
                await Task.Delay(300); // let DONE land before the trailing lines even exist
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"-AFTER\"}}]}\n\n");
                await Task.Delay(TimeSpan.FromMinutes(5)); // no EOF: the run must not wait for it
            }
            catch (Exception) { /* the client leaves at [DONE]; the aborted write is expected */ }
        }, TestContext.Current.CancellationToken);
        try
        {
            var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }] };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            var text = "";
            var stalled = false;
            var sw = Stopwatch.StartNew();
            try
            {
                await foreach (var delta in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken))
                {
                    text += delta;
                    if (sw.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException();
                }
            }
            catch (TimeoutException) { stalled = true; }
            Assert.True(!stalled, $"sse edge: [DONE] ends the run without waiting for EOF ({sw.ElapsedMilliseconds}ms)");
            Assert.True(text == "pre", $"sse edge: nothing after [DONE] is appended ('{text}')");
        }
        finally { listener.Stop(); }
    }

    /// <summary>Issue #0014: a length-limited run whose continuations are exhausted must signal the cut exactly once.</summary>
    [Fact]
    public async Task SseLengthSignal()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var served = 0;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { return; }
                try
                {
                    _ = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                    served++;
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Teil \"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                }
                catch (Exception) { /* client gone after DONE */ }
            }
        }, TestContext.Current.CancellationToken);
        try
        {
            var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }] };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            var cuts = 0;
            var cutValue = false;
            await foreach (var delta in provider.TranslateAsync("hello", "en", "de", new TranslationOptions(),
                QualityTier.Standard, TestContext.Current.CancellationToken, null, c => { cuts++; cutValue = c; }))
                _ = delta;
            Assert.True(cuts == 1 && cutValue, $"sse length: onCut fires exactly once, true (got {cuts}x {cutValue})");
            Assert.True(served == 4, $"sse length: continuations exhausted after {served} requests");

            var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            var coordinator = new TranslationCoordinator(provider, settings, new History(dir));
            var outcome = await coordinator.TranslateAsync("hello", "en", "de", QualityTier.Standard, _ => { });
            Assert.True(outcome.Truncated, "sse length: a length-limited run is flagged Truncated");
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
        finally { listener.Stop(); }
    }

    /// <summary>Every provider reply is read up to a limit: a hostile endpoint costs a request, not the process.</summary>
    [Fact]
    public async Task BoundedResponses()
    {
        var text = await ProviderHttp.ReadTextCappedAsync(new StringContent(new string('x', 5_000_000)), 1_000, TestContext.Current.CancellationToken);
        Assert.True(text.Length == 1_000, $"cap: a text body stops at the limit ({text.Length})");

        // a truncated file is garbage, so an over-long one is refused rather than clipped
        var refused = false;
        try { await ProviderHttp.ReadBytesCappedAsync(new ByteArrayContent(new byte[4096]), 1_024, TestContext.Current.CancellationToken); }
        catch (HttpRequestException) { refused = true; }
        Assert.True(refused, "cap: a byte body past the limit is refused");
        var fits = await ProviderHttp.ReadBytesCappedAsync(new ByteArrayContent(new byte[10]), 1_024, TestContext.Current.CancellationToken);
        Assert.True(fits.Length == 10, "cap: a body inside the limit arrives whole");

        // a body that ends before the length its headers promised is a cut, not a complete answer
        var shortBody = new DeclaredContent(new byte[10], 1_000);
        var cut = false;
        try { await ProviderHttp.ReadTextCappedAsync(shortBody, 4_000, TestContext.Current.CancellationToken); }
        catch (HttpRequestException e) { cut = e.Message.Contains("cut short"); }
        Assert.True(cut, "cap: a body short of its declared length is refused");

        // a file link a provider hands back is followed only when it points at a public host
        foreach (var (url, what) in new[]
        {
            ("http://169.254.169.254/latest/meta-data", "cloud metadata"),
            ("http://127.0.0.1:8080/admin", "loopback"),
            ("http://localhost/x", "localhost"),
            ("http://192.168.1.1/x", "private range"),
            ("http://100.100.1.1/x", "CGNAT range"),
            ("http://[::ffff:127.0.0.1]/x", "IPv4-mapped loopback"),
            ("http://[::1]/x", "IPv6 loopback"),
            ("file:///etc/passwd", "file scheme"),
            // v6 prefixes that embed an IPv4 target must be judged by the embedded address
            ("http://[64:ff9b::7f00:1]/x", "NAT64 spelling of loopback"),
            ("http://[64:ff9b::a9fe:a9fe]/x", "NAT64 spelling of cloud metadata"),
            ("http://[2002:7f00:1::]/x", "6to4 spelling of loopback"),
            ("http://[2001::80ff:fffe]/x", "Teredo spelling of loopback"),
            ("http://[::7f00:1]/x", "IPv4-compatible loopback"),
            ("http://224.0.0.1/x", "multicast"),
            ("http://[ff02::1]/x", "IPv6 multicast"),
            ("http://240.0.0.1/x", "reserved range"),
            ("http://198.18.0.1/x", "benchmarking range"),
        })
            Assert.True(!LinkGuard.IsFetchableLink(url, out _), $"link: {what} refused");
        Assert.True(LinkGuard.IsFetchableLink("http://8.8.8.8/x", out _), "link: a plain public IPv4 is still fetched");
        Assert.True(LinkGuard.IsFetchableLink("http://[2606:4700:4700::1111]/x", out _), "link: a plain public IPv6 is still fetched");
        Assert.True(LinkGuard.IsFetchableLink("https://cdn.example.com/clip.mp3?sig=1", out var publicUri)
              && publicUri.Host == "cdn.example.com", "link: a public https file is fetched");
    }

    /// <summary>H1: a provider failure maps to a status line that names the fix; the raw detail rides the tooltip.</summary>
    [Fact]
    public async Task ProviderErrorStatusMapping()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            _ = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Incorrect API key provided\"}}"));
            ctx.Response.Close();
        });
        var settings = new AppSettings { TargetLang = "de", Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "bad", Model = "mock" }] };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.True(vm.IsError, "errors: the failed run is flagged");
            Assert.True(vm.Status.Contains("rejected the API key"), $"errors: a 401 names the fix ('{vm.Status}')");
            Assert.True(vm.StatusTip.Contains("401") && vm.StatusTip.Contains("Incorrect API key provided"),
                $"errors: the raw provider detail rides the tooltip ('{vm.StatusTip}')");

            // the sound button maps the same failure the same way
            vm.OutputText = "Hallo";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(vm.IsError && vm.Status.Contains("rejected the API key") && vm.StatusTip.Contains("401"),
                $"errors: sound maps 401 the same way ('{vm.Status}' / '{vm.StatusTip}')");

            // a host that never answers is a reachability hint, not a socket message
            var dead = new AppSettings { TargetLang = "de", Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://127.0.0.1:1/", Model = "mock" }] };
            var vm2 = NewTranslateVm(dead, dir, http);
            vm2.InputText = "hello";
            await vm2.TranslateAsync();
            Assert.True(vm2.IsError && vm2.Status.Contains("Could not reach 127.0.0.1"),
                $"errors: an unreachable host says so ('{vm2.Status}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void ViewModelCases()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            TargetLang = "de",
            Options = new TranslationOptions { Complexity = Complexity.Complex, Style = Style.Creative },
        };
        var history = new History(dir);
        using var http = new HttpClient();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history);
        var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
            new OpenAiCompatibleProvider(http, settings), new MicrophoneRecorder(), new FakePlayer());

        vm.InputText = "hello";
        Assert.True(vm.CharCount == "5 characters" && !vm.InputHintVisible, "viewmodel: char count follows the input");
        vm.InputText = "a";
        Assert.True(vm.CharCount == "1 character", "viewmodel: one character stays singular");
        vm.InputText = "";
        Assert.True(vm.CharCount == "0 characters" && vm.InputHintVisible, "viewmodel: empty input shows the hint");

        Assert.True(vm.Chrome.ComplexityIndex == (int)Complexity.Complex && vm.Chrome.StyleIndex == (int)Style.Creative,
            "viewmodel: options initialise from the stored settings");
        vm.Chrome.ComplexityIndex = (int)Complexity.Simple;
        Assert.True(settings.Options.Complexity == Complexity.Simple, "viewmodel: option change is persisted");

        // a plain-HTTP speech/sound endpoint carries the bearer key in the clear: the hint says so
        var svm = new SettingsViewModel(new SettingsService(new AppSettings()));
        svm.SpeechUrl = "http://gateway.internal/v1/audio";
        Assert.True(svm.SpeechUrlHint.Contains("unencrypted"), "settings: a plain-HTTP speech URL warns about the key");
        svm.SoundUrl = "https://gateway.internal/v1/audio";
        Assert.True(!svm.SoundUrlHint.Contains("unencrypted"), "settings: an HTTPS sound URL stays unwarned");

        history.Add(new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" });
        history.Add(new HistoryEntry { From = "auto", To = "fr", Source = "world", Output = "monde", Favorite = true });
        vm.History.Refresh();
        Assert.True(vm.History.Entries.Count == 2 && !vm.History.IsEmpty, "viewmodel: history lists every entry");
        vm.History.ShowFavoritesCommand.Execute(null);
        Assert.True(vm.History.Entries.Count == 1 && vm.History.Entries[0].Favorite && vm.History.IsFavoritesFilter,
            "viewmodel: favorites filter drops the rest");
        vm.History.ShowAllCommand.Execute(null);
        Assert.True(vm.History.Entries.Count == 2 && vm.History.IsAllFilter, "viewmodel: all-entries filter restores the list");

        Assert.True(!vm.ExtrasEnabled, "viewmodel: extras disabled before a translation");
        vm.OutputText = "hallo";
        Assert.True(vm.ExtrasEnabled, "viewmodel: extras enabled once there is output");
        vm.Detected = "Detected (German)";
        vm.InputText = "new text";
        Assert.True(vm.Detected.Length == 0, "viewmodel: editing the source drops the stale detection");
        Assert.True(vm.IsStale && !vm.ExtrasEnabled, "viewmodel: editing the source marks the output stale and disables extras");
        Assert.True(vm.StatusDisplay.Contains("Ctrl+Enter"), "viewmodel: the status line points at retranslation while stale");
        vm.IsStale = false;
        vm.InputText = new string('a', 20001);
        Assert.True(vm.IsLongInput, "viewmodel: long input is flagged");

        var partial = coordinator.Commit("hi", "halb", "en", "de");
        Assert.True(history.Entries[0] == partial && partial.Output == "halb", "viewmodel: cancelled run keeps its partial output");
        try { Directory.Delete(dir, true); } catch (Exception) { }

        // a key travels as a bearer header: an http endpoint sends it in the clear, and the row says so
        var dialog = new SettingsViewModel(new SettingsService(new AppSettings()), http);
        var row = dialog.Providers.Rows[0];
        row.BaseUrl = "http://localhost:11434/v1";
        Assert.True(row.HttpWarn.Length > 0, "settings: an http provider is flagged");
        row.BaseUrl = "https://api.example/v1";
        Assert.True(row.HttpWarn.Length == 0, "settings: an https provider is not flagged");
    }

    /// <summary>The extras read the text on screen, so they go out on the tier that produced it.</summary>
    [Fact]
    public async Task ExtrasFollowTier()
    {
        // A answers its two calls in order: the alternatives, then the insights
        var (listenerA, baseA, bodiesA) = await StartMock(
            "{\"original_description\":\"from A\",\"alternatives\":[{\"text\":\"a\",\"explanation\":\"a\"}]}",
            "{\"insights\":[]}");
        var (listenerB, baseB, bodiesB) = await StartMock(
            "{\"original_description\":\"from B\",\"alternatives\":[{\"text\":\"b\",\"explanation\":\"b\"}]}");
        try
        {
            var settings = new AppSettings
            {
                Providers =
                [
                    new ProviderConfig { Name = "first", BaseUrl = baseA, Model = "model-a" },
                    new ProviderConfig { Name = "second", BaseUrl = baseB, Model = "model-b" },
                ],
                // Basic and Standard on the first provider, Best on the second one
                BestProvider = "second",
                BestModel = "model-b",
                Tier = QualityTier.Best,
            };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);

            var (description, alternatives) = await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(description == "from B" && alternatives.Count == 1 && bodiesA.Count == 0,
                "extras: alternatives follow the Best tier's provider, not Standard's");
            Assert.True(bodiesB.Count == 1 && bodiesB[0].Contains("\"model\":\"model-b\""),
                "extras: the tier's own model is sent");

            settings.Tier = QualityTier.Standard;
            var second = await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(second.Description == "from A" && bodiesA.Count == 1 && bodiesB.Count == 1,
                "extras: switching the tier switches the provider the extras use");
            Assert.True(bodiesA[0].Contains("\"model\":\"model-a\""), "extras: the Standard model is sent after the switch");

            await provider.InsightsAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(bodiesA.Count == 2 && bodiesA[1].Contains("insights") && bodiesA[1].Contains("\"model\":\"model-a\""),
                "extras: word insights follow the same tier");
        }
        finally
        {
            listenerA.Stop();
            listenerB.Stop();
        }
    }

    /// <summary>The alternatives count is a setting: it is clamped to 1..5, defaults to 3, and the
    /// real provider sends it into the prompt of every alternatives request.</summary>
    [Fact]
    public async Task AlternativesCountFlows()
    {
        Assert.True(new TranslationOptions().AlternativesCount == 3, "alternatives count: a fresh options default is 3");
        var clamped = new TranslationOptions();
        clamped.AlternativesCount = 99;
        Assert.True(clamped.AlternativesCount == 5, "alternatives count: 99 clamps to 5");
        clamped.AlternativesCount = 0;
        Assert.True(clamped.AlternativesCount == 1, "alternatives count: 0 clamps to 1");
        Assert.True(Prompts.AlternativesSystem("en", "de", 3).Contains("exactly 3"),
            "alternatives count: the default prompt still says exactly 3");

        var (listener, baseUrl, bodies) = await StartMock(
            "{\"original_description\":\"d1\",\"alternatives\":[]}",
            "{\"original_description\":\"d2\",\"alternatives\":[]}");
        try
        {
            var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }] };
            using var http = new HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);

            settings.Options.AlternativesCount = 5;
            await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(bodies.Count == 1 && bodies[0].Contains("exactly 5") && !bodies[0].Contains("exactly 3"),
                "alternatives count: the setting reaches the request prompt");

            settings.Options.AlternativesCount = 3;
            await provider.AlternativesAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken);
            Assert.True(bodies.Count == 2 && bodies[1].Contains("exactly 3"),
                "alternatives count: back at the default the prompt says exactly 3 again");

            // the field lives in the settings dialog: its Save is the write path that lands the value
            var dialog = new SettingsViewModel(new SettingsService(settings), http) { AlternativesCount = 4 };
            dialog.SaveCommand.Execute(null);
            Assert.True(settings.Options.AlternativesCount == 4,
                "alternatives count: the settings dialog saves the field");
            dialog.AlternativesCount = 9; // the model clamps, so 9 lands as 5
            dialog.SaveCommand.Execute(null);
            Assert.True(settings.Options.AlternativesCount == 5,
                "alternatives count: the dialog's value is clamped on save");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task PricedRun()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n",
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n",
                "data: [DONE]\n\n");
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, history);
        try
        {
            var outcome = await coordinator.TranslateAsync("Hello", "en", "de", QualityTier.Standard, _ => { });
            Assert.True(outcome.Usage is { PromptTokens: 1000, CompletionTokens: 500 }, "priced run: reported usage is kept");
            Assert.True(Math.Abs(outcome.Entry.Cost - 0.0105) < 0.000001, $"priced run: cost is 1000×3 + 500×15 per 1M ({outcome.Entry.Cost})");
            Assert.True(outcome.Entry.CostLabel == "~$0.0105", "priced run: the history row carries its own cost");
            Assert.True(history.Entries[0].PromptTokens == 1000 && history.Entries[0].CompletionTokens == 500,
                "priced run: token counts are stored with the entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>A provider that states its own bill (usage.cost) wins over the token×price math,
    /// streamed and non-streamed alike.</summary>
    [Fact]
    public async Task ReportedCostWins()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                string req;
                using (var sr = new StreamReader(ctx.Request.InputStream)) req = await sr.ReadToEndAsync();
                if (req.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500,\"cost\":0.0042}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    w.Close();
                }
                else
                {
                    ctx.Response.ContentType = "application/json";
                    var body = "{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"de\\\"}\"}}],\"usage\":{" +
                               "\"prompt_tokens\":10,\"completion_tokens\":2,\"cost\":0.0042}}";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                    ctx.Response.Close();
                }
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var coordinator = new TranslationCoordinator(provider, settings, history);
        try
        {
            var outcome = await coordinator.TranslateAsync("Hello", "en", "de", QualityTier.Standard, _ => { });
            Assert.True(Math.Abs(outcome.Entry.Cost - 0.0042) < 1e-9,
                $"reported cost: the streamed usage.cost beats the token math ({outcome.Entry.Cost})");
            Assert.True(outcome.Entry.CostLabel == "~$0.0042", "reported cost: the history row carries the reported money");
            Assert.True(outcome.Usage.PromptTokens == 1000 && outcome.Usage.CompletionTokens == 500,
                "reported cost: the reported counters are kept beside the cost");

            TokenUsage? seen = null;
            await provider.DetectAsync("こんにちは", TestContext.Current.CancellationToken, u => seen = u);
            Assert.True(seen is { ReportedCost: 0.0042 }, $"reported cost: a non-streaming usage.cost rides the usage ({seen})");
            Assert.True(seen is not null && Pricing.Cost(seen, 3, 15) == 0.0042,
                "reported cost: pricing uses the reported amount over the token math");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>#0033: the label renders the stored Cost (authoritative - it includes speech and
    /// reported usage.cost), never a tokens×prices recomputation; the cost shows iff Cost > 0.</summary>
    [Fact]
    public void UsageLabelFallback()
    {
        var old = new HistoryEntry { PromptTokens = 1000, CompletionTokens = 500, Cost = 0.0105 };
        Assert.True(old.UsageLabel == "↑1000 ↓500 tokens · ~$0.0105",
            $"usage label: an old entry shows its frozen cost ('{old.UsageLabel}')");

        // the stored cost wins even when prices are recorded; the prices stay persisted for the record
        var priced = new HistoryEntry { PromptTokens = 1000, CompletionTokens = 500, Cost = 0.5, InputPricePerMTok = 3, OutputPricePerMTok = 15 };
        Assert.True(priced.UsageLabel.EndsWith("~$0.5000"),
            $"usage label: a priced entry shows its frozen cost, not the token math ('{priced.UsageLabel}')");

        var tokens = new HistoryEntry { PromptTokens = 12, CompletionTokens = 7 };
        Assert.True(tokens.UsageLabel == "↑12 ↓7 tokens" && !tokens.UsageLabel.Contains('$'),
            $"usage label: no cost, tokens only ('{tokens.UsageLabel}')");
    }

    /// <summary>Detect, alternatives, insights and transliteration are requests too: they land on the bill.</summary>
    [Fact]
    public async Task ExtraCosts()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        // streams answer the translation; everything else gets a JSON body that carries its own usage
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var ctx = await listener.GetContextAsync();
                string body;
                using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
                if (body.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                    continue;
                }
                var usage = "\"prompt_tokens\":10,\"completion_tokens\":2";
                string content;
                if (body.Contains("Identify the language"))
                    content = "{\\\"iso\\\":\\\"ja\\\",\\\"label\\\":\\\"Japanese\\\",\\\"is_mixed\\\":false}";
                else if (body.Contains("alternative translations"))
                {
                    usage = "\"prompt_tokens\":200,\"completion_tokens\":100";
                    content = "{\\\"original_description\\\":\\\"plain\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"Hi\\\",\\\"explanation\\\":\\\"shorter\\\"}]}";
                }
                else if (body.Contains("carry nuance"))
                {
                    usage = "\"prompt_tokens\":300,\"completion_tokens\":200";
                    content = "{\\\"insights\\\":[{\\\"word\\\":\\\"こんにちは\\\",\\\"kind\\\":\\\"greeting\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"hi\\\",\\\"explanation\\\":\\\"casual\\\"}]}]}";
                }
                else // the romanisation answer
                {
                    usage = "\"prompt_tokens\":50,\"completion_tokens\":30";
                    content = "{\\\"source\\\":\\\"konnichiwa\\\",\\\"translation\\\":\\\"hello\\\"}";
                }
                ctx.Response.ContentType = "application/json";
                var json = "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}],\"usage\":{" + usage + "}}";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
            SourceLang = "auto",
            TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            // provider level: a complete answer reports the provider's own counters, not an estimate
            TokenUsage? seen = null;
            await provider.DetectAsync("こんにちは", TestContext.Current.CancellationToken, u => seen = u);
            Assert.True(seen is { PromptTokens: 10, CompletionTokens: 2, Estimated: false },
                $"extras: a body with usage reports those tokens ({seen})");

            // a body without usage bills an estimate instead
            var (plainListener, plainUrl, _) = await StartMock("de");
            var plain = new OpenAiCompatibleProvider(new HttpClient(),
                new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = plainUrl, Model = "mock" }] });
            TokenUsage? est = null;
            await plain.DetectAsync("Hello", TestContext.Current.CancellationToken, u => est = u);
            Assert.True(est is { Estimated: true, PromptTokens: > 0, CompletionTokens: > 0 },
                $"extras: a body without usage is estimated ({est})");
            plainListener.Stop();

            // VM level: detect + run + all three extras land on the same entry's bill
            var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
            // Use an ambiguous 2-letter non-Latin input so DetectAsync runs (local detector defers) and transliteration still applies.
            vm.InputText = "йц";
            await vm.TranslateAsync();
            var entry = vm.History.Current;
            Assert.True(!vm.IsStale, "stale: a finished run is fresh");
            vm.InputText = "йц!";
            Assert.True(vm.IsStale && !vm.ExtrasEnabled, "stale: adding a letter marks the output stale");
            vm.InputText = "йц";
            Assert.True(!vm.IsStale && vm.ExtrasEnabled && vm.StatusDisplay.Contains("Done"),
                "stale: deleting the letter back to the translated source clears the flag");
            // detect 10/2 (0.00006) rides the entry that also carries the run's 1000/500 (0.0105)
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01056) < 0.000001,
                $"extras: the detect cost rides the new entry ({entry?.Cost})");
            // #0033: the footer re-renders from the entry after every paid action; the fire-and-forget
            // transliteration may land in between, so wait for every tracked request and then poll
            await vm.WhenIdleAsync(); // the transliteration is tracked too, so the entry's bill is settled here
            for (var i = 0; i < 50 && entry is not null && vm.Usage.UsageLabel != entry.UsageLabel; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel,
                $"extras: the footer mirrors the current entry after the run ('{vm.Usage.UsageLabel}')");
            // transliteration is fire-and-forget and may already have landed (the poll above can take
            // a second), so assert against the entry's current cost, not the run-only ~$0.0106 - the
            // exact post-transliteration numbers are pinned by the checks below
            Assert.True(entry is not null && vm.Usage.UsageLabel.Contains(Pricing.CostLabel(entry.Cost)),
                $"extras: the footer carries the entry's cost ('{vm.Usage.UsageLabel}')");

            // the transliteration runs beside the finished run: wait for it before the stepwise extras
            for (var i = 0; i < 60 && !vm.HasTranslitTarget; i++) await Task.Delay(50, TestContext.Current.CancellationToken); // 50/30 = 0.0006
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01116) < 0.000001,
                $"extras: transliteration adds its cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0112"),
                $"extras: the footer follows the entry after transliteration ('{vm.Usage.UsageLabel}')");
            // detect 10/2 rode the run's 1000/500, translit added 50/30 - both at the run's frozen prices
            Assert.True(entry is { PromptTokens: 1060, CompletionTokens: 532, InputPricePerMTok: 3, OutputPricePerMTok: 15, UsageEstimated: false },
                $"extras: detect and transliteration tokens ride the entry, at the run's prices ({entry?.PromptTokens}/{entry?.CompletionTokens})");

            await vm.AlternativesAsync(); // 200/100 = 0.0021
            Assert.True(entry is not null && entry.AlternativesDescription == "plain"
                && entry.Alternatives is [{ Text: "Hi", Explanation: "shorter" }],
                "extras: alternatives are stored on the entry");
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01326) < 0.000001,
                $"extras: alternatives add their cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0133"),
                $"extras: the footer follows the entry after alternatives ('{vm.Usage.UsageLabel}')");
            Assert.True(entry is { PromptTokens: 1260, CompletionTokens: 632 },
                $"extras: alternatives add their tokens ({entry?.PromptTokens}/{entry?.CompletionTokens})");
            await vm.InsightsAsync(); // 300/200 = 0.0039
            Assert.True(entry is not null && entry.Insights is [{ Word: "こんにちは", Kind: "greeting" }]
                && entry.Insights[0].Alternatives is [{ Text: "hi" }],
                "extras: insights are stored on the entry");
            Assert.True(entry is not null && Math.Abs(entry.Cost - 0.01716) < 0.000001,
                $"extras: insights add their cost ({entry?.Cost})");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0172"),
                $"extras: the footer follows the entry after insights ('{vm.Usage.UsageLabel}')");
            Assert.True(entry is { PromptTokens: 1560, CompletionTokens: 832 },
                $"extras: insights add their tokens ({entry?.PromptTokens}/{entry?.CompletionTokens})");
            Assert.True(entry is not null && entry.UsageLabel.EndsWith(entry.CostLabel),
                $"extras: the entry's usage label ends with its own frozen cost ('{entry?.UsageLabel}')");
            Assert.True(vm.History.SpendLabel.Contains("0.0172"),
                $"extras: the spend label carries the total ('{vm.History.SpendLabel}')");

            // the stored extras survive a reload and a restore shows them without a new request
            var reloaded = new History(dir);
            reloaded.Load();
            var persisted = reloaded.Entries.FirstOrDefault(e => e.Id == entry?.Id);
            Assert.True(persisted is { Alternatives.Count: 1, Insights.Count: 1 }
                && persisted.Alternatives[0].Text == "Hi" && persisted.Insights[0].Word == "こんにちは",
                "extras: stored alternatives and insights survive a reload");
            vm.History.SelectedEntry = persisted; // restore fires on selection change
            Assert.True(vm.AlternativesVisible && vm.Alternatives.Count == 1 && vm.AlternativesDescription == "plain",
                $"extras: a restore shows the stored alternatives ('{vm.AlternativesDescription}')");
            Assert.True(vm.InsightsVisible && vm.Insights.Count == 1 && vm.Insights[0].Alternatives[0].Text == "hi",
                "extras: a restore shows the stored insights");

            // closing a panel hides it and drops its extras from the entry and the store
            vm.History.Current = entry; // reference-compared: the reloaded copy must not swallow the switch
            vm.CloseAlternativesCommand.Execute(null);
            Assert.True(!vm.AlternativesVisible && vm.Alternatives.Count == 0
                && entry is { Alternatives.Count: 0, AlternativesDescription: "" },
                "extras: closing the alternatives panel hides it and drops them from the entry");
            vm.CloseInsightsCommand.Execute(null);
            Assert.True(!vm.InsightsVisible && entry is { Insights.Count: 0 },
                "extras: closing the insights panel hides it and drops them from the entry");
            var again = new History(dir);
            again.Load();
            Assert.True(again.Entries.FirstOrDefault(e => e.Id == entry?.Id) is { Alternatives.Count: 0, Insights.Count: 0 },
                "extras: closed panels are not stored either");

            // the setting keeps new extras off the history entirely while still showing them
            settings.SaveExtras = false;
            var vm2 = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
            vm2.InputText = "こんにちは";
            await vm2.TranslateAsync();
            var entry2 = vm2.History.Current;
            await vm2.AlternativesAsync();
            await vm2.InsightsAsync();
            Assert.True(entry2 is { Alternatives.Count: 0, Insights.Count: 0 } && vm2.AlternativesVisible && vm2.InsightsVisible,
                "extras: with keeping off, extras show on screen but stay off the entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>An extras request started for one entry bills that entry even when another entry is
    /// restored while the request is in flight; the restored entry keeps its own bill and its panes.</summary>
    [Fact]
    public async Task ExtrasBillTheCapturedEntry()
    {
        var prefix = LocalPrefix();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (true)
            {
                var ctx = await listener.GetContextAsync();
                string body;
                using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
                if (body.Contains("\"stream\":true"))
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"hallo\"}}]}\n\n");
                    await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n");
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                    continue;
                }
                string usage;
                string content;
                if (body.Contains("alternative translations"))
                {
                    await gate.Task; // hold the request until the test has restored another entry
                    usage = "\"prompt_tokens\":200,\"completion_tokens\":100";
                    content = "{\\\"original_description\\\":\\\"plain\\\",\\\"alternatives\\\":[{\\\"text\\\":\\\"Hi\\\",\\\"explanation\\\":\\\"shorter\\\"}]}";
                }
                else // the romanisation answer, nothing to bill
                {
                    usage = "\"prompt_tokens\":0,\"completion_tokens\":0";
                    content = "{\\\"source\\\":\\\"\\\",\\\"translation\\\":\\\"\\\"}";
                }
                ctx.Response.ContentType = "application/json";
                var json = "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}],\"usage\":{" + usage + "}}";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3,
            OutputPricePerMTok = 15,
            SourceLang = "en",
            TargetLang = "de",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var coordinator = new TranslationCoordinator(provider, settings, history);
        try
        {
            var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, provider, new FakeRecorder(), new FakePlayer());
            vm.InputText = "hello";
            await vm.TranslateAsync();
            await vm.WhenIdleAsync(); // the fire-and-forget transliteration is tracked too
            var entry = vm.History.Current;
            Assert.True(entry is not null && entry.Cost > 0.0105 - 0.000001,
                $"extras entry: the run's own bill ({entry?.Cost})");
            var other = coordinator.Commit("bye", "tschuess", "en", "de");
            vm.History.Refresh();
            var runCost = entry!.Cost;
            var otherCost = other.Cost;

            var request = vm.AlternativesAsync(); // 200/100 = 0.0021 at the run's frozen prices
            await Task.Delay(150, TestContext.Current.CancellationToken); // the request is in flight, blocked on the mock's gate
            vm.History.SelectedEntry = other; // restore another entry mid-flight
            gate.SetResult();
            await request;

            Assert.True(Math.Abs(entry.Cost - (runCost + 0.0021)) < 0.000001,
                $"extras entry: a mid-flight restore still bills the captured entry ({entry.Cost} vs {runCost}+0.0021)");
            Assert.True(Math.Abs(other.Cost - otherCost) < 0.000001,
                $"extras entry: the restored entry keeps its own bill ({other.Cost})");
            Assert.True(entry.Alternatives is [{ Text: "Hi", Explanation: "shorter" }],
                "extras entry: the alternatives are stored on the captured entry");
            Assert.True(vm.Alternatives.Count == 0 && !vm.AlternativesVisible,
                "extras entry: the restored entry's panes are not overwritten");
            Assert.True(vm.Usage.UsageLabel == other.UsageLabel,
                $"extras entry: the footer still mirrors the restored entry ('{vm.Usage.UsageLabel}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task StreamingRoundTrip()
    {
        var prefix = LocalPrefix();
        string? seenBody = null;
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using (var sr = new StreamReader(ctx.Request.InputStream)) seenBody = await sr.ReadToEndAsync();
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
            foreach (var d in new[] { "Hallo", " Welt", "!" })
            {
                await w.WriteAsync($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{d}\"}}}}]}}\n\n");
                await w.FlushAsync();
            }
            await w.WriteAsync("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":7}}\n\n");
            await w.FlushAsync();
            await w.WriteAsync("data: [DONE]\n\n");
            await w.FlushAsync();
            w.Close();
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock-model" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);

        var sb = new StringBuilder();
        TokenUsage? reported = null;
        var sw = Stopwatch.StartNew();
        await foreach (var chunk in provider.TranslateAsync("Hello world.", "en", "de", new TranslationOptions(),
                           QualityTier.Standard, TestContext.Current.CancellationToken, u => reported = u))
        {
            sb.Append(chunk);
            if (sw.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("streaming stalled");
        }
        listener.Stop();

        Assert.True(sb.ToString() == "Hallo Welt!", $"stream: assembled '{sb}'");
        Assert.True(seenBody?.Contains("\"model\":\"mock-model\"") == true, "stream: model sent");
        Assert.True(seenBody?.Contains("German") == true, "stream: prompt sent");
        Assert.True(seenBody?.Contains("Hello world.") == true, "stream: text sent");
        Assert.True(seenBody?.Contains("include_usage") == true, "stream: usage requested");
        Assert.True(reported is { PromptTokens: 12, CompletionTokens: 7 }, "stream: usage reported to the caller");
    }

    /// <summary>A stream that stops mid-sentence has to be asked for the rest, and the second request
    /// has to carry what is already translated, otherwise the model starts over.</summary>
    [Fact]
    public async Task ContinuationRoundTrip()
    {
        var prefix = LocalPrefix();
        var bodies = new List<string>();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        // first answer is cut by the output budget, second one finishes
        var chunks = new[]
        {
            new[] { "Hallo ", "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" },
            new[] { "Welt!", "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" },
        };
        var call = 0;
        _ = Task.Run(async () =>
        {
            while (call < chunks.Length)
            {
                var ctx = await listener.GetContextAsync();
                using (var sr = new StreamReader(ctx.Request.InputStream)) bodies.Add(await sr.ReadToEndAsync());
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                var script = chunks[call++];
                await w.WriteAsync($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{script[0]}\"}}}}]}}\n\n");
                await w.WriteAsync(script[1]);
                await w.WriteAsync("data: [DONE]\n\n");
                await w.FlushAsync();
                w.Close();
            }
        }, TestContext.Current.CancellationToken);

        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock-model" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        await foreach (var chunk in provider.TranslateAsync("Hello world.", "en", "de", new TranslationOptions(),
                           QualityTier.Standard, TestContext.Current.CancellationToken))
        {
            sb.Append(chunk);
            if (sw.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("continuation stalled");
        }
        listener.Stop();

        Assert.True(sb.ToString() == "Hallo Welt!", $"continuation: assembled '{sb}'");
        Assert.True(bodies.Count == 2, $"continuation: one extra request, sent {bodies.Count}");
        Assert.True(bodies.Count > 1 && bodies[1].Contains("TRANSLATION SO FAR") && bodies[1].Contains("Hallo"),
            "continuation: the second request carries the text so far");
    }

    [Fact]
    public async Task StructuredRoundTrip()
    {
        var detectAnswer = "{\"iso\":\"fr\",\"label\":\"French\"}";
        var altAnswer = "{\"original_description\":\"Casual tone.\",\"alternatives\":[{\"text\":\"Salut le monde\",\"explanation\":\"Casual\"},{\"text\":\"Bonjour à tous\",\"explanation\":\"Neutral\"}]}";
        var insightAnswer = "{\"insights\":[{\"word\":\"quick\",\"kind\":\"Speed\",\"alternatives\":[{\"text\":\"rapide\",\"explanation\":\"Neutral\"},{\"text\":\"vif\",\"explanation\":\"Lively\"}]}]}";
        var translitAnswer = "{\"source\":\"konnichiwa sekai\",\"translation\":\"\"}";
        // a bare list instead of the envelope is still read; a body that is no JSON at all is the empty default
        var bareInsightAnswer = "[{\"word\":\"quick\",\"kind\":\"Speed\",\"alternatives\":[{\"text\":\"vif\",\"explanation\":\"Lively\"}]}]";
        var noJsonAnswer = "no json in here";

        var (listener, baseUrl, _) = await StartMock(detectAnswer, altAnswer, insightAnswer, translitAnswer,
            noJsonAnswer, noJsonAnswer, bareInsightAnswer, noJsonAnswer);
        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            Assert.True(await provider.DetectAsync("bonjour", TestContext.Current.CancellationToken) == "fr", "detect: iso parsed");

            var (description, alternatives) = await provider.AlternativesAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(description == "Casual tone." && alternatives.Count == 2, "alternatives: parsed");
            Assert.True(alternatives[1].Text == "Bonjour à tous" && alternatives[1].HasExplanation, "alternatives: fields");

            var insights = await provider.InsightsAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(insights.Count == 1 && insights[0].Word == "quick", "insights: parsed");
            Assert.True(insights[0].Alternatives.Count == 2 && insights[0].Alternatives[1].Text == "vif", "insights: variants");

            var (translitSource, translitTarget) = await provider.TransliterationAsync("こんにちは世界", "Hello world", "ja", "en", TestContext.Current.CancellationToken);
            Assert.True(translitSource == "konnichiwa sekai" && translitTarget.Length == 0,
                "transliteration: fields parsed, empty side stays hidden");
            Assert.True((await provider.TransliterationAsync("hello", "hallo", "en", "de", TestContext.Current.CancellationToken)) == ("", ""),
                "transliteration: latin to latin costs no request");

            var (lostDescription, lostItems) = await provider.AlternativesAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(lostDescription == "" && lostItems.Count == 0, "alternatives: an unparseable answer yields nothing");
            Assert.True((await provider.InsightsAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken)).Count == 0,
                "insights: an unparseable answer yields nothing");
            var bareInsights = await provider.InsightsAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(bareInsights.Count == 1 && bareInsights[0].Word == "quick" && bareInsights[0].Alternatives.Count == 1,
                "insights: a bare array answer is read without an envelope");
            Assert.True((await provider.TransliterationAsync("こんにちは世界", "Hello world", "ja", "en", TestContext.Current.CancellationToken)) == ("", ""),
                "transliteration: an unparseable answer yields nothing");
        }
        finally
        {
            listener.Stop();
        }

        await ErrorBodyIsNotTranslation();
        await AuxCallsAreFenced();
    }

    /// <summary>Issue: a 200 body that is valid JSON without choices (an {"error":{...}} envelope) is an
    /// error surfaced via Describe, never the raw body shown, stored and billed as the translation.</summary>
    static async Task ErrorBodyIsNotTranslation()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"quota exceeded\"}}"));
            ctx.Response.Close();
        }, "error body: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            var threw = false;
            string message = "";
            TokenUsage? billed = null;
            try { await provider.DetectAsync("hello", default, u => billed = u); }
            catch (HttpRequestException e) { threw = true; message = e.Message; }
            Assert.True(threw && message.Contains("quota") && billed is null,
                $"error body: a 200 JSON body without choices fails as an error, never as text ('{message}')");
        }
        finally { listener.Stop(); }
    }

    /// <summary>Issue: detect, alternatives, insights and transliteration fence their user turn with a
    /// per-call nonce, exactly like the translate path's record.</summary>
    static async Task AuxCallsAreFenced()
    {
        var (listener, baseUrl, bodies) = await StartMock(
            "{\"iso\":\"fr\",\"label\":\"French\"}",
            "{\"original_description\":\"d\",\"alternatives\":[]}",
            "{\"insights\":[]}",
            "{\"source\":\"s\",\"translation\":\"t\"}");
        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            await provider.DetectAsync("hello", default);
            await provider.AlternativesAsync("hello", "hallo", "en", "fr", default);
            await provider.InsightsAsync("hello", "hallo", "en", "fr", default);
            await provider.TransliterationAsync("こんにちは", "hello", "ja", "en", default);
            Assert.True(bodies.Count == 4, $"fence: all four aux calls went out ({bodies.Count})");

            var payloads = new[]
            {
                "hello",
                "SOURCE:\nhello\n\nEXISTING TRANSLATION:\nhallo",
                "SOURCE:\nhello\n\nEXISTING TRANSLATION:\nhallo",
                "SOURCE:\nこんにちは\n\nEXISTING TRANSLATION:\nhello",
            };
            for (var i = 0; i < bodies.Count && i < payloads.Length; i++)
            {
                using var doc = JsonDocument.Parse(bodies[i]);
                var turn = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
                var end = turn.IndexOf('>');
                var tag = turn.StartsWith('<') && end > 1 ? turn[1..end] : "";
                Assert.True(tag.Length > 0 && turn.EndsWith($"\n</{tag}>") && turn.Contains($"\n{payloads[i]}\n"),
                    $"fence: aux call {i + 1} wraps its payload in open/close tags ('{turn.Replace("\n", "\\n")}')");
            }
        }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// The eraser empties the source and the translation it produced. A chunk or a romanisation that was
    /// still in flight must not repaint the cleared panes afterwards.
    /// </summary>
    [Fact]
    public async Task ClearDropsResults()
    {
        var prefix = LocalPrefix();


        using var listener = StartMock(prefix, async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
            // a streaming request is a translation, anything else is the romanisation that follows it
            if (body.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
                try
                {
                    await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                    await w.FlushAsync();
                    // the slow route holds the last chunk back until after the clear, and keeps the
                    // first two long enough apart for the coalescer to flush them
                    if (path.StartsWith("/slow/", StringComparison.Ordinal))
                    {
                        await Task.Delay(200);
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                        await w.FlushAsync();
                        await Task.Delay(900);
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"!\"}}]}\n\n");
                    }
                    else
                    {
                        await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                    }
                    await w.WriteAsync("data: [DONE]\n\n");
                    await w.FlushAsync();
                    w.Close();
                }
                catch (Exception) { /* the client hung up: the clear dropped the run */ }
                return;
            }

            // the romanisation answer is held back so the clear lands while it is in flight
            await Task.Delay(600);
            ctx.Response.ContentType = "application/json";
            const string answer = "{\\\"source\\\":\\\"konnichiwa sekai\\\",\\\"translation\\\":\\\"hello world\\\"}";
            var json = "{\"choices\":[{\"message\":{\"content\":\"" + answer + "\"}}]}";
            try { await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json)); }
            catch (Exception) { /* the client hung up */ }
            ctx.Response.Close();
        }, "clear: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            // the baseline: a finished run carries its romanisation on both panes
            vm.InputText = "こんにちは世界";
            await vm.TranslateAsync();
            for (var i = 0; i < 60 && !vm.HasTranslitTarget; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "Hallo Welt" && vm.HasTranslitSource && vm.HasTranslitTarget,
                $"clear: a finished run shows its transliteration ('{vm.TranslitSource}' / '{vm.TranslitTarget}')");

            // the entry keeps it: restoring from history brings the line back instead of paying again
            vm.History.SelectedEntry = vm.History.Current;
            Assert.True(vm.HasTranslitSource && vm.TranslitTarget == "hello world",
                $"translit: a restored entry shows its saved romanisation ('{vm.TranslitTarget}')");
            Assert.True(vm.History.Current?.TranslitTarget == "hello world",
                "translit: the finished entry stores its romanisation");

            vm.ClearInputCommand.Execute(null);
            Assert.True(vm.InputText == "" && vm.OutputText == "" && !vm.HasTranslitSource && !vm.HasTranslitTarget,
                $"clear: the eraser empties the source, the translation and both transliterations ('{vm.OutputText}')");

            // the romanisation of the next run is still in flight when the clear lands
            vm.InputText = "こんにちは世界";
            await vm.TranslateAsync();
            vm.ClearInputCommand.Execute(null);
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "" && !vm.HasTranslitSource && !vm.HasTranslitTarget,
                $"clear: a romanisation in flight does not repaint the cleared panes ('{vm.TranslitTarget}')");

            // the same for a run that is still streaming: its remaining chunks belong to the erased text
            settings.Providers[0].BaseUrl = prefix + "slow";
            vm.InputText = "こんにちは世界";
            var running = vm.TranslateAsync();
            // generous budget: the first chunk must survive server delay + coalescer flush on a loaded machine
            for (var i = 0; i < 300 && vm.OutputText.Length == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "Hallo Welt", $"clear: the run streams into the pane first ('{vm.OutputText}')");
            vm.ClearInputCommand.Execute(null);
            await running;
            await Task.Delay(1200, TestContext.Current.CancellationToken);
            Assert.True(vm.InputText == "" && vm.OutputText == "" && !vm.IsBusy,
                $"clear: a chunk still in flight stays out of the cleared panes ('{vm.OutputText}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Restoring a history entry while a run is still streaming takes the panes away from it: its
    /// remaining chunks, status and romanisation belong to the replaced text, not the restored one.
    /// </summary>
    [Fact]
    public async Task RestoreKeepsInFlightRun()
    {
        var prefix = LocalPrefix();


        // the stream sends one chunk, then holds the rest until the test releases it
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = StartMock(prefix, async ctx =>
        {
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream)) body = await sr.ReadToEndAsync();
            if (!body.Contains("\"stream\":true", StringComparison.Ordinal)) { ctx.Response.Close(); return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            var w = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false));
            try
            {
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n");
                await w.FlushAsync();
                // a gap long enough for the coalescer to flush the first chunk into the pane
                await Task.Delay(200);
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\" Welt\"}}]}\n\n");
                await w.FlushAsync();
                await gate.Task; // the restore lands while the rest of the stream is held back
                await w.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"!\"}}]}\n\n");
                await w.WriteAsync("data: [DONE]\n\n");
                await w.FlushAsync();
                w.Close();
            }
            catch (Exception) { /* the client hung up */ }
        }, "restore: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        var pre = new HistoryEntry { Source = "Guten Tag", Output = "Good day", From = "ja", To = "en" };
        history.Add(pre);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http, history);
        try
        {
            vm.InputText = "こんにちは世界";
            var task = vm.TranslateAsync();
            // generous budget: the first chunk must survive server delay + coalescer flush on a loaded machine
            for (var i = 0; i < 300 && vm.OutputText.Length == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.True(vm.OutputText == "Hallo Welt", $"restore: the run streams its first chunks in ('{vm.OutputText}')");

            vm.History.SelectedEntry = pre; // the restore takes the panes, but must not cancel the run
            Assert.True(vm.OutputText == "Good day", "restore: the panes switch to the restored entry");
            Assert.True(vm.IsBusy, "restore: the in-flight run keeps the busy flag set");
            gate.TrySetResult(); // the late chunks and DONE arrive now, after the panes changed hands
            await task;
            Assert.True(!vm.IsBusy, "restore: the finished run leaves the busy flag clear");
            Assert.True(history.Entries.Any(e => e.Source == "こんにちは世界" && e.Output == "Hallo Welt!"),
                "restore: the finished run lands in the history list");
            await Task.Delay(1200, TestContext.Current.CancellationToken); // give any late chunk or romanisation the chance to misfire
            Assert.True(vm.OutputText == "Good day", $"restore: a late chunk does not repaint the restored panes ('{vm.OutputText}')");
            Assert.True(vm.History.Current == pre, "restore: the panel stays on the restored entry");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Restoring an entry loads its frozen usage (tokens plus the prices of that run) into the footer,
    /// not the prices that are live by now.
    /// </summary>
    [Fact]
    public async Task RestoreLoadsUsageIntoFooter()
    {
        var prefix = LocalPrefix();


        using var listener = StartMock(prefix, async ctx =>
        {
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hallo\"}}]}\n\n",
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":500}}\n\n",
                "data: [DONE]\n\n");
        }, "restore usage: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "mock" }],
            InputPricePerMTok = 3, OutputPricePerMTok = 15,
            SourceLang = "ja", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            vm.InputText = "こんにちは";
            await vm.TranslateAsync();
            var entry = vm.History.Current;
            Assert.True(entry is { PromptTokens: 1000, CompletionTokens: 500, Cost: > 0 },
                $"restore usage: the entry carries the run's usage and cost ({entry?.PromptTokens}/{entry?.CompletionTokens}, {entry?.Cost})");

            settings.InputPricePerMTok = 30; // the live price moves after the run: the restore must not follow it
            vm.History.SelectedEntry = entry;
            Assert.True(vm.History.Current == entry, "restore usage: the restored entry is current");
            Assert.True(entry is not null && vm.Usage.UsageLabel == entry.UsageLabel,
                $"restore usage: the footer shows the entry's frozen usage ('{vm.Usage.UsageLabel}')");
            Assert.True(vm.Usage.UsageLabel.Contains("0.0105"),
                $"restore usage: the footer label carries the frozen cost ('{vm.Usage.UsageLabel}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Fake provider whose request blocks inside the provider until the test releases it:
    /// <see cref="started"/> fires the moment the request begins (before the provider's first await),
    /// so the test can watch the idle counter while the request is in flight.</summary>
    sealed class GatedStub : StubTranslationProvider
    {
        internal volatile TaskCompletionSource? started;
        internal volatile ManualResetEventSlim? gate;

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            started?.TrySetResult(); // the request has begun
            gate?.Wait(); // hold it inside the provider; runs before the first await, so a Track-before-Enter
                          // start leaves the counter un-entered while the request is already in flight
            await Task.CompletedTask;
            yield return "Hallo";
        }

        public override async Task<(string Source, string Translation)> TransliterationAsync(
            string text, string translation, string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            started?.TrySetResult(); // the request has begun
            gate?.Wait(); // hold it inside the provider before the first await, like the translate request above
            await Task.CompletedTask;
            return (text, translation);
        }
    }

    /// <summary>Idle-counter race: a request that blocks inside the provider must leave WhenIdleAsync and
    /// UntilIdleAsync pending for its whole flight - the counter must cover the request's start, and a stale
    /// completed idle from a previous cycle must not be served while a run is in flight - and releasing the
    /// provider must complete them.</summary>
    [Fact]
    public async Task IdleCounterRace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var stub = new GatedStub();
        var coordinator = new TranslationCoordinator(stub, new AppSettings(), new History(dir));
        try
        {
            stub.started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.gate = new ManualResetEventSlim(false);
            var run = Task.Run(() => coordinator.TranslateAsync("hello", "en", "de", QualityTier.Standard, _ => { }));
            await stub.started.Task; // the request is in flight inside the provider now
            var pending = true;
            for (var i = 0; i < 20 && pending; i++)
            {
                if (coordinator.WhenIdleAsync().IsCompleted) pending = false;
                else await Task.Delay(5, TestContext.Current.CancellationToken);
            }
            Assert.True(pending, "idle race: WhenIdleAsync is NOT completed while a request is in flight");
            var until = coordinator.UntilIdleAsync();
            Assert.True(!until.IsCompleted, "idle race: UntilIdleAsync is NOT completed while a request is in flight");
            stub.gate.Set(); // let the fake provider answer
            await WithTimeout(run, "idle race: the released run finishes");
            await WithTimeout(until, "idle race: UntilIdleAsync completes once the run is done");
            Assert.True(coordinator.WhenIdleAsync().IsCompleted, "idle race: WhenIdleAsync completed after the run");

            // the aux calls must be counted from their very start too: they used to start the provider
            // task before Enter, so idle could read as completed while the request was already in flight
            stub.started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.gate = new ManualResetEventSlim(false);
            var aux = Task.Run(() => coordinator.TransliterationAsync("hello", "Hallo", "en", "de"));
            await stub.started.Task; // the aux request is in flight inside the provider now
            Assert.True(!coordinator.WhenIdleAsync().IsCompleted,
                "idle race: WhenIdleAsync is NOT completed while an aux request is in flight");
            stub.gate.Set(); // let the fake provider answer
            await WithTimeout(aux, "idle race: the released aux request finishes");
            Assert.True(coordinator.WhenIdleAsync().IsCompleted, "idle race: WhenIdleAsync completed after the aux request");
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    /// <summary>Idle-counter hammer: 50 sequential gated runs - while each run is in flight the idle task must
    /// never read as completed (no stale completed TCS across cycles while active&gt;0), and after each run it must be.</summary>
    [Fact]
    public async Task IdleHammerAcrossCycles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var stub = new GatedStub();
        var coordinator = new TranslationCoordinator(stub, new AppSettings(), new History(dir));
        try
        {
            const int cycles = 50;
            var inFlightCompleted = 0;
            var doneCompleted = 0;
            for (var c = 0; c < cycles; c++)
            {
                stub.started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stub.gate = new ManualResetEventSlim(false);
                var run = Task.Run(() => coordinator.TranslateAsync("hello", "en", "de", QualityTier.Standard, _ => { }));
                await stub.started.Task; // this run is in flight inside the provider
                for (var i = 0; i < 5; i++)
                {
                    if (coordinator.WhenIdleAsync().IsCompleted) inFlightCompleted++;
                    await Task.Delay(2, TestContext.Current.CancellationToken);
                }
                stub.gate.Set();
                await WithTimeout(run, $"idle hammer: cycle {c} run finishes");
                if (coordinator.WhenIdleAsync().IsCompleted) doneCompleted++;
            }
            Assert.True(inFlightCompleted == 0,
                $"idle hammer: {cycles} in-flight runs never saw a completed idle ({inFlightCompleted} hits)");
            Assert.True(doneCompleted == cycles,
                $"idle hammer: idle completed after each of the {cycles} runs ({doneCompleted}/{cycles})");
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    // the settings profiles tab VM: the row markers (launch default vs running here) and the
    // delete refusals must carry a reason - "set B as default, still running in A, can't remove A"
    // was a silent dead end before the markers were split

    [Fact]
    public async Task TranslateViewModelErrorResetsOnNormalStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            TargetLang = "de",
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
        };
        var history = new History(dir);
        using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "translate boom"));
        var provider = new OpenAiCompatibleProvider(http, settings);
        var vm = new TranslateViewModel(new SettingsService(settings), history,
            new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
        try
        {
            vm.InputText = "hello";
            await vm.TranslateAsync();
            Assert.True(vm.IsError, "error reset: failed translation sets IsError");
            Assert.True(!string.IsNullOrEmpty(vm.StatusDetail), "error reset: failed translation sets StatusDetail");

            // a subsequent non-error status must clear IsError and StatusDetail
            vm.InputText = "";
            await vm.TranslateAsync();
            Assert.True(vm.Status == "Nothing to translate", $"error reset: got status '{vm.Status}'");
            Assert.True(!vm.IsError, "error reset: Nothing to translate clears IsError");
            Assert.True(vm.StatusDetail is null, "error reset: Nothing to translate clears StatusDetail");
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task TranslateViewModelEscapeWhenIdleDoesNotHandleKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider,
                new FakeRecorder(), new FakePlayer());

            var handled = await vm.HandleShortcutAsync(ShortcutKey.Escape, ctrl: false, shift: false);

            Assert.False(handled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InsightsErrorSetsPanelStateAndResetsOnClose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "insights boom"));
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;

            await vm.InsightsAsync();

            Assert.True(vm.InsightsVisible);
            Assert.True(vm.InsightsFailed);
            Assert.False(string.IsNullOrEmpty(vm.InsightsDescription));
            Assert.Equal("Word insights failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.False(vm.IsExtraBusy);
            Assert.False(vm.ShowProgress);

            vm.CloseInsightsCommand.Execute(null);
            Assert.False(vm.InsightsVisible);
            Assert.False(vm.InsightsFailed);
            Assert.Equal("", vm.InsightsDescription);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CanSpeakStaysEnabledWhileSpeakingWhenSourceBecomesStale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;
            Assert.True(vm.ExtrasEnabled);
            Assert.True(vm.CanSpeak);

            vm.Speak.IsSpeaking = true;
            vm.IsStale = true;
            Assert.False(vm.ExtrasEnabled);
            Assert.True(vm.CanSpeak);

            vm.Speak.IsSpeaking = false;
            Assert.False(vm.CanSpeak);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AlternativesFailureSetsStatusDetail()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
            };
            var history = new History(dir);
            using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "alternatives boom"));
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.InputText = "hello";
            vm.OutputText = "bonjour";
            vm.IsStale = false;

            await vm.AlternativesAsync();

            Assert.True(vm.AlternativesFailed);
            Assert.Equal("Alternatives failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.False(string.IsNullOrEmpty(vm.StatusDetail));
            Assert.Equal(vm.StatusDetail, vm.StatusTip);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HasOutputTracksOutputText()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.False(vm.HasOutput);
            vm.OutputText = "bonjour";
            Assert.True(vm.HasOutput);
            Assert.Contains(nameof(TranslateViewModel.HasOutput), changed);

            changed.Clear();
            vm.OutputText = "";
            Assert.False(vm.HasOutput);
            Assert.Contains(nameof(TranslateViewModel.HasOutput), changed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CopyTextPreservesAndRestoresErrorStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings();
            var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(new HttpClient(), settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            vm.Status = "Translation failed";
            vm.IsError = true;
            vm.StatusDetail = "raw 500 error";
            vm.StatusSettingsTab = 0;

            await vm.CopyTextAsync("bonjour");

            Assert.Equal("Copied", vm.Status);
            Assert.False(vm.IsError);
            Assert.Null(vm.StatusDetail);
            Assert.Null(vm.StatusSettingsTab);

            await Task.Delay(2250, TestContext.Current.CancellationToken);

            Assert.Equal("Translation failed", vm.Status);
            Assert.True(vm.IsError);
            Assert.Equal("raw 500 error", vm.StatusDetail);
            Assert.Equal(0, vm.StatusSettingsTab);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class JsonStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task MalformedProviderJsonThrowsHttpRequestException()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
        };

        foreach (var badBody in new[]
                 {
                     "null",
                     "[]",
                     "{\"choices\":null}",
                     "{\"choices\":[null]}",
                     "{\"choices\":[{\"message\":null}]}",
                 })
        {
            using var http = new HttpClient(new JsonStubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(badBody, Encoding.UTF8, "application/json"),
                }));
            var provider = new OpenAiCompatibleProvider(http, settings);
            await Assert.ThrowsAsync<HttpRequestException>(() => provider.DetectAsync("hello", CancellationToken.None));
        }

        // "usage": null on an otherwise valid 200 answer must not throw InvalidOperationException
        using var okHttp = new HttpClient(new JsonStubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"fr\\\"}\"}}],\"usage\":null}",
                    Encoding.UTF8, "application/json"),
            }));
        var okProvider = new OpenAiCompatibleProvider(okHttp, settings);
        TokenUsage? seenUsage = null;
        var iso = await okProvider.DetectAsync("bonjour", CancellationToken.None, u => seenUsage = u);
        Assert.Equal("fr", iso);
        Assert.NotNull(seenUsage);
        Assert.True(seenUsage!.Estimated);
    }

    sealed class SlowSpeechProvider(TaskCompletionSource started, TaskCompletionSource release) : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("");

        public async Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task;
            return ([1, 2, 3], "audio/mpeg", 0);
        }
    }

    [Fact]
    public async Task CancelledSpeakRenderDoesNotPlayAudio()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var settings = new AppSettings { CacheSound = false };
            var history = new History(dir);
            var player = new FakePlayer();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var speech = new SlowSpeechProvider(started, release);
            var coordinator = new TranslationCoordinator(new BlockingStub(), settings, history);
            using var speak = new SpeakViewModel(speech, settings, player, history, () => null, () => "hello",
                _ => { }, _ => { }, (_, _) => { }, coordinator);

            var runTask = speak.ToggleCommand.ExecuteAsync(null);
            await started.Task;
            await speak.ToggleCommand.ExecuteAsync(null); // second press = Stop
            release.TrySetResult(); // provider ignores ct and returns audio anyway
            await runTask;

            Assert.Null(player.LastClip);
            Assert.False(speak.IsSpeaking);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DisposedHistoryDoesNotThrowOnLateSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            var history = new History(dir);
            history.Dispose();
            history.Add(new HistoryEntry { Source = "hi", Output = "hallo" });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GlossaryPromptsAndMatching()
    {
        var options = new TranslationOptions
        {
            Glossary =
            [
                new GlossaryEntry { Source = "API key", Target = "ключ API", Kind = GlossaryRuleKind.TranslateAs, From = "en", To = "ru" },
                new GlossaryEntry { Source = "Hakata", Kind = GlossaryRuleKind.DoNotTranslate, CaseSensitive = true },
                new GlossaryEntry { Source = "disabled", Target = "выключено", Enabled = false },
                new GlossaryEntry { Source = "germanOnly", Target = "nurDeutsch", From = "en", To = "de" },
                new GlossaryEntry { Source = "missingTarget", Target = "", Kind = GlossaryRuleKind.TranslateAs },
            ],
        };

        Assert.True(options.Glossary[0].Matches("en", "ru"));
        Assert.True(options.Glossary[0].Matches("auto", "ru"));
        Assert.False(options.Glossary[0].Matches("fr", "ru"));
        Assert.False(options.Glossary[0].Matches("en", "de"));
        Assert.True(options.Glossary[1].Matches("ja", "en"));
        Assert.False(options.Glossary[2].Matches("en", "ru"));
        Assert.False(options.Glossary[4].Matches("en", "ru"));

        var prompt = Prompts.TranslateSystem("en", "ru", options, QualityTier.Standard);
        Assert.Contains("translate \"API key\" as \"ключ API\" (match case-insensitively)", prompt);
        Assert.Contains("keep \"Hakata\" untranslated (match exact case)", prompt);
        Assert.DoesNotContain("disabled", prompt);
        Assert.DoesNotContain("germanOnly", prompt);
        Assert.DoesNotContain("missingTarget", prompt);

        var autoPrompt = Prompts.TranslateSystem("auto", "ru", options, QualityTier.Standard);
        Assert.Contains("translate \"API key\" as \"ключ API\"", autoPrompt);
        Assert.Contains("keep \"Hakata\" untranslated", autoPrompt);
    }

    [Fact]
    public void PostEditOutputPersistsToHistoryAndClearDoesNotEraseIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);

            vm.History.SelectedEntry = entry;
            Assert.Equal("hallo", vm.OutputText);

            vm.OutputText = "hallo, Welt!";
            vm.CommitOutputEdit();
            Assert.Equal("hallo, Welt!", entry.Output);

            vm.ClearInputCommand.Execute(null);
            Assert.Equal("", vm.OutputText);
            Assert.Equal("hallo, Welt!", entry.Output);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Single(reloaded.Entries);
            Assert.Equal("hallo, Welt!", reloaded.Entries[0].Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyAlternativeReplacesOutputAndPersists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            Assert.False(vm.ApplyAlternative(""));
            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.Equal("Guten Tag", vm.OutputText);
            Assert.Equal("Guten Tag", entry.Output);
            Assert.Equal("Applied alternative", vm.Status);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Equal("Guten Tag", reloaded.Entries[0].Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyInsightVariantSubstitutesSelectionSiblingOrCursor()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "That is a fast way", Output = "Das ist ein schneller Weg", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            var insight = new WordInsight
            {
                Word = "fast",
                Kind = "Speed",
                Alternatives =
                [
                    new Alternative { Text = "schneller" },
                    new Alternative { Text = "rascher" },
                    new Alternative { Text = "flink" },
                ],
            };

            // 1. Replace explicit selection ("schneller" at [12..21])
            var caret1 = vm.ApplyInsightVariant(insight, "rascher", 12, 21);
            Assert.Equal(19, caret1);
            Assert.Equal("Das ist ein rascher Weg", vm.OutputText);
            Assert.Equal("Replaced selection", vm.Status);

            // 2. No selection: replace sibling variant ("rascher" -> "flink")
            var caret2 = vm.ApplyInsightVariant(insight, "flink", 0, 0);
            Assert.Equal(17, caret2);
            Assert.Equal("Das ist ein flink Weg", vm.OutputText);
            Assert.Equal("Replaced variant", vm.Status);

            // 3. Word-boundary guard & no blind append at cursor when no match exists
            vm.OutputText = "information";
            var shortInsight = new WordInsight
            {
                Word = "at",
                Alternatives = [new Alternative { Text = "in" }, new Alternative { Text = "on" }],
            };
            var caret3 = vm.ApplyInsightVariant(shortInsight, "on", 0, 0);
            Assert.Equal(-1, caret3);
            Assert.Equal("information", vm.OutputText);
            Assert.Equal("Select the phrase to replace, then click Apply", vm.Status);

            // 4. Match via WordInsight.Current even when Current is not in Alternatives
            vm.OutputText = "Das ist ein prompter Weg";
            var currentInsight = new WordInsight
            {
                Word = "fast",
                Current = "prompter",
                Alternatives = [new Alternative { Text = "flink" }],
            };
            var caret4 = vm.ApplyInsightVariant(currentInsight, "flink", 0, 0);
            Assert.Equal(17, caret4);
            Assert.Equal("Das ist ein flink Weg", vm.OutputText);
            Assert.Equal("Replaced variant", vm.Status);
            Assert.Equal("Das ist ein flink Weg", entry.Output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RevertOutputRestoresOriginalTranslation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);

            vm.History.SelectedEntry = entry;
            Assert.False(vm.CanRevertOutput);

            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.True(vm.CanRevertOutput);
            Assert.Equal("Guten Tag", vm.OutputText);

            vm.RevertOutputCommand.Execute(null);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("hallo", vm.OutputText);
            Assert.Equal("hallo", entry.Output);
            Assert.Equal("Reverted to original translation", vm.Status);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Equal("hallo", reloaded.Entries[0].Output);
            Assert.Equal("hallo", reloaded.Entries[0].OriginalOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplyInsightVariantAsyncRewritesViaProviderAndPreservesOriginal()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"translation\\\":\\\"Это стремительный способ решить задачу\\\"}\"}}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":8}}"));
            ctx.Response.Close();
        }, "apply insight: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "en", TargetLang = "ru",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry
            {
                Source = "This is a fast way to solve the problem",
                Output = "Это быстрый способ решить задачу",
                OriginalOutput = "Это быстрый способ решить задачу",
                From = "en",
                To = "ru",
            };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);
            vm.History.SelectedEntry = entry;

            var insight = new WordInsight
            {
                Word = "fast",
                Current = "быстрый",
                Alternatives = [new Alternative { Text = "стремительный" }],
            };

            Assert.True(await vm.ApplyInsightVariantAsync(insight, "стремительный"));
            Assert.Equal("Это стремительный способ решить задачу", vm.OutputText);
            Assert.Equal("Это стремительный способ решить задачу", entry.Output);
            Assert.Equal("Это быстрый способ решить задачу", entry.OriginalOutput);
            Assert.True(vm.CanRevertOutput);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistoryLoadsLegacyDbWithoutOriginalOutputColumn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            using (var seed = new History(dir))
            {
                seed.Add(new HistoryEntry { Source = "hi", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" });
            }
            var dbPath = Path.Combine(dir, "history.db");
            var key = HistoryCrypto.LoadKey(dir)!;
            var plain = HistoryCrypto.Decrypt(key, File.ReadAllBytes(dbPath), HistoryCrypto.HistoryAad);
            var tmp = Path.Combine(dir, "legacy.db");
            File.WriteAllBytes(tmp, plain);
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={tmp};Pooling=false"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE \"Entries\" DROP COLUMN \"OriginalOutput\";";
                cmd.ExecuteNonQuery();
            }
            File.WriteAllBytes(dbPath, HistoryCrypto.Encrypt(key, File.ReadAllBytes(tmp), HistoryCrypto.HistoryAad));
            File.Delete(tmp);

            using var loaded = new History(dir);
            loaded.Load();
            Assert.Null(loaded.RecoveryNotice);
            Assert.Single(loaded.Entries);
            Assert.Equal("hallo", loaded.Entries[0].Output);
            Assert.Equal("", loaded.Entries[0].OriginalOutput);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TextDiffComputesWordAndCjkDiffs()
    {
        Assert.Empty(TextDiff.Compute("", ""));

        var same = TextDiff.Compute("Hello world", "Hello world");
        Assert.Single(same);
        Assert.Equal(DiffKind.Unchanged, same[0].Kind);
        Assert.False(TextDiff.HasChanges(same));

        var wordDiff = TextDiff.Compute("The quick brown fox", "The fast brown dog");
        Assert.True(TextDiff.HasChanges(wordDiff));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Removed && s.Text.Contains("quick"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Added && s.Text.Contains("fast"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Removed && s.Text.Contains("fox"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Added && s.Text.Contains("dog"));
        Assert.Contains(wordDiff, s => s.Kind == DiffKind.Unchanged && s.Text.Contains("brown"));

        var cjkDiff = TextDiff.Compute("東京駅に行く", "新宿駅に行く");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Removed && s.Text == "東京");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Added && s.Text == "新宿");
        Assert.Contains(cjkDiff, s => s.Kind == DiffKind.Unchanged && s.Text == "駅に行く");
    }

    [Fact]
    public async Task BackTranslateAsyncFetchesBilledResultAndHandlesErrorsAndClose()
    {
        var prefix = LocalPrefix();
        var fail = false;
        using var listener = StartMock(prefix, async ctx =>
        {
            if (fail)
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"boom\"}}"));
                ctx.Response.Close();
                return;
            }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"back_translation\\\":\\\"Hello, world!\\\"}\"}}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":6}}"));
            ctx.Response.Close();
        }, "back-translate: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "en", TargetLang = "de",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "Hello world", Output = "Hallo Welt", OriginalOutput = "Hallo Welt", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);
            vm.History.SelectedEntry = entry;

            await vm.BackTranslateAsync();
            Assert.True(vm.BackTranslationVisible);
            Assert.False(vm.BackTranslationFailed);
            Assert.Equal("Hello, world!", vm.BackTranslationText);
            Assert.Equal("Back-translation ready", vm.Status);
            Assert.Equal(12, entry.PromptTokens);
            Assert.Equal(6, entry.CompletionTokens);

            // Applying an alternative clears the outdated back-translation
            Assert.True(vm.ApplyAlternative("Servus Welt"));
            Assert.False(vm.BackTranslationVisible);
            Assert.Equal("", vm.BackTranslationText);

            // Error path sets BackTranslationFailed and IsError
            fail = true;
            await vm.BackTranslateAsync();
            Assert.True(vm.BackTranslationVisible);
            Assert.True(vm.BackTranslationFailed);
            Assert.True(vm.IsError);
            Assert.Equal("Back-translation failed", vm.Status);

            vm.CloseBackTranslationCommand.Execute(null);
            Assert.False(vm.BackTranslationVisible);
            Assert.False(vm.BackTranslationFailed);
            Assert.Equal("", vm.BackTranslationText);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VersionDiffTracksOriginalVsEditedOutput()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var entry = new HistoryEntry { Source = "hello", Output = "hallo", OriginalOutput = "hallo", From = "en", To = "de" };
            history.Add(entry);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(new AppSettings(), dir, http, history);
            vm.History.SelectedEntry = entry;

            Assert.False(vm.CanRevertOutput);
            Assert.False(vm.ToggleVersionDiffCommand.CanExecute(null));
            Assert.False(vm.VersionDiffVisible);

            Assert.True(vm.ApplyAlternative("Guten Tag"));
            Assert.True(vm.CanRevertOutput);
            Assert.True(vm.ToggleVersionDiffCommand.CanExecute(null));
            Assert.Equal("hallo", vm.OriginalOutputText);

            vm.ToggleVersionDiffCommand.Execute(null);
            Assert.True(vm.VersionDiffVisible);

            vm.RevertOutputCommand.Execute(null);
            Assert.False(vm.CanRevertOutput);
            Assert.False(vm.VersionDiffVisible);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AutoDetectedSourceLanguageIsSavedOnHistoryEntryAndRestored()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            ctx.Response.ContentType = "application/json";
            if (body.Contains("Identify the language"))
            {
                await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                    "{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"ja\\\",\\\"label\\\":\\\"Japanese\\\",\\\"is_mixed\\\":false}\"}}]}"));
                ctx.Response.Close();
                return;
            }
            await WriteSse(ctx,
                "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n",
                "data: [DONE]\n\n");
        }, "auto-detect history: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SourceLang = "auto", TargetLang = "en",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var history = new History(dir);
            var other = new HistoryEntry { Source = "Hallo", Output = "Hello", OriginalOutput = "Hello", From = "de", To = "en" };
            history.Add(other);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);

            vm.InputText = "こんにちは";
            await vm.TranslateAsync();

            var created = vm.History.Current;
            Assert.NotNull(created);
            Assert.Equal("ja", created!.From);
            Assert.Equal("en", created.To);
            Assert.Equal("auto", settings.SourceLang);

            // Switch to another history entry, then back to the auto-detected one
            vm.History.SelectedEntry = other;
            Assert.Equal("de", vm.SourceSelected?.Iso);
            Assert.Equal("German", vm.SourceText);

            vm.History.SelectedEntry = created;
            Assert.Equal("ja", vm.SourceSelected?.Iso);
            Assert.Equal("Japanese", vm.SourceText);
            Assert.Equal("en", vm.TargetSelected?.Iso);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClearInput_ResetsHistoryCurrentAndRejectsLateTransliteration()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
                SourceLang = "en",
                TargetLang = "ja",
                Transliteration = true,
                TransliterationOnSource = true,
            };
            var history = new History(dir);
            var translitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var translitRelease = new TaskCompletionSource<(string Source, string Target)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new DelayedExtraProvider(translitStarted, translitRelease);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            vm.InputText = "Hello";
            await vm.TranslateAsync();
            await translitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.NotNull(vm.History.Current);
            vm.OutputText = "Edited";
            Assert.True(vm.CanRevertOutput);

            vm.ClearInputCommand.Execute(null);
            Assert.Null(vm.History.Current);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("", vm.OriginalOutputText);
            Assert.Equal("", vm.OutputText);

            translitRelease.SetResult(("haro", "konnichiwa"));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Equal("", vm.TranslitSource);
            Assert.Equal("", vm.TranslitTarget);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AlternativesCancelViaEscapeAndNullEntryVariantGuardAndHistoryDeleteRevertState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
                SourceLang = "en",
                TargetLang = "de",
            };
            var history = new History(dir);
            var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new DelayedExtraProvider(null, null, applyStarted, applyRelease);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

            // 1. AlternativesAsync cancelled by Escape while IsExtraBusy hides the panel and clears description.
            vm.InputText = "Hello";
            await vm.TranslateAsync();
            var altTask = vm.AlternativesAsync();
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.True(vm.IsExtraBusy);
            Assert.True(vm.AlternativesVisible);
            var escHandled = await vm.HandleShortcutAsync(ShortcutKey.Escape, ctrl: false, shift: false);
            Assert.True(escHandled);
            await altTask;
            Assert.False(vm.AlternativesVisible);
            Assert.Equal("", vm.AlternativesDescription);

            // 2. ApplyInsightVariantAsync started with History.Current == null does not overwrite a newly selected entry.
            var savedEntry = vm.History.Current!;
            vm.ClearInputCommand.Execute(null);
            vm.InputText = "Hello";
            vm.OutputText = "Hallo";
            Assert.Null(vm.History.Current);
            var applyTask = vm.ApplyInsightVariantAsync(new WordInsight { Word = "Hallo", Current = "Hallo" }, "Hi");
            await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            vm.History.SelectedEntry = savedEntry;
            var expectedSavedOutput = savedEntry.Output;
            applyRelease.SetResult("Hi");
            var applied = await applyTask;
            Assert.False(applied);
            Assert.Equal(expectedSavedOutput, savedEntry.Output);
            Assert.Equal(expectedSavedOutput, vm.OutputText);

            // 3. Deleting the current history entry clears Revert / Version Diff state.
            vm.OutputText = "Modified";
            Assert.True(vm.CanRevertOutput);
            vm.History.DeleteSelectedCommand.Execute(null);
            vm.History.DeleteSelectedCommand.Execute(null);
            Assert.Null(vm.History.Current);
            Assert.False(vm.CanRevertOutput);
            Assert.Equal("", vm.OriginalOutputText);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PresetsReloadDoesNotMarkStaleWhenContextUnchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var preset = new TranslationPreset { Id = "p1", Name = "Legal", Context = "contract" };
            var settings = new AppSettings();
            settings.Options.Presets.Add(preset);
            settings.Options.Preset = preset.Id;

            var history = new History(dir);
            using var http = new HttpClient();
            using var vm = NewTranslateVm(settings, dir, http, history);

            vm.InputText = "hello";
            vm.OutputText = "hallo";
            vm.IsStale = false;

            // Simulates closing Settings without editing the active preset's context
            vm.Presets.Reload();
            Assert.False(vm.IsStale);

            // Editing the active preset's context in Settings and reloading marks the output stale
            preset.Context = "medical";
            vm.Presets.Reload();
            Assert.True(vm.IsStale);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class DelayedExtraProvider(
        TaskCompletionSource? translitStarted = null,
        TaskCompletionSource<(string Source, string Target)>? translitRelease = null,
        TaskCompletionSource? applyStarted = null,
        TaskCompletionSource<string>? applyRelease = null) : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "こんにちは";
            onCut?.Invoke(false);
        }

        public override async Task<(string Source, string Translation)> TransliterationAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            translitStarted?.TrySetResult();
            if (translitRelease is not null)
                return await translitRelease.Task.WaitAsync(ct);
            return ("", "");
        }

        public override async Task<(string Description, List<Alternative> Items)> AlternativesAsync(string text, string existing,
            string from, string to, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ("", []);
        }

        public override async Task<string> ApplyInsightAsync(string source, string existingTranslation, string word,
            string currentVariant, string chosenVariant, string from, string to, CancellationToken ct,
            Action<TokenUsage>? onUsage = null)
        {
            applyStarted?.TrySetResult();
            if (applyRelease is not null)
                return await applyRelease.Task.WaitAsync(ct);
            return chosenVariant;
        }
    }
}
