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
        var translitAnswer = "{\"romanised\":\"konnichiwa sekai\"}";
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

            var translitSource = await provider.TransliterationAsync("こんにちは世界", "ja", TestContext.Current.CancellationToken);
            var translitTarget = await provider.TransliterationAsync("Hello world", "en", TestContext.Current.CancellationToken);
            Assert.True(translitSource == "konnichiwa sekai" && translitTarget.Length == 0,
                "transliteration: fields parsed, empty side stays hidden");
            Assert.True(await provider.TransliterationAsync("hello", "en", TestContext.Current.CancellationToken) == ""
                && await provider.TransliterationAsync("hallo", "de", TestContext.Current.CancellationToken) == "",
                "transliteration: latin to latin costs no request");

            var (lostDescription, lostItems) = await provider.AlternativesAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(lostDescription == "" && lostItems.Count == 0, "alternatives: an unparseable answer yields nothing");
            Assert.True((await provider.InsightsAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken)).Count == 0,
                "insights: an unparseable answer yields nothing");
            var bareInsights = await provider.InsightsAsync("hello world", "hello world", "en", "fr", TestContext.Current.CancellationToken);
            Assert.True(bareInsights.Count == 1 && bareInsights[0].Word == "quick" && bareInsights[0].Alternatives.Count == 1,
                "insights: a bare array answer is read without an envelope");
            Assert.True(await provider.TransliterationAsync("こんにちは世界", "ja", TestContext.Current.CancellationToken) == "",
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
            "{\"romanised\":\"s\"}");
        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = baseUrl, Model = "mock" }] };
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        try
        {
            await provider.DetectAsync("hello", default);
            await provider.AlternativesAsync("hello", "hallo", "en", "fr", default);
            await provider.InsightsAsync("hello", "hallo", "en", "fr", default);
            await provider.TransliterationAsync("こんにちは", "ja", default);
            Assert.True(bodies.Count == 4, $"fence: all four aux calls went out ({bodies.Count})");

            var payloads = new[]
            {
                "hello",
                "SOURCE:\nhello\n\nEXISTING TRANSLATION:\nhallo",
                "SOURCE:\nhello\n\nEXISTING TRANSLATION:\nhallo",
                "こんにちは",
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

        public override async Task<string> TransliterationAsync(
            string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            started?.TrySetResult(); // the request has begun
            gate?.Wait(); // hold it inside the provider before the first await, like the translate request above
            await Task.CompletedTask;
            return text;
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
            var aux = Task.Run(() => coordinator.TransliterationAsync("こんにちは", "Привет", "ja", "ru"));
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

    sealed class JsonStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static string? RequestedFormat(HttpRequestMessage request)
    {
        using var body = JsonDocument.Parse(request.Content!.ReadAsStream());
        return body.RootElement.TryGetProperty("response_format", out var format) ? format.GetProperty("type").GetString() : null;
    }

    static OpenAiCompatibleProvider ProviderWith(HttpClient http) => new(http, new AppSettings
    {
        Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }],
    });

    [Theory]
    [InlineData("json_schema", HttpStatusCode.BadRequest, new[] { "json_schema" })]
    [InlineData("json_object", HttpStatusCode.BadRequest, new[] { "json_schema", "json_object" })]
    [InlineData(null, HttpStatusCode.UnprocessableEntity, new[] { "json_schema", "json_object", null })]
    public async Task JsonFormatFallsBackToTheOneTheEndpointAccepts(string? accepted, HttpStatusCode refusal, string?[] expected)
    {
        var requested = new List<string?>();
        using var http = new HttpClient(new JsonStubHandler(request =>
        {
            requested.Add(RequestedFormat(request));
            if (requested[^1] != accepted) return new HttpResponseMessage(refusal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"fr\\\"}\"}}]}", Encoding.UTF8, "application/json"),
            };
        }));
        var provider = ProviderWith(http);

        Assert.Equal("fr", await provider.DetectAsync("bonjour", CancellationToken.None));
        Assert.Equal(expected, requested);

        requested.Clear();
        await provider.DetectAsync("bonjour", CancellationToken.None);
        Assert.Equal([accepted], requested); // refused formats are not tried again
    }

    [Fact]
    public async Task JsonFormatFallsBackWhenTheAnswerIsBlank()
    {
        // LM Studio answers 200 with an empty content for a reasoning model asked with a schema
        var requested = new List<string?>();
        using var http = new HttpClient(new JsonStubHandler(request =>
        {
            requested.Add(RequestedFormat(request));
            if (requested[^1] == "json_object") return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var content = requested[^1] is null ? "{\\\"iso\\\":\\\"fr\\\"}" : "";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"" + content + "\"}}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}",
                    Encoding.UTF8, "application/json"),
            };
        }));
        var provider = ProviderWith(http);
        TokenUsage? billed = null;

        Assert.Equal("fr", await provider.DetectAsync("bonjour", CancellationToken.None, u => billed = u));
        Assert.Equal(["json_schema", "json_object", null], requested);
        Assert.Equal((20, 10), (billed!.PromptTokens, billed.CompletionTokens)); // the blank answer is billed too

        requested.Clear();
        await provider.DetectAsync("bonjour", CancellationToken.None);
        Assert.Equal([null], requested);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 3)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task JsonFormatFallbackKeepsTheErrorOfTheEndpoint(HttpStatusCode status, int requests)
    {
        var sent = 0;
        using var http = new HttpClient(new JsonStubHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage(status);
        }));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ProviderWith(http).DetectAsync("bonjour", CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(requests, sent);
    }

    [Fact]
    public async Task JsonSchemasNameTheFieldsThatAreRead()
    {
        // each answer has a value for every field of its schema, and nothing else
        var schemas = new List<JsonElement>();
        using var http = new HttpClient(new JsonStubHandler(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStream());
            var schema = body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").Clone();
            schemas.Add(schema);
            var answer = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = SampleFor(schema, "x") } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }));
        var provider = ProviderWith(http);
        var ct = CancellationToken.None;

        Assert.Equal("iso", await provider.DetectAsync("bonjour", ct));
        var (description, alternatives) = await provider.AlternativesAsync("hello", "hallo", "en", "de", ct);
        Assert.Equal("original_description", description);
        Assert.Equal(("text", "explanation"), (alternatives[0].Text, alternatives[0].Explanation));
        var insight = Assert.Single(await provider.InsightsAsync("hello", "hallo", "en", "de", ct));
        Assert.Equal(("word", "current", "kind", "note"), (insight.Word, insight.Current, insight.Kind, insight.Note));
        Assert.Equal("text", Assert.Single(insight.Alternatives).Text);
        Assert.Equal("translation", await provider.ApplyInsightAsync("hello", "hallo", "hello", "hallo", "hi", "en", "de", ct));
        Assert.Equal("back_translation", await provider.BackTranslateAsync("hello", "hallo", "en", "de", ct));
        Assert.Equal("romanised", await provider.TransliterationAsync("こんにちは", "ja", ct));
        Assert.Equal("romanised", await provider.TransliterationAsync("привет", "ru", ct));

        Assert.Equal(7, schemas.Count);
        Assert.All(schemas, AssertStrict);
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("auto", true)]
    public async Task BackTranslationSendsSourceOnlyToIdentifyAnUnknownLanguage(string from, bool sendsSource)
    {
        var body = "";
        using var http = new HttpClient(new JsonStubHandler(request =>
        {
            body = new StreamReader(request.Content!.ReadAsStream()).ReadToEnd();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"{\\\"back_translation\\\":\\\"ok\\\"}\"}}]}",
                    Encoding.UTF8, "application/json"),
            };
        }));

        Assert.Equal("ok", await ProviderWith(http).BackTranslateAsync(
            "keep-the-old-files", "loesche-die-alten-dateien", from, "de", CancellationToken.None));
        Assert.Contains("EXISTING TRANSLATION:", body);
        Assert.Contains("loesche-die-alten-dateien", body);
        Assert.Equal(sendsSource, body.Contains("keep-the-old-files", StringComparison.Ordinal));
        Assert.Equal(sendsSource, body.Contains("SOURCE", StringComparison.Ordinal));
    }

    /// <summary>An answer that fits the schema; every string holds the name of its own field.</summary>
    static string SampleFor(JsonElement schema, string name) => schema.GetProperty("type").GetString() switch
    {
        "object" => "{" + string.Join(",", schema.GetProperty("properties").EnumerateObject()
            .Select(p => $"\"{p.Name}\":{SampleFor(p.Value, p.Name)}")) + "}",
        "array" => "[" + SampleFor(schema.GetProperty("items"), name) + "]",
        "boolean" => "false",
        _ => $"\"{name}\"",
    };

    /// <summary>OpenAI refuses a strict schema with an optional or an extra property.</summary>
    static void AssertStrict(JsonElement schema)
    {
        if (schema.TryGetProperty("items", out var items)) AssertStrict(items);
        if (!schema.TryGetProperty("properties", out var properties)) return;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(properties.EnumerateObject().Select(p => p.Name), schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()!));
        foreach (var property in properties.EnumerateObject()) AssertStrict(property.Value);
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

    [Fact]
    public void LanguageRouteRuleDefaultsAvoidAbkhazianAndRejectDuplicates()
    {
        var settings = new AppSettings
        {
            SourceLang = "auto",
            TargetLang = "en",
            Providers = [new ProviderConfig { Name = "A", BaseUrl = "https://a.example/v1", Model = "m1" }],
        };
        using var client = new HttpClient();
        using var vm = new SettingsViewModel(new SettingsService(settings), client);
        vm.AddLanguageRouteRuleCommand.Execute(null);
        Assert.Single(vm.LanguageRouteRules);
        Assert.NotEqual("ab", vm.LanguageRouteRules[0].Source?.Iso);
        Assert.NotEqual("ab", vm.LanguageRouteRules[0].Target?.Iso);

        vm.AddLanguageRouteRuleCommand.Execute(null);
        vm.LanguageRouteRules[1].Source = vm.LanguageRouteRules[0].Source;
        vm.SaveCommand.Execute(null);
        Assert.True(vm.IsError);
        Assert.Equal(3, vm.SettingsTab);
    }
}
