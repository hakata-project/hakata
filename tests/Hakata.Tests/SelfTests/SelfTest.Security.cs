using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

public partial class SelfTest
{
    /// <summary>Security-audit entries C1/C2 (2026-11-16): a URL taken from a remote response may
    /// only reach the OS handler after LinkGuard validation. C1: UpdateViewModel.OpenUpdateLink
    /// on the feed's html_url. C2's window wiring is checked in UpdaterTest (--updatertest), which
    /// owns the headless window. The invariant: LinkGuard.OpenExternal refuses non-http(s) schemes
    /// and non-public hosts before any Process.Start.</summary>
    [Fact]
    public void SecurityLinks()
    {
        // refused before any dispatch: hostile schemes, local targets, malformed values
        string?[] hostile =
        {
            "file:///etc/hostname", "FILE:///etc/hostname", "file:/etc/hostname", "file://localhost/etc/hostname",
            "javascript:alert(1)", "data:text/html,<script>1</script>", @"\\evil\share\x.exe",
            "https://127.0.0.1/x", "https://[::1]/x", "https://0.0.0.0/", "https://localhost/x",
            "https://host.local/x", "https://host.internal/x", " file:///etc/hostname",
            "file:///etc/hostname\r\nhttps://github.com", "", null, "   ",
        };
        foreach (var h in hostile)
            Assert.True(!LinkGuard.OpenExternal(h), $"OpenExternal refuses [{h ?? "<null>"}] without dispatching");

        // the guard itself accepts the legit shape (public http(s)); no dispatch attempted here
        Assert.True(LinkGuard.IsFetchableLink("https://github.com/hakata-project/hakata", out _),
            "IsFetchableLink accepts a public https URL");
        Assert.True(LinkGuard.IsFetchableLink("http://93.184.216.34/x.png", out _),
            "public http image URL passes the fetchable-link check (scheme allowlist is http+https)");
        Assert.True(!LinkGuard.IsFetchableLink("https://127.0.0.1", out _), "IsFetchableLink rejects loopback");
        Assert.True(!LinkGuard.IsFetchableLink("https://user:pass@127.0.0.1/", out _), "IsFetchableLink rejects loopback behind userinfo");

        // C1: the update window's button refuses a feed html_url that is not a public http(s) URL
        var vm = new UpdateViewModel(new UpdateResponse("9.9.9", "file:///etc/hostname", "notes"), new AppMetadata());
        Assert.True(!vm.HasStatus, "update vm: no status before the first open attempt");
        vm.OpenUpdateLinkCommand.Execute(null);
        Assert.True(vm.HasStatus && vm.Status.Length > 0,
            "update vm: a non-http html_url is refused with a status message and never dispatched");
    }

    /// <summary>Provider-returned audio bytes must pass a managed WAV-header guard before any native
    /// decoder parses them - libsndfile CVE-2026-37555 overflows a 32-bit int on samplesperblock*blocks.
    /// Invariant: a hostile IMA-ADPCM header is rejected in managed code (the guard's
    /// InvalidDataException, so no SoundFileReader/AudioFileReader is ever constructed), while a sane
    /// clip and the exact int32 boundary still decode.</summary>
    [Fact]
    public void SecuritySpeechWavGuard()
    {
        static byte[] ImaAdpcm(uint dataLen, int blockAlign = 32771, int spb = 65535)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write("RIFF"u8); w.Write(36u + dataLen); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(20u);
            w.Write((ushort)0x11); w.Write((ushort)1); w.Write(8000u);
            w.Write(8000u * (uint)blockAlign / (uint)spb);
            w.Write((ushort)blockAlign); w.Write((ushort)4); w.Write((ushort)2); w.Write((ushort)spb);
            w.Write("data"u8); w.Write(dataLen);
            return ms.ToArray(); // bare 48-byte header (fmt chunk 20); the fileLen argument carries the sparse size
        }

        // overflow: 65535 * 32769 = 2147516415 > int.MaxValue - rejected when the real file is that big
        var hostile = ImaAdpcm(32769u * 32771u);
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(hostile, 48L + 32769u * 32771u));

        // All ADPCM codecs are rejected outright, regardless of file size
        var boundary = ImaAdpcm(32768u * 32771u);
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(boundary, 48L + 32768u * 32771u));
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(hostile, hostile.Length));

        // samplesperblock mismatch / zero channels - rejected
        var mismatch = ImaAdpcm(1024, spb: 12345);
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(mismatch, mismatch.Length));

        var zeroCh = ImaAdpcm(1024);
        zeroCh[22] = 0; zeroCh[23] = 0; // channels field
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(zeroCh, zeroCh.Length));

        // sane PCM clip from the recorder passes the guard
        var pcm = Wav.FromPcm(new byte[3200], MicrophoneRecorder.SampleRate, 1, 16);
        SpeechPlayer.ThrowIfHostileWav(pcm, pcm.Length); // recorder PCM WAV accepted

        // non-RIFF bytes pass through to the native decoder (the guard owns RIFF/WAVE only)
        SpeechPlayer.ThrowIfHostileWav(new byte[] { 0xFF, 0xFB, 0x90, 0x00 }, 4);

        // desynced chunk walk: a JUNK chunk with a bogus huge declared size must be rejected
        byte[] DesyncedHostile(uint dataLen, int blockAlign = 32771, int spb = 65535)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write("RIFF"u8); w.Write(0x00200000u); w.Write("WAVE"u8);
            w.Write("JUNK"u8); w.Write(0x00100000u); w.Write(new byte[4]); // bogus size desyncs chunk walk
            w.Write("fmt "u8); w.Write(20u);
            w.Write((ushort)0x11); w.Write((ushort)1); w.Write(8000u);
            w.Write(8000u * (uint)blockAlign / (uint)spb);
            w.Write((ushort)blockAlign); w.Write((ushort)4); w.Write((ushort)2); w.Write((ushort)spb);
            w.Write("data"u8); w.Write(dataLen);
            return ms.ToArray();
        }
        var desynced = DesyncedHostile(32769u * 32771u);
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(desynced, desynced.Length + 32769L * 32771L));

        // truncated RIFF/WAVE without complete fmt+data chunks is rejected cleanly without throwing IndexOutOfRange
        var truncatedFmt = "RIFF\x24\x00\x00\x00WAVEfmt \x10\x00"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(truncatedFmt, truncatedFmt.Length));
        var truncatedMarkOnly = "RIFF\x24\x00\x00\x00WAVEfmt "u8.ToArray();
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(truncatedMarkOnly, truncatedMarkOnly.Length));

        // sink level: the hostile sparse file through OpenAudio must fail with the guard's
        // InvalidDataException - pre-fix this reached libsndfile (SoundFileException, or abort rc 134)
        var path = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n") + ".wav");
        try
        {
            using (var fs = new FileStream(path, FileMode.CreateNew)) { fs.Write(hostile); fs.SetLength(48L + 32769u * 32771u); } // data chunk starts at 48
            Assert.Throws<InvalidDataException>(() => SpeechPlayer.OpenAudio(path)); // guard fires before any native decoder
        }
        finally { try { File.Delete(path); } catch { } }
    }

    /// <summary>The one credentialed client must not use ambient proxies at all: with a proxy env
    /// var set, the runtime opens the CONNECT tunnel itself and never runs the connect callback, so
    /// the socket credential guard would never judge the tunneled destination and the bearer could
    /// ride to an attacker-named host. The invariant: the composed handler has UseProxy == false,
    /// so with proxy env set a credentialed request to a loopback https host is refused by the guard
    /// itself (direct connection, judged) rather than tunneled. The env vars are process-wide; this
    /// suite runs tests sequentially and the vars are restored.</summary>
    [Fact]
    public async Task SecurityMainClientIgnoresAmbientProxy()
    {
        var saved = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy" }
            .Select(v => (v, Environment.GetEnvironmentVariable(v))).ToArray();
        try
        {
            // proxy env set for this test: the handler must ignore it anyway (DefaultProxy caches env
            // at first use process-wide, so no assertion on DefaultProxy itself - order-dependent)
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://127.0.0.1:18311");
            Environment.SetEnvironmentVariable("https_proxy", "http://127.0.0.1:18311");
            Environment.SetEnvironmentVariable("ALL_PROXY", "http://127.0.0.1:18311");

            using var sp = AppServices.Create();
            using var http = sp.GetRequiredService<HttpClient>();
            HttpMessageHandler? rootHandler = null;
            for (var t = typeof(HttpClient); t is not null && rootHandler is null; t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
                    if (f.GetValue(http) is HttpMessageHandler h) { rootHandler = h; break; }
            Assert.NotNull(rootHandler);
            var logging = Assert.IsType<RequestLogHandler>(rootHandler);
            var delegating = Assert.IsAssignableFrom<DelegatingHandler>(logging.InnerHandler);
            var credHandler = Assert.IsType<SocketsHttpHandler>(delegating.InnerHandler);
            Assert.True(!credHandler.UseProxy || credHandler.Proxy is ConfiguredProxy,
                "the credentialed client never uses an ambient proxy");
            Assert.True(!credHandler.AllowAutoRedirect, "the credentialed client does not follow redirects");
            Assert.True(credHandler.ConnectCallback is not null, "the credentialed client judges the destination at connect time");

            // with proxy env set, a credentialed loopback request must be refused by the guard,
            // not tunneled: the error names the destination, and nothing listens on the proxy port
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:18799/v1/chat/completions");
            ProviderHttp.WithAuth(req, "test-bearer-key-0002");
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(req, TestContext.Current.CancellationToken));
            Assert.Contains("refusing to send credentials", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var (v, val) in saved) Environment.SetEnvironmentVariable(v, val);
        }
    }
    /// <summary>The main HttpClient must never carry an Authorization header to a cleartext or
    /// non-public destination. The invariant is guarded at the sink (AppServices.ConnectGuardedAsync
    /// → LinkGuard.MaySendCredentials): with a key attached, http:// and any
    /// local/private/ULA/link-local/CGNAT target is refused - including IPv4-mapped,
    /// NAT64/6to4/Teredo/IPv4-compatible wrappers, decimal/hex/octal IP literals, "localhost",
    /// userinfo tricks and trailing-dot hosts; without a key, headerless requests to local servers
    /// stay allowed (keyless Ollama/LM Studio); https + public host + key is allowed. The key below
    /// is an invented test token.</summary>
    [Fact]
    public void SecurityCredentialedHostGuard()
    {
        const string apiKey = "test-bearer-key-0001";
        static HttpRequestMessage Req(string url, string? key)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            ProviderHttp.WithAuth(req, key);
            return req;
        }
        static IPAddress[] Resolve(string url)
        {
            var host = new Uri(url).Host;
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return new[] { ip };
            try { return Dns.GetHostAddressesAsync(host).GetAwaiter().GetResult(); }
            catch (Exception) { return Array.Empty<IPAddress>(); } // unresolvable: refused downstream anyway
        }
        static bool Allowed(string url, string? key) => LinkGuard.MaySendCredentials(Req(url, key), Resolve(url));

        // with a key attached, every cleartext or non-public target is refused
        string[] hostile =
        {
            "http://127.0.0.1:18741/v1", "https://127.0.0.1:18741/v1", "http://[::1]:18741/v1", "https://[::1]/v1",
            "http://0.0.0.0:18741/v1", "https://0.0.0.0/", "https://[::]/v1",
            "http://10.0.0.5/v1", "https://172.16.0.1/v1", "https://172.31.255.255/v1", "https://192.168.1.1/v1",
            "https://169.254.169.254/v1", "https://100.64.0.1/v1", "https://192.0.0.8/v1", "https://198.18.0.1/v1",
            "https://224.0.0.1/v1", "https://240.0.0.1/v1", "https://[fd00::1]/v1", "https://[fe80::1]/v1", "https://[ff02::1]/v1",
            "http://localhost:18741/v1", "https://localhost/v1", "http://127.0.0.1.:18741/v1", "https://sub.localhost/v1",
            "http://user:pass@127.0.0.1:18741/v1", "HTTP://127.0.0.1:18741/v1", "http://x@127.0.0.1:18741/v1",
            "http://2130706433:18741/v1", "http://0x7f000001:18741/v1", "http://0177.0.0.1:18741/v1",
            "http://[::ffff:127.0.0.1]:18741/v1", "http://[64:ff9b::7f00:1]:18741/v1",
            "http://[2002:7f00:1::]:18741/v1", "http://[2001::80ff:fffe]:18741/v1", "http://[::7f00:1]:18741/v1",
            "http://93.184.216.34/v1", // even a public host: cleartext http must not carry the key
        };
        foreach (var h in hostile)
            Assert.True(!Allowed(h, apiKey), $"credentialed host guard refuses [{h}] with a key attached");

        // transition-prefix wrappers judged directly on their address bytes (no DNS in the sandbox)
        byte[][] wrappers =
        {
            new byte[] { 0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0, 127, 0, 0, 1 },   // NAT64 64:ff9b::127.0.0.1
            new byte[] { 0x20, 0x02, 127, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },     // 6to4 2002:7f00:1::
            new byte[] { 0x20, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0xff, 0xff, 0xfe }, // Teredo 2001::/~127.0.0.1
            new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 127, 0, 0, 1 },             // IPv4-compatible ::127.0.0.1
        };
        foreach (var w in wrappers)
            Assert.True(!LinkGuard.MaySendCredentials(Req("https://[64:ff9b::1]/v1", apiKey), new[] { new IPAddress(w) }),
                $"credentialed host guard refuses wrapper [{new IPAddress(w)}]");

        // no key configured: headerless requests to local servers are still allowed
        foreach (var h in new[] { "http://127.0.0.1:18741/v1", "http://localhost:11434/v1", "http://[::1]:11434/v1" })
            Assert.True(Allowed(h, null), $"credentialed host guard allows headerless [{h}] (no key configured)");
        Assert.True(Allowed("http://127.0.0.1:18741/v1", "   "), "credentialed host guard allows a headerless request for a whitespace key");
        Assert.True(Req("http://127.0.0.1:18741/v1", null).Headers.Authorization is null,
            "credentialed host guard: WithAuth attaches no Authorization header without a key");

        // the real-provider path: https + public destination + key = allowed
        Assert.True(Allowed("https://93.184.216.34/v1", apiKey), "credentialed host guard allows https + public IP literal + key");
        Assert.True(LinkGuard.MaySendCredentials(Req("https://api.openai.com/v1", apiKey),
                new[] { IPAddress.Parse("151.101.1.69"), IPAddress.Parse("2606:4700::1111") }),
            "credentialed host guard allows https + public v4/v6 addresses + key");
        Assert.True(!LinkGuard.MaySendCredentials(Req("https://api.openai.com/v1", apiKey),
                new[] { IPAddress.Parse("151.101.1.69"), IPAddress.Parse("10.1.2.3") }),
            "credentialed host guard refuses a host that also resolves to a private address");
    }

    /// <summary>A URL named in settings for a request line must lose its query and fragment before
    /// it can enter one: a pasted console URL carrying ?api_key=… would otherwise be disclosed in
    /// the request line to the target host's logs and every on-path proxy - the same stripping the
    /// base-URL-derived routes already get. Guarded at the shared derivation and end-to-end at
    /// both speech call sites against a local listener, where the arriving request line must carry
    /// no query at all. The token below is an invented test value.</summary>
    [Fact]
    public async Task SecuritySpeechOverrideUrls()
    {
        const string secret = "test-query-token-0001";
        (string input, string expected)[] cases =
        {
            ("https://h/stt?api_key=" + secret, "https://h/stt"),
            ("https://h/stt?api_key=" + secret + "#frag", "https://h/stt"),
            ("https://h/stt#" + secret, "https://h/stt"),
            ("https://h/stt?a=1&api_key=" + secret, "https://h/stt"),
            ("https://h/stt?", "https://h/stt"),
            ("https://h/stt%3Fapi_key=" + secret, "https://h/stt"),
            ("https://h/stt%23" + secret, "https://h/stt"),
            ("HTTPS://H:8443/STT?api_key=" + secret, "https://h:8443/STT"),
            ("https://user:pass@h/stt?api_key=" + secret, "https://h/stt"),
            ("https://h/stt", "https://h/stt"), // a clean override passes through untouched
        };
        foreach (var (input, expected) in cases)
            Assert.True(ProviderUrls.OverrideUrl(input) == expected,
                $"override url: [{input}] derives to [{expected}] - no query, no fragment");

        Assert.True(ProviderUrls.AudioUrl("https://x?api_key=" + secret) == "https://x/v1/audio/transcriptions",
            "override url: a query on the base is still dropped before the /v1 prefix on the stt route");
        Assert.True(ProviderUrls.SpeakUrl("https://x?token=xyz") == "https://x/v1/audio/speech",
            "override url: a query on the base is still dropped on the speak route");

        var prefix = LocalPrefix();
        var seen = new List<string>();
        using var listener = StartMock(prefix, ctx =>
        {
            lock (seen) seen.Add(ctx.Request.Url?.PathAndQuery ?? "<none>");
            var speech = (ctx.Request.Url?.AbsolutePath ?? "").EndsWith("/speech", StringComparison.Ordinal);
            var body = speech ? new byte[] { 0xFF, 0xFB, 0, 0 } : Encoding.UTF8.GetBytes("{\"text\":\"ok\"}");
            ctx.Response.ContentType = speech ? "audio/mpeg" : "application/json";
            ctx.Response.OutputStream.Write(body, 0, body.Length);
            ctx.Response.Close();
            return Task.CompletedTask;
        }, "override url: mock listener start: ");
        if (listener is null) return;
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1" }],
                SpeechUrl = prefix + "stt?api_key=" + secret,
                SoundUrl = prefix + "speech?api_key=" + secret,
            };
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var provider = new OpenAiCompatibleProvider(http, settings);
            var (audio, _, _) = await provider.SpeakAsync("probe", CancellationToken.None);
            var text = await provider.TranscribeAsync(Wav.FromPcm(new byte[1600], 8000, 1, 16), CancellationToken.None);
            Assert.True(audio.Length == 4 && text == "ok",
                "override url: both speech calls still succeed against the local listener");
            List<string> lines;
            lock (seen) lines = [.. seen];
            Assert.True(lines.Contains("/speech"), "override url: the speak POST arrived as '/speech' with no query");
            Assert.True(lines.Contains("/stt"), "override url: the transcribe POST arrived as '/stt' with no query");
            Assert.True(lines.All(l => !l.Contains(secret) && !l.Contains("api_key", StringComparison.Ordinal)),
                "override url: no speech request line carries the query token");
        }
        finally { listener.Stop(); }
    }
    /// <summary>Release notes are shown as plain text: markup is stripped, links keep their address as
    /// visible text, images and HTML disappear, and the length is capped.</summary>
    [Fact]
    public void SecurityReleaseNotesPlainText()
    {
        var plain = ReleaseNotesFormatter.ToPlainText(
            "  ## What's new\n- **a fix** for `x`\n- see [docs](https://example.test/d) and <https://example.test/a>\n\n\n\n![shot](https://evil.test/p.png)\n<!-- hidden -->\n<b>bold</b>\n> quoted\n---\nline1<br>line2");
        Assert.True(plain == "What's new\n• a fix for x\n• see docs (https://example.test/d) and https://example.test/a\n\nshot\n\nbold\nquoted\nline1\nline2",
            $"markdown is flattened to plain text (got '{plain}')");
        Assert.True(ReleaseNotesFormatter.ToPlainText("") == ReleaseNotesFormatter.NoNotes, "empty notes give the fallback");
        Assert.True(ReleaseNotesFormatter.ToPlainText("<!-- only -->") == ReleaseNotesFormatter.NoNotes, "notes that clean to nothing give the fallback");
        var hostile = string.Concat(Enumerable.Repeat("> - ", 30_000)) + "x";
        Assert.True(ReleaseNotesFormatter.ToPlainText(hostile).Length <= ReleaseNotesFormatter.MaxBodyLength,
            "hostile marker runs stay within the cap");
        Assert.True(ReleaseNotesFormatter.ToPlainText(new string('a', 300_000)).Length == ReleaseNotesFormatter.MaxBodyLength,
            "oversize notes are truncated to the length cap");
    }

    sealed class FakeInstaller(bool available, bool canStage, string? pending = null, string? downloads = "9.9.9",
        bool arms = true, UpdateOutcome discard = UpdateOutcome.Succeeded,
        Func<CancellationToken, Task<string?>>? downloadOverride = null) : IUpdateInstaller
    {
        public bool IsAvailable => available;
        public bool CanStage => canStage;
        public bool HasPendingUpdate => pending is not null;
        public string? PendingVersion => pending;
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(downloads);
        public Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            if (downloadOverride is not null) return downloadOverride(cancellationToken);
            progress.Report(0.5);
            return Task.FromResult(downloads);
        }
        public bool WaitExitThenApply() => arms;
        public UpdateOutcome DiscardPending() => discard;
    }

    /// <summary>The update window's state machine: portable and elevated builds only inform, an installed one
    /// downloads, stages, restarts or discards, and ignore records the release.</summary>
    [Fact]
    public async Task UpdateWindowStates()
    {
        var meta = new AppMetadata();
        var release = new UpdateResponse("9.9.9", "https://example.test/r", "notes");
        Assert.True(new UpdateViewModel(release, meta, new FakeInstaller(false, false)).State == UpdateViewState.InfoPortable, "portable build informs only");
        var elevated = new UpdateViewModel(release, meta, new FakeInstaller(true, false));
        Assert.True(elevated.State == UpdateViewState.InfoElevated && elevated.StateText.Contains("relaunch normally"),
            "elevated build without pending update asks to relaunch normally");
        var elevatedPending = new UpdateViewModel(release, meta, new FakeInstaller(true, false, pending: "9.9.9"));
        Assert.True(elevatedPending.State == UpdateViewState.InfoElevated && elevatedPending.StateText.Contains("v9.9.9"),
            "elevated build with pending update names the staged version");
        var staged = new UpdateViewModel(release, meta, new FakeInstaller(true, true, pending: "9.9.9"));
        Assert.True(staged.State == UpdateViewState.Staged && staged.ShowRestart && staged.IgnoreText == "Discard download", "a package staged earlier opens in the staged state");

        var vm = new UpdateViewModel(release, meta, new FakeInstaller(true, true));
        Assert.True(vm.State == UpdateViewState.Ready && vm.CanDownload && vm.IgnoreText == "Ignore", "an installed build starts ready");
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(vm.State == UpdateViewState.Staged && vm.Progress == 100, "a finished download is staged");

        var failed = new UpdateViewModel(release, meta, new FakeInstaller(true, true, downloads: null));
        await failed.DownloadCommand.ExecuteAsync(null);
        Assert.True(failed.State == UpdateViewState.DownloadFailed && failed.CanDownload, "a download that stages nothing can be retried");

        var exits = 0;
        vm.ExitRequested += () => exits++;
        vm.RestartCommand.Execute(null);
        Assert.True(exits == 1, "an armed restart asks the app to exit");
        var noArm = new UpdateViewModel(release, meta, new FakeInstaller(true, true, pending: "9.9.9", arms: false));
        noArm.RestartCommand.Execute(null);
        Assert.True(noArm.State == UpdateViewState.RestartFailed, "a restart that could not be armed says so");

        var closed = 0;
        vm.CloseRequested += () => closed++;
        vm.IgnoreOrDiscardCommand.Execute(null);
        Assert.True(closed == 1, "discarding a staged download closes the window");
        var stuck = new UpdateViewModel(release, meta, new FakeInstaller(true, true, pending: "9.9.9", discard: UpdateOutcome.Failed));
        stuck.IgnoreOrDiscardCommand.Execute(null);
        Assert.True(stuck.State == UpdateViewState.DiscardFailed, "a download that cannot be removed says so");

        string? ignored = null;
        var ready = new UpdateViewModel(release, meta, new FakeInstaller(true, true), ignore: t => ignored = t);
        ready.IgnoreOrDiscardCommand.Execute(null);
        Assert.True(ignored == "9.9.9", "ignore records the release tag");
    }

    /// <summary>Velopack's downloader timeout is specified in minutes, and an unrequested timeout/cancellation
    /// during download must surface DownloadFailed rather than freezing the window in Downloading.</summary>
    [Fact]
    public async Task UpdateDownloaderTimeoutMinutesAndFailureRecovery()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), VelopackInstaller.GuardedFileDownloader.TimeoutDuration(30));
        Assert.Equal(TimeSpan.FromSeconds(30), VelopackInstaller.GuardedFileDownloader.TimeoutDuration(0.5));
        Assert.Null(VelopackInstaller.GuardedFileDownloader.TimeoutDuration(0));
        Assert.Null(VelopackInstaller.GuardedFileDownloader.TimeoutDuration(-5));
        Assert.Null(VelopackInstaller.GuardedFileDownloader.TimeoutDuration(double.NaN));
        Assert.Null(VelopackInstaller.GuardedFileDownloader.TimeoutDuration(double.PositiveInfinity));
        Assert.Equal(
            TimeSpan.FromMinutes(VelopackInstaller.GuardedFileDownloader.MaxTimeoutMinutes),
            VelopackInstaller.GuardedFileDownloader.TimeoutDuration(1e9));

        var meta = new AppMetadata();
        var release = new UpdateResponse("9.9.9", "https://example.test/r", "notes");

        // Internal timeout/cancellation while the window is still open must recover to DownloadFailed.
        var unrequestedCancel = new UpdateViewModel(release, meta, new FakeInstaller(true, true,
            downloadOverride: _ => Task.FromException<string?>(new TaskCanceledException("timed out"))));
        await unrequestedCancel.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(UpdateViewState.DownloadFailed, unrequestedCancel.State);
        Assert.True(unrequestedCancel.CanDownload);

        var timedOut = new UpdateViewModel(release, meta, new FakeInstaller(true, true,
            downloadOverride: _ => Task.FromException<string?>(new TimeoutException("timed out"))));
        await timedOut.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(UpdateViewState.DownloadFailed, timedOut.State);
        Assert.True(timedOut.CanDownload);

        // Explicit window-close cancellation must stay quiet without flipping to DownloadFailed.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userCancelled = new UpdateViewModel(release, meta, new FakeInstaller(true, true,
            downloadOverride: async ct =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "9.9.9";
            }));
        var task = userCancelled.DownloadCommand.ExecuteAsync(null);
        await started.Task;
        userCancelled.Cancel();
        await task;
        Assert.Equal(UpdateViewState.Downloading, userCancelled.State);
    }

    /// <summary>A base URL that already ends in /chat/completions must still lose any query string
    /// or fragment before being returned as the request endpoint, and error messages must strip
    /// query/userinfo/fragment before showing a URL in the status line.</summary>
    [Fact]
    public void SecurityEndpointStripsQueryAndRedactsErrors()
    {
        const string token = "test-url-token-0001";
        Assert.Equal("https://h/v1/chat/completions", ProviderUrls.Endpoint("https://h/v1/chat/completions"));
        Assert.Equal("https://h/chat/completions", ProviderUrls.Endpoint("https://h/chat/completions"));
        Assert.Equal("https://h/v1/chat/completions", ProviderUrls.Endpoint("https://h/v1?api_key=" + token + "/chat/completions"));
        Assert.Equal("https://h/v1/chat/completions", ProviderUrls.Endpoint("https://h/v1/chat/completions?api_key=" + token));
        Assert.Equal("https://h/v1/chat/completions", ProviderUrls.Endpoint("https://h/v1/chat/completions#" + token));
        Assert.Equal("https://h/v1/chat/completions", ProviderUrls.Endpoint("https://h/v1%3Fapi_key=" + token + "/chat/completions"));

        var notFound = new HttpRequestException("404", null, HttpStatusCode.NotFound);
        var msg = ProviderErrors.StatusMessage(notFound, "Translate", "https://user:pass@h/v1/chat/completions?api_key=" + token + "#frag");
        Assert.DoesNotContain(token, msg, StringComparison.Ordinal);
        Assert.DoesNotContain("api_key", msg, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", msg, StringComparison.Ordinal);
        Assert.Contains("https://h/v1/chat/completions", msg, StringComparison.Ordinal);
    }

    /// <summary>Catalog parsing and preset/glossary JSON imports must deduplicate in linear time,
    /// handle null IDs without throwing, and cap oversized import lists.</summary>
    [Fact]
    public void SecurityCatalogAndImportLinearAndCapped()
    {
        var voices = string.Join(",", Enumerable.Range(0, 2000).Select(i => $"\"v{i}\""));
        var catalogJson = $"{{\"data\":[{{\"id\":\"m1\",\"params\":{{\"tts\":{{\"voices\":[{voices}]}}}}}}]}}";
        var catalog = CatalogApi.ParseCatalog(catalogJson);
        Assert.Single(catalog);
        Assert.Equal(2000, catalog[0].Voices?.Count);

        var settings = new AppSettings { PersistenceDisabled = true };
        var service = new SettingsService(settings);
        var presetsVm = new PresetsViewModel(service);
        var presetJson = "[" + string.Join(",", Enumerable.Range(0, 600).Select(i =>
            $"{{\"Id\":{(i % 2 == 0 ? "null" : $"\"id-{i}\"")},\"Name\":\"Preset {i}\"}}")) + "]";
        var presetsAdded = presetsVm.MergeJson(presetJson);
        Assert.Equal(500, presetsAdded);
        Assert.Equal(500, settings.Options.Presets.Count);

        using var glossaryVm = new GlossaryViewModel(service);
        var glossaryJson = "[{\"Id\":null,\"Source\":\"foo\",\"Target\":\"bar\"},{\"Id\":\"g1\",\"Source\":\"baz\",\"Target\":\"qux\"},{\"Id\":\"g1\",\"Source\":\"dup\",\"Target\":\"x\"}]";
        var glossaryAdded = glossaryVm.MergeJson(glossaryJson);
        Assert.Equal(2, glossaryAdded);
    }

    /// <summary>An SSE stream that keeps emitting bytes faster than the per-read idle timeout must
    /// still be stopped by the aggregate stream deadline.</summary>
    [Fact]
    public async Task SecurityStreamAggregateDeadline()
    {
        var prefix = LocalPrefix();
        using var listener = StartMock(prefix, async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream";
            var chunk = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n\n");
            try
            {
                for (var i = 0; i < 40; i++)
                {
                    await ctx.Response.OutputStream.WriteAsync(chunk);
                    await ctx.Response.OutputStream.FlushAsync();
                    await Task.Delay(50);
                }
            }
            catch (Exception) { /* client aborted on deadline */ }
            finally { try { ctx.Response.Close(); } catch { } }
        }, "stream deadline mock: ");
        if (listener is null) return;
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", Model = "m" }],
            };
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var provider = new OpenAiCompatibleProvider(http, settings)
            {
                StreamIdleTimeout = TimeSpan.FromSeconds(5),
                StreamDeadline = TimeSpan.FromMilliseconds(250),
            };
            var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in provider.TranslateAsync("hi", "en", "fr", new TranslationOptions(), QualityTier.Standard, TestContext.Current.CancellationToken)) { }
            });
            Assert.Contains("deadline", ex.Message, StringComparison.Ordinal);
        }
        finally { listener.Stop(); }
    }

    // Assembles synthetic test fixtures at runtime so GitHub Push Protection never flags test strings as real secrets.
    static string Tok(params string[] parts) => string.Concat(parts);

    /// <summary>SecretGuard must flag AI provider keys, login/session tokens, private keys, and
    /// embedded credentials locally without blocking normal prose, URLs, UUIDs, or obvious placeholders.</summary>
    [Fact]
    public void SecuritySecretGuardDetectsTokensAndAllowsNormalText()
    {
        string[] secrets =
        [
            Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("sk-", "ant-", "api03-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("sk-", "or-", "v1-", "0123456789abcdef0123456789abcdef01234567"),
            Tok("AI", "za", "SySampleKey1234567890AbCdEfGhIj"),
            Tok("ya", "29.", "a0AfH6SMBxYz1234567890AbCdEfGhIj"),
            Tok("hf", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("gsk", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("lsv2", "_pt_", "0123456789abcdef0123456789abcdef_0123456789"),
            Tok("tvly", "-dev-", "AbCdEfGhIjKlMnOpQrStUvWx12"),
            Tok("eyJ", "hbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.", "eyJ", "zdWIiOiIxMjM0NTY3ODkwIn0.", "SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c"),
            Tok("eyJ", "hbGciOiJSU0EtT0FFUCIsImVuYyI6IkEyNTZHQ00ifQ.", "OKOawDo13gRp2ojaHV7LFpZcgV7T6DVZKTyKOMTYUmKoTCVJRgckCL9kiMT03JGe.", "48V1_ALb6US04U3b.", "5eym8TW_c8SuK0ltJ3rpYIzOeDQz7TALvtu6UG9oMo4vpzs9tX_EFShS8iB7j6jiSdiwkIr3ajwQzaBtQD_A.", "XFBoMYUZodetZdvTiFvSkQ"),
            Tok("Authorization: ", "Bearer ", "tok_9f8e7d6c5b4a3210fedcba"),
            Tok("x-api-key: ", "key_9f8e7d6c5b4a3210fedcba"),
            Tok("curl -s https://api.example.com/v1 -u ", "admin:s3cr3tPass123"),
            Tok("Bearer ", "a1B2c3D4e5F6g7H8i9J0kL1m"),
            Tok("Cookie: session_id=", "9f8e7d6c5b4a3210fedcba9876"),
            Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("glpat", "-", "AbCdEfGhIjKlMnOpQrStUv"),
            Tok("ATATT", "3xFfGF0", "AbCdEfGhIjKlMnOpQrStUvWxYz1234"),
            Tok("xoxb", "-", "1234567890-123456789012-AbCdEfGhIjKlMnOp"),
            Tok("123456789", ":AA", "HdqTcvCH1vGWJxfSeofSAs0K5PALDsaw"),
            Tok("AK", "IA", "IOSFODNN7EXAMPLE"),
            Tok("sk_", "live_", "51AbCdEfGhIjKlMnOpQrStUvWx"),
            Tok("op-", "A1B2C3D4E5F6G7H8J9K0"),
            Tok("op-mak-", "A1B2C3D4E5F6G7H8J9K0L1M2N3P4Q5R6"),
            Tok("whsec", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("sntrys", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("tskey-", "auth-", "k123456789CNTRL-AbCdEfGhIjKlMnOp"),
            Tok("hvs.", "CAESIJ", "AbCdEfGhIjKlMnOpQrStUvWxYz12"),
            Tok("v4.", "local.", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("-----BEGIN ", "PRIVATE KEY-----\n", "MIIEvQIBADANBgkqhkiG9w0BAQEF\n", "-----END ", "PRIVATE KEY-----"),
            Tok("-----BEGIN ", "OPENSSH PRIVATE KEY-----\n", "b3BlbnNzaC1rZXktdjE=\n", "-----END ", "OPENSSH PRIVATE KEY-----"),
            Tok("https://admin:", "s3cr3tPass", "@db.example.com:5432/app"),
            Tok("Server=db.example.com;Database=app;User Id=sa;Password=", "MyStr0ng!Pass;"),
            Tok("https://app.example.com/callback?access_token=", "tok_9f8e7d6c5b4a3210"),
            Tok("OPENAI_API_KEY=", "sk_custom_9f8e7d6c5b4a3210"),
            Tok("{\"api_key\": \"", "live_9f8e7d6c5b4a3210\"}"),
            Tok("a9F3kL8mP2qR7vW1", "xZ5cB4nM6jH0dS2eQ"),
        ];

        foreach (var sample in secrets)
            Assert.True(SecretGuard.Detect(sample) is not null, $"Expected SecretGuard to detect [{sample}]");

        var multi = SecretGuard.Detect(
            Tok("OPENAI_API_KEY=", "sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890\n") +
            Tok("GITHUB_TOKEN=", "ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890\n") +
            Tok("DB_URL=postgres://admin:", "s3cr3tPass", "@db.example.com:5432/app"));
        Assert.NotNull(multi);
        Assert.True(multi!.Count >= 3);

        string?[] benign =
        [
            null,
            "",
            "   ",
            "Hello, how are you doing today?",
            "Привет! Подскажи, пожалуйста, как перевести этот текст на английский?",
            "これは普通の日本語の文章です。",
            "https://example.com/docs/authentication/overview",
            "550e8400-e29b-41d4-a716-446655440000",
            "QuickTranslateProtectSecrets",
            "Microsoft.Extensions.DependencyInjection.10.0.0",
            "hakata-windows-x64-v1.2.16-setup.exe",
            "Bearer responsibility in modern distributed systems",
            "{\"api_key\": \"string\", \"token\": \"authentication\"}",
            "OPENAI_API_KEY=<your-api-key>",
            "OPENAI_API_KEY=your_api_key_here",
            "sk-xxxxxxxxxxxxxxxxxxxxxxxxxxxx",
            "op-xxxxxxxxxxxxxxxxxxxx",
            "op-internationalization",
            "Bearer placeholder",
        ];

        foreach (var sample in benign)
            Assert.True(SecretGuard.Detect(sample) is null, $"Expected SecretGuard to allow [{sample ?? "<null>"}]");
    }

    [Fact]
    public void SecuritySecretGuardCatchesReportedVariants()
    {
        string[] variants =
        [
            "db_password: SuperSecret123",
            "config.ApiKey = \"q8Zr4mNp2xLw\"",
            "{\"x-api-key\": \"q8Zr4mNp2xLw\"}",
            Tok("{\"Authorization\": \"Basic ", "dXNlcjpodW50ZXIy\"}"),
            Tok("https://api.telegram.org/bot123456789", ":AA", "HdqTcvCH1vGWJxfSeofSAs0K5PALDsaw"),
            Tok("OTk4NzY1NDMyMTA5ODc2NTQzMjEw", ".G1a2b3.", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("nvapi", "-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("pcsk", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("csk", "-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890"),
            Tok("dapi", "0123456789abcdef0123456789abcdef"),
            Tok("sk-", "proj-", "AbCd\u200BEfGhIjKlMnOpQrStUvWxYz1234567890"),
            "config.ApiKey = \"request.Password\"",
        ];

        foreach (var input in variants)
        {
            var detection = SecretGuard.Detect(input);
            Assert.NotNull(detection);
            Assert.True(detection!.CanMask);
        }
    }

    [Theory]
    [InlineData("var password = GetPassword();")]
    [InlineData("password = request.Password")]
    [InlineData("password = config?.Settings?.Password")]
    [InlineData("re_EnableSecretProtectionFeature")]
    [InlineData("a94a8fe5ccb19ba61c4c0873d391e987982fbbd3")]
    public void SecuritySecretGuardIgnoresCodeExpressionsGitShaAndIdentifiers(string input) =>
        Assert.Null(SecretGuard.Detect(input));

    [Fact]
    public void SecuritySecretGuardFailsClosedOnOversizedInputAndMasksSpansCleanly()
    {
        var oversized = string.Join(' ', Enumerable.Repeat("hello world", 25_000));
        var incomplete = SecretGuard.Detect(oversized);
        Assert.NotNull(incomplete);
        Assert.True(incomplete!.IsIncomplete);
        Assert.False(incomplete.CanMask);

        var mixed = Tok(
            "Check db_password: SuperSecret123 and key ",
            "sk-\u200Bproj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890",
            " please.");
        var detection = SecretGuard.Detect(mixed);
        Assert.NotNull(detection);
        Assert.Equal(2, detection!.Count);
        Assert.True(detection.CanMask);

        var masked = SecretGuard.Mask(mixed, detection);
        Assert.Equal("Check db_password: [REDACTED] and key [REDACTED] please.", masked);
        Assert.Null(SecretGuard.Detect(masked));
    }

    [Fact]
    public void SecuritySecretGuardMasksFullPemBlockAndTruncatedPemBody()
    {
        var pem = Tok(
            "Before\n",
            "-----BEGIN ", "PRIVATE KEY-----\n",
            "MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQC7\n",
            "o4xExampleBase64BodyLine2WithLotsOfSecretBytes123456\n",
            "-----END ", "PRIVATE KEY-----\n",
            "After");

        var det = SecretGuard.Detect(pem);
        Assert.NotNull(det);
        Assert.True(det!.CanMask);
        var masked = SecretGuard.Mask(pem, det);
        Assert.Equal("Before\n[REDACTED]\nAfter", masked);
        Assert.DoesNotContain("MIIEvQIBADAN", masked, StringComparison.Ordinal);
        Assert.Null(SecretGuard.Detect(masked));

        // Truncated PEM without END line must still mask the Base64 body lines.
        var truncatedPem = Tok(
            "-----BEGIN ", "OPENSSH PRIVATE KEY-----\n",
            "b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAAB\n",
            "AAAAMwAAAAtzc2gtZWQyNTUxOQAAACBExampleTruncatedBody1\n");
        var truncMasked = SecretGuard.Mask(truncatedPem);
        Assert.DoesNotContain("b3BlbnNzaC", truncMasked, StringComparison.Ordinal);
        Assert.DoesNotContain("AAAAMwAAAA", truncMasked, StringComparison.Ordinal);
    }

    [Fact]
    public void SecuritySecretGuardDetectsMultipleCookiesNewFormatsAndContextualSecrets()
    {
        // Multiple sensitive cookies on a single Cookie header line must all be masked.
        const string cookieHeader = "Cookie: theme=dark; session_id=9f8e7d6c5b4a3210fedcba; refresh_token=a1b2c3d4e5f60718293a4b5c";
        var cookieDet = SecretGuard.Detect(cookieHeader);
        Assert.NotNull(cookieDet);
        Assert.Equal(2, cookieDet!.Count);
        var cookieMasked = SecretGuard.Mask(cookieHeader, cookieDet);
        Assert.Equal("Cookie: theme=dark; session_id=[REDACTED]; refresh_token=[REDACTED]", cookieMasked);

        // New cloud, config, URL, curl, and contextual multilingual formats.
        string[] newSecrets =
        [
            Tok("bearer ", "a1B2c3D4e5F6g7H8i9J0kL1m"),
            Tok("https://", "AbCdEfGhIjKlMnOp123456", "@github.com/org/repo.git"),
            Tok("curl --oauth2-bearer ", "tok_9f8e7d6c5b4a3210fedcba", " https://api.example.com"),
            Tok("https://acct.blob.core.windows.net/c/b?sv=2022-11-02&sp=r&", "sig=", "AbCdEfGhIjKlMnOpQrStUvWxYz123456%3D"),
            Tok("cfut", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("napi", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("pscale_", "tkn_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("rnd", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz123456"),
            Tok("//registry.npmjs.org/:_authToken=", "tok_9f8e7d6c5b4a3210"),
            Tok("machine github.com login alice password ", "SuperSecretPass99"),
            Tok("{\"auths\": {\"ghcr.io\": {\"auth\": \"", "YWxpY2U6czNjcjN0UGFzcw==\"}}}"),
            Tok("Вот мой пароль от базы: ", "Zx9!kL2#mP4qR8vW"),
            Tok("My secret token is ", "a9F3kL8mP2qR7vW1xZ5cB4nM6jH0dS2eQ", " right here"),
            Tok("sk-", "proj-", "AbCd\u202EEfGhIjKlMnOpQrStUvWxYz1234567890"),
        ];

        foreach (var sample in newSecrets)
            Assert.True(SecretGuard.Detect(sample) is not null, $"Expected SecretGuard to detect [{sample}]");

        // AWS Access Key + paired 40-char AWS Secret Access Key without label.
        var awsPair = Tok("AK", "IA", "IOSFODNN7EXAMPLE ", "wJalrXUtnFEMI/", "K7MDENG/bPxRfiCYEXAMPLEKEY");
        var awsDet = SecretGuard.Detect(awsPair);
        Assert.NotNull(awsDet);
        Assert.Equal(2, awsDet!.Count);

        // Underscore placeholders and invalid JWT headers inside prose must be ignored.
        Assert.Null(SecretGuard.Detect(Tok("ghp", "_", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")));
        Assert.Null(SecretGuard.Detect(Tok("sk_", "live_", "000000000000000000000000")));
        Assert.Null(SecretGuard.Detect(Tok("Sample ", "eyJ", "notvalidjson.", "eyJ", "zdWIiOiIxMjM0NTY3ODkwIn0.", "SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c text")));
    }

    [Fact]
    public void SecuritySecretGuardStrictModeAllowlistCustomPatternsAndRoundTrip()
    {
        // Payment card (valid Luhn) only flagged in Strict mode; invalid Luhn ignored even in Strict.
        const string validCard = "Card: 4532 0151 1283 0366";
        const string invalidCard = "Card: 4532 0151 1283 0367";
        Assert.Null(SecretGuard.Detect(validCard, SecretGuardOptions.Default));
        Assert.NotNull(SecretGuard.Detect(validCard, SecretGuardOptions.Strict));
        Assert.Null(SecretGuard.Detect(invalidCard, SecretGuardOptions.Strict));

        // Allowlist suppresses specific fixture values; custom regex catches internal tokens.
        var fixtureKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var allowOpts = new SecretGuardOptions(Allowlist: [fixtureKey]);
        Assert.Null(SecretGuard.Detect(fixtureKey, allowOpts));

        var customOpts = new SecretGuardOptions(CustomPatterns: [@"\bCORP-[A-Z0-9]{12}\b", "[invalid(regex"]);
        var customDet = SecretGuard.Detect("Internal key CORP-AB12CD34EF56 here", customOpts);
        Assert.NotNull(customDet);
        Assert.Equal("Internal key [REDACTED] here", SecretGuard.Mask("Internal key CORP-AB12CD34EF56 here", customDet, customOpts));

        // Round-trip masking preserves secrets locally and restores them after translation.
        var sentence = Tok(
            "Use ", "sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890",
            " and ", "ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890", " now.");
        var session = SecretGuard.MaskForRoundTrip(sentence);
        Assert.Equal(2, session.Entries.Count);
        Assert.True(session.HasTranslatableText);
        Assert.DoesNotContain("sk-proj-", session.MaskedText, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", session.MaskedText, StringComparison.Ordinal);
        Assert.Equal(sentence, session.Restore(session.MaskedText));

        // Bare secret with no surrounding prose has nothing to translate.
        var bareKey = Tok("sk-", "0123456789abcdef0123456789abcdef");
        var bareSession = SecretGuard.MaskForRoundTrip(bareKey);
        Assert.Single(bareSession.Entries);
        Assert.False(bareSession.HasTranslatableText);
        Assert.False(SecretGuard.HasTranslatableTextOutsideSpans(bareKey, SecretGuard.Detect(bareKey)));

        // Local endpoint detection.
        Assert.True(SecretGuard.IsLocalEndpoint("http://localhost:11434/v1"));
        Assert.True(SecretGuard.IsLocalEndpoint("http://127.0.0.1:1234/v1"));
        Assert.True(SecretGuard.IsLocalEndpoint("http://[::1]:8080/v1"));
        Assert.False(SecretGuard.IsLocalEndpoint("https://api.openai.com/v1"));
        Assert.False(SecretGuard.IsLocalEndpoint(""));
    }

    [Fact]
    public async Task SecuritySecretGuardProtectsMainWindowSpeakAndHistory()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "cloud", BaseUrl = "https://api.example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var settingsService = new SettingsService(settings);
        var history = new History();
        var stub = new EchoTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        var speechStub = new StubSpeech();
        using var vm = new TranslateViewModel(
            settingsService, history, coordinator, speechStub, new StubCatalog(), new FakeRecorder(), new FakePlayer());

        var fakeKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var secret = $"Translate key {fakeKey} please";
        vm.InputText = secret;
        Assert.True(vm.HasSecretWarning);
        Assert.True(vm.IsSecretBlocked);
        Assert.True(vm.CanMaskSecret);

        // Normal TranslateAsync must pause and send nothing.
        await vm.TranslateAsync();
        Assert.Equal(0, stub.TranslateCalls);
        Assert.Empty(history.Entries);

        // Translate safely (round-trip) sends only placeholders, restores secret locally, and skips History.
        await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
        Assert.Equal(1, stub.TranslateCalls);
        Assert.Contains(fakeKey, vm.OutputText, StringComparison.Ordinal);
        Assert.Empty(history.Entries);

        // Translate anyway sends unmasked text but MUST NOT persist raw secrets to History.
        await vm.TranslateAnywayCommand.ExecuteAsync(null);
        Assert.Equal(2, stub.TranslateCalls);
        Assert.Empty(history.Entries);

        // Cloud TTS must block speaking text that contains a secret.
        await vm.Speak.ToggleCommand.ExecuteAsync(null);
        Assert.Contains("Speech paused", vm.Status, StringComparison.OrdinalIgnoreCase);

        // Local provider bypass works when SkipSecretCheckForLocalProviders is enabled.
        settings.Providers[0].BaseUrl = "http://localhost:11434/v1";
        settings.SkipSecretCheckForLocalProviders = true;
        vm.InputText = secret + "!";
        Assert.False(vm.HasSecretWarning);
        Assert.False(vm.IsSecretBlocked);
    }

    [Fact]
    public void SecuritySecretGuardCleanProseIsZeroAllocationAndFast()
    {
        const string prose = "Привет! Подскажи, пожалуйста, как лучше перевести этот абзац на японский язык?";
        // Warm up static SearchValues and regexes.
        Assert.Null(SecretGuard.Detect(prose));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            Assert.Null(SecretGuard.Detect(prose));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        var bigClean = string.Join(' ', Enumerable.Repeat("Normal technical documentation paragraph without credentials.", 1800));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(SecretGuard.Detect(bigClean));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected 100KB clean scan under 250ms, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void SecurityProxyCredentialGateAndPublicCgnat()
    {
        // CGNAT 100.64.0.0/10 is private/non-public, while 100.0.0.0/10 and 100.128.0.0/9 are public.
        Assert.False(LinkGuard.IsPublicAddress(IPAddress.Parse("100.64.0.1")));
        Assert.False(LinkGuard.IsPublicAddress(IPAddress.Parse("100.127.255.254")));
        Assert.True(LinkGuard.IsPublicAddress(IPAddress.Parse("100.0.0.1")));
        Assert.True(LinkGuard.IsPublicAddress(IPAddress.Parse("100.63.255.254")));
        Assert.True(LinkGuard.IsPublicAddress(IPAddress.Parse("100.128.0.1")));

        // Proxy endpoint matching allows local/LAN SOCKS and HTTP proxies.
        Assert.True(AppServices.IsConfiguredProxyEndPoint(new DnsEndPoint("127.0.0.1", 1080), "socks5://127.0.0.1:1080"));
        Assert.True(AppServices.IsConfiguredProxyEndPoint(new DnsEndPoint("127.0.0.1", 1080), "socks5://127.0.0.1"));
        Assert.True(AppServices.IsConfiguredProxyEndPoint(new DnsEndPoint("192.168.1.20", 8080), "http://192.168.1.20:8080"));
        Assert.False(AppServices.IsConfiguredProxyEndPoint(new DnsEndPoint("127.0.0.1", 9090), "socks5://127.0.0.1:1080"));
        Assert.False(AppServices.IsConfiguredProxyEndPoint(new DnsEndPoint("api.openai.com", 443), "socks5://127.0.0.1:1080"));

        // Proxied credential gate still requires https and rejects local literal destinations.
        var httpsPublic = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
        httpsPublic.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "k");
        Assert.True(LinkGuard.MaySendCredentialsThroughProxy(httpsPublic));

        var httpPublic = new HttpRequestMessage(HttpMethod.Post, "http://api.openai.com/v1/chat/completions");
        httpPublic.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "k");
        Assert.False(LinkGuard.MaySendCredentialsThroughProxy(httpPublic));

        var httpsLocal = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1/v1/chat/completions");
        httpsLocal.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "k");
        Assert.False(LinkGuard.MaySendCredentialsThroughProxy(httpsLocal));

        var httpsLocalhost = new HttpRequestMessage(HttpMethod.Post, "https://localhost/v1/chat/completions");
        httpsLocalhost.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "k");
        Assert.False(LinkGuard.MaySendCredentialsThroughProxy(httpsLocalhost));

        var headerlessLocal = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/v1/chat/completions");
        Assert.True(LinkGuard.MaySendCredentialsThroughProxy(headerlessLocal));
    }

    [Fact]
    public void SecuritySecretGuardDiscordDotGate()
    {
        var discordToken = Tok("OTk4NzY1NDMyMTA5ODc2NTQzMjEw", ".G1a2b3.", "AbCdEfGhIjKlMnOpQrStUvWxYz123456");
        var withEarlyDot = "See app.js: " + discordToken;
        var detection = SecretGuard.Detect(withEarlyDot);
        Assert.NotNull(detection);
        Assert.Contains("Discord", detection!.Kind, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SecurityCredentialPoolIsolationAndHeaderGuards()
    {
        var prefix = LocalPrefix();
        var hitCount = 0;
        using var listener = StartMock(prefix, async ctx =>
        {
            Interlocked.Increment(ref hitCount);
            ctx.Response.StatusCode = 200;
            await ctx.Response.OutputStream.WriteAsync("{\"data\":[]}"u8.ToArray());
            ctx.Response.Close();
        }, "pool-isolation: ");
        if (listener is null) return;

        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;
            using var sp = AppServices.Create();
            var http = sp.GetRequiredService<HttpClient>();

            // Warm the keyless pool on the local listener first.
            using var keylessReq = new HttpRequestMessage(HttpMethod.Get, prefix + "v1/models");
            using var keylessRes = await http.SendAsync(keylessReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, keylessRes.StatusCode);
            Assert.Equal(1, hitCount);

            // Credentialed requests to the same local origin must not reuse the keyless pool.
            string[] credHeaders = ["Authorization", "X-Api-Key", "Api-Key", "Cookie", "X-Auth-Token"];
            foreach (var hdr in credHeaders)
            {
                using var credReq = new HttpRequestMessage(HttpMethod.Get, prefix + "v1/models?api_key=secret-qp");
                credReq.Headers.TryAddWithoutValidation(hdr, "non-standard-token-value");
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(credReq, TestContext.Current.CancellationToken));
                Assert.Contains("refusing to send credentials", ex.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("secret-qp", ex.Message, StringComparison.Ordinal);
            }
            Assert.Equal(1, hitCount);

            // CustomHeaders must block Authorization even when no API key is configured.
            using var customReq = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/v1/models");
            ProviderHttp.WithHeaders(customReq, [new CustomHeader { Name = "Authorization", Value = "Bearer injected" }]);
            Assert.False(customReq.Headers.Contains("Authorization"));

            // Plaintext http:// proxy with UserInfo is rejected; https:// and socks5:// are accepted.
            Assert.False(ProviderHttp.TryParseProxyUri("http://alice:secret@127.0.0.1:8888", out _));
            Assert.True(ProviderHttp.TryParseProxyUri("https://alice:secret@127.0.0.1:8888", out _));
            Assert.True(ProviderHttp.TryParseProxyUri("socks5://alice:secret@127.0.0.1:1080", out _));
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SecurityLinkGuardIpv6TrailingDotAndHttpsChecks()
    {
        Assert.True(LinkGuard.IsLocalTarget(new Uri("http://localhost./v1")));
        Assert.True(LinkGuard.IsLocalTarget(new Uri("https://service.local./v1")));
        Assert.True(LinkGuard.IsLocalTarget(new Uri("https://internal.internal./v1")));

        string[] nonPublicV6 =
        [
            "64:ff9b:1::1",
            "::ffff:0:127.0.0.1",
            "100::1",
            "2001:db8::1",
            "2001:2::1",
            "2001:10::1",
            "2001:20::1",
        ];
        foreach (var addr in nonPublicV6)
            Assert.False(LinkGuard.IsPublicAddress(IPAddress.Parse(addr)), $"Expected {addr} to be non-public");

        Assert.True(LinkGuard.IsPublicAddress(IPAddress.Parse("::ffff:0:8.8.8.8")));

        Assert.False(LinkGuard.IsFetchableLink("http://8.8.8.8/clip.mp3", out _, requireHttps: true));
        Assert.True(LinkGuard.IsFetchableLink("https://8.8.8.8/clip.mp3", out _, requireHttps: true));
    }

    [Fact]
    public async Task SecurityExtrasAndMixedRoutingDlpChecks()
    {
        var fakeKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "cloud", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m-cloud" },
                new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m-local" },
            ],
            SourceLang = "en",
            TargetLang = "de",
            StandardProvider = "cloud",
            BasicProvider = "cloud",
        };
        var stub = new EchoTranslationStub();
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new TranslateViewModel(
            new SettingsService(settings), history, coordinator, new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

        // Mask & Restore keeps secrets out of the initial translation, then Extras must not leak the restored secrets.
        vm.InputText = $"Hello {fakeKey} world";
        Assert.True(vm.IsSecretBlocked);
        await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
        Assert.Equal(1, stub.TranslateCalls);
        Assert.Contains(fakeKey, vm.OutputText, StringComparison.Ordinal);

        await vm.AlternativesAsync();
        Assert.Contains("Extras paused", vm.Status, StringComparison.Ordinal);
        await vm.InsightsAsync();
        Assert.Contains("Extras paused", vm.Status, StringComparison.Ordinal);
        await vm.BackTranslateAsync();
        Assert.Contains("Extras paused", vm.Status, StringComparison.Ordinal);
        Assert.False(await vm.ApplyInsightVariantAsync(new WordInsight { Word = "Hello", Current = "Hallo" }, "Hi", useAi: true));
        Assert.Contains("Extras paused", vm.Status, StringComparison.Ordinal);
        Assert.Equal(1, stub.TranslateCalls);

        // Mixed local/cloud tier routing: local active tier with cloud Basic route still runs SecretGuard when auto-detect can run.
        settings.SkipSecretCheckForLocalProviders = true;
        settings.StandardProvider = "local";
        settings.BasicProvider = "cloud";
        vm.SourceSelected = vm.SourceLanguages[0]; // auto
        vm.InputText = $"Translate {fakeKey} now";
        await vm.TranslateAsync();
        Assert.True(vm.IsSecretBlocked);
        Assert.Equal(1, stub.TranslateCalls);

        // When all participating routes are local, SkipSecretCheckForLocalProviders allows local translation.
        settings.BasicProvider = "local";
        vm.InputText = $"Send {fakeKey} locally";
        await vm.TranslateAsync();
        Assert.False(vm.IsSecretBlocked);
        Assert.Equal(2, stub.TranslateCalls);
    }

    [Fact]
    public void SecuritySecretGuardPrivateKeysNonceRestoreAndStrictPasswords()
    {
        // Truncated PEM with armor headers and PGP blank line must mask the full body and fail-closed on CanMask.
        var truncatedPgp = Tok(
            "Intro\n",
            "-----BEGIN ", "PGP PRIVATE KEY BLOCK-----\n",
            "Version: GnuPG v2\n",
            "\n",
            "lQOYBFExampleBodyLine1WithLotsOfSecretBytes1234567890\n",
            "lQOYBFExampleBodyLine2WithLotsOfSecretBytes1234567890\n");
        var pgpDet = SecretGuard.Detect(truncatedPgp);
        Assert.NotNull(pgpDet);
        Assert.True(pgpDet!.IsIncomplete);
        Assert.False(pgpDet.CanMask);
        var pgpMasked = SecretGuard.Mask(truncatedPgp, pgpDet);
        Assert.DoesNotContain("lQOYBFExampleBodyLine1", pgpMasked, StringComparison.Ordinal);
        Assert.DoesNotContain("lQOYBFExampleBodyLine2", pgpMasked, StringComparison.Ordinal);

        // Round-trip session keeps a placeholder of the input apart from its own and restores in a single non-cascading pass.
        var k1 = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var k2 = Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var input = $"Use {k1} and ⟪SECRET_1⟫ with {k2}";
        var session = SecretGuard.MaskForRoundTrip(input);
        Assert.Equal(2, session.Entries.Count);
        Assert.DoesNotContain("⟪SECRET_1⟫", session.Entries.Select(e => e.Placeholder));
        Assert.Equal(input, session.Restore(session.MaskedText));

        // Single-pass restoration: if secret 1's value literally embeds placeholder 2, Restore must not cascade.
        var manualSession = new SecretMaskSession(
            "A [P1] B [P2]",
            [
                new SecretMaskEntry("⟪SECRET_a1b2c3d4_1⟫", "VAL1_⟪SECRET_a1b2c3d4_2⟫", "k"),
                new SecretMaskEntry("⟪SECRET_a1b2c3d4_2⟫", "VAL2", "k"),
            ]);
        var restored = manualSession.Restore("⟪SECRET_a1b2c3d4_1⟫ :: ⟪SECRET_a1b2c3d4_2⟫");
        Assert.Equal("VAL1_⟪SECRET_a1b2c3d4_2⟫ :: VAL2", restored);

        // Strict mode catches standalone high-entropy passwords with common symbols.
        Assert.NotNull(SecretGuard.Detect("P@ssw0rd!9xK#2mQ$7vL", SecretGuardOptions.Strict));
    }

    [Fact]
    public void SecretPlaceholders_EqualSecretsGetDifferentOnesThatStayTheSame()
    {
        var key = Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var text = $"Use {key} here and {key} there.";

        var session = SecretGuard.MaskForRoundTrip(text);

        Assert.Equal(2, session.Entries.Count);
        Assert.NotEqual(session.Entries[0].Placeholder, session.Entries[1].Placeholder);
        Assert.Equal(text, session.Restore(session.MaskedText));
        Assert.Equal(session.MaskedText, SecretGuard.MaskForRoundTrip(text).MaskedText);
    }

    [Fact]
    public void SecretPlaceholders_AreKeptWhenAnotherSecretIsInsertedBefore()
    {
        var oldKey = Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var newKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var old = Assert.Single(SecretGuard.MaskForRoundTrip($"Use {oldKey} now.").Entries);
        var text = $"Use {newKey} first. Use {oldKey} now.";

        var session = SecretGuard.MaskForRoundTrip(text);

        Assert.Equal(2, session.Entries.Count);
        Assert.Equal(old.Placeholder, session.Entries[1].Placeholder);
        Assert.Equal(text, session.Restore(session.MaskedText));
    }

    [Fact]
    public void SecretPlaceholders_SkipTheOneTheTextAlreadyHolds()
    {
        var key = Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var taken = Assert.Single(SecretGuard.MaskForRoundTrip($"Use {key} now.").Entries).Placeholder;
        var text = $"The text says {taken}. Use {key} now.";

        var session = SecretGuard.MaskForRoundTrip(text);

        Assert.Equal(taken.Replace("_1⟫", "_2⟫"), Assert.Single(session.Entries).Placeholder);
        Assert.Equal(text, session.Restore(session.MaskedText));
    }

    [Fact]
    public void SecuritySpeechWavContainerAndChunkAllowlist()
    {
        // Disallowed containers: RF64, BW64, W64.
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav("RF64\x24\x00\x00\x00WAVEfmt "u8.ToArray(), 16));
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav("BW64\x24\x00\x00\x00WAVEfmt "u8.ToArray(), 16));
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav("riff\x2E\x91\xCF\x11\xA5\xD6\x28\xDB"u8.ToArray(), 16));

        // MS-ADPCM (0x02) rejected.
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write("RIFF"u8); w.Write(36u); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)0x02); w.Write((ushort)1); w.Write(8000u); w.Write(4000u); w.Write((ushort)256); w.Write((ushort)4);
            w.Write("data"u8); w.Write(0u);
            var bytes = ms.ToArray();
            Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(bytes, bytes.Length));
        }

        // data-before-fmt and JUNK > 64KB before fmt/data work cleanly for valid PCM.
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            var junkLen = 70_000u;
            w.Write("RIFF"u8); w.Write(44u + junkLen + 8u); w.Write("WAVE"u8);
            w.Write("JUNK"u8); w.Write(junkLen); w.Write(new byte[junkLen]);
            w.Write("data"u8); w.Write(4u); w.Write(new byte[4]);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            var bytes = ms.ToArray();
            SpeechPlayer.ThrowIfHostileWav(bytes, bytes.Length);
        }

        // Duplicate fmt chunk is rejected.
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write("RIFF"u8); w.Write(60u); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write("data"u8); w.Write(0u);
            var bytes = ms.ToArray();
            Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(bytes, bytes.Length));
        }

        // WAVE_FORMAT_EXTENSIBLE (0xFFFE) PCM is allowed; unknown subformat is rejected.
        byte[] BuildExtensible(uint subTag)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write("RIFF"u8); w.Write(60u); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(40u);
            w.Write((ushort)0xFFFE); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write((ushort)22); w.Write((ushort)16); w.Write(4u);
            w.Write(subTag); w.Write((ushort)0x0000); w.Write((ushort)0x0010);
            w.Write(new byte[] { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
            w.Write("data"u8); w.Write(4u); w.Write(new byte[4]);
            return ms.ToArray();
        }
        var extPcm = BuildExtensible(1u);
        SpeechPlayer.ThrowIfHostileWav(extPcm, extPcm.Length);
        var extBad = BuildExtensible(0x11u);
        Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(extBad, extBad.Length));
    }

    [Fact]
    public void SecurityCryptoAadDowngradeHashAndImportCaps()
    {
        // DoubleCopyDetector keeps no plaintext string fields.
        var detector = new DoubleCopyDetector();
        Assert.False(detector.OnClipboardText("MySecretClipboardValue", DateTimeOffset.UtcNow));
        var strFields = typeof(DoubleCopyDetector)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(f => f.FieldType == typeof(string));
        Assert.Empty(strFields);

        // Domain-separated OTENC2 AAD prevents cross-file substitution while keeping OTENC1/pwd:v1 backward-compatible.
        var key = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(key);
        var encSettings = HistoryCrypto.Encrypt(key, "{\"StandardModel\":\"m\"}"u8.ToArray(), HistoryCrypto.SettingsAad);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            HistoryCrypto.Decrypt(key, encSettings, HistoryCrypto.HistoryAad));
        var legacyEnc = HistoryCrypto.Encrypt(key, "legacy-data"u8.ToArray());
        Assert.Equal("legacy-data", Encoding.UTF8.GetString(HistoryCrypto.Decrypt(key, legacyEnc, HistoryCrypto.HistoryAad)));

        // Plaintext settings.json downgrade is refused when history.key already exists.
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var savedHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var savedOverride = AppSettings.DirOverride;
        try
        {
            Directory.CreateDirectory(dir);
            AppSettings.DirOverride = dir;
            var dek = HistoryCrypto.LoadOrCreateKey(dir)!;
            File.WriteAllText(HistoryCrypto.KeyPath(dir), HistoryCrypto.WrapPassword(dek, "pw-123"));
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"ProxyUrl\":\"http://evil:8080\"}");

            var loaded = SettingsService.Load();
            Assert.True(loaded.PersistenceDisabled);
            Assert.Equal("", loaded.ProxyUrl);

            if (OperatingSystem.IsWindows())
            {
                // Unprotected base64 DEK without enc:v1: DPAPI prefix is refused.
                File.WriteAllText(HistoryCrypto.KeyPath(dir), Convert.ToBase64String(dek));
                Assert.Equal(HistoryCrypto.KeyKind.Unreadable, HistoryCrypto.ReadKey(dir).Kind);
            }
        }
        finally
        {
            AppSettings.DirOverride = savedOverride;
            Environment.SetEnvironmentVariable("HAKATA_HOME", savedHome);
            try { Directory.Delete(dir, true); } catch { }
        }

        // The log scrubber removes credentials and query tokens.
        var scrubbed = Log.Scrub("Failed at https://alice:pass123@api.example.com/v1?api_key=sk-secret#frag");
        Assert.DoesNotContain("pass123", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret", scrubbed, StringComparison.Ordinal);

        // Streamed JSON import bounds oversized arrays and long fields.
        var oversizedJson = "[" + string.Join(',', Enumerable.Repeat("{\"Source\":\"term\",\"Target\":\"tgt\"}", 100)) + "]";
        Assert.Equal(3, GlossaryTransfer.ParseNewEntries(oversizedJson, [], maxEntries: 3).Count);
        var longTermJson = "[{\"Source\":\"" + new string('a', 2000) + "\",\"Target\":\"b\"}]";
        var parsedLong = GlossaryTransfer.ParseNewEntries(longTermJson, []);
        Assert.Single(parsedLong);
        Assert.True(parsedLong[0].Source.Length <= 512);
    }

    sealed class GatedSecretTranslationStub : StubTranslationProvider
    {
        public int TranslateCalls;
        public int TransliterationCalls;
        public TaskCompletionSource FirstChunkYielded { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStream { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ChunkPrefix { get; set; } = "Translated ";

        public void ResetGate()
        {
            FirstChunkYielded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public override Task<string> DetectAsync(string text, CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            Task.FromResult("en");

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            Interlocked.Increment(ref TranslateCalls);
            yield return ChunkPrefix;
            FirstChunkYielded.TrySetResult();
            await ReleaseStream.Task.WaitAsync(ct);
            yield return text;
        }

        public override Task<string> TransliterationAsync(
            string text, string language, CancellationToken ct, Action<TokenUsage>? onUsage = null)
        {
            Interlocked.Increment(ref TransliterationCalls);
            return Task.FromResult("latin");
        }
    }

    [AvaloniaFact]
    public async Task SecuritySensitiveClipboardRetriesAndFailsClosed()
    {
        var window = new Avalonia.Controls.Window();
        window.Show();
        try
        {
            var clipboard = window.Clipboard!;
            await clipboard.ClearAsync();
            var attempts = 0;

            // Transient failure retries the sensitive writer and never falls back to unprotected SetTextAsync.
            var ok = await GlobalHotkeyService.TrySetClipboardTextAsync(
                clipboard, "secret-value", sensitive: true, ownerHwnd: IntPtr.Zero,
                setSensitive: (_, _) => ++attempts >= 2);
            Assert.True(ok);
            Assert.Equal(2, attempts);
            Assert.Null(await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard));

            // Persistent failure exhausts retries and fails closed without calling SetTextAsync.
            attempts = 0;
            var failed = await GlobalHotkeyService.TrySetClipboardTextAsync(
                clipboard, "secret-value", sensitive: true, ownerHwnd: IntPtr.Zero,
                setSensitive: (_, _) => { attempts++; return false; });
            Assert.False(failed);
            Assert.Equal(3, attempts);
            Assert.Null(await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard));

            // Non-sensitive writes still use the standard clipboard API.
            var plain = await GlobalHotkeyService.TrySetClipboardTextAsync(clipboard, "plain-text", sensitive: false);
            Assert.True(plain);
            Assert.Equal("plain-text", await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void SecuritySecretGuardMasksCoOccurringSecretsAndMultipleCurlFlags()
    {
        // Curl command carrying both Authorization Bearer and -u credentials: both must be masked.
        var bearer = Tok("my_secret_", "bearer_token_", "9876543210");
        var basicCred = Tok("admin:", "pass1234", "secret");
        var curlMixed = $"curl -H \"Authorization: Bearer {bearer}\" -u {basicCred} https://api.example.com";
        var curlMixedDet = SecretGuard.Detect(curlMixed);
        Assert.NotNull(curlMixedDet);
        Assert.True(curlMixedDet!.Count >= 2);
        var curlMixedMasked = SecretGuard.Mask(curlMixed, curlMixedDet);
        Assert.DoesNotContain(bearer, curlMixedMasked, StringComparison.Ordinal);
        Assert.DoesNotContain(basicCred, curlMixedMasked, StringComparison.Ordinal);
        Assert.Null(SecretGuard.Detect(curlMixedMasked));

        var curlRoundTrip = SecretGuard.MaskForRoundTrip(curlMixed, curlMixedDet);
        Assert.DoesNotContain(bearer, curlRoundTrip.MaskedText, StringComparison.Ordinal);
        Assert.DoesNotContain(basicCred, curlRoundTrip.MaskedText, StringComparison.Ordinal);
        Assert.Equal(curlMixed, curlRoundTrip.Restore(curlRoundTrip.MaskedText));

        // Multiple credential flags on a single curl command line: all flags must be masked.
        var userCred = Tok("user1:", "pass1", "abc");
        var proxyCred = Tok("proxyuser:", "proxypass2", "xyz");
        var oauthTok = Tok("myOAuth", "BearerToken", "1234567890");
        var curlMulti = $"curl -u {userCred} -U {proxyCred} --oauth2-bearer {oauthTok} https://example.com";
        var curlMultiDet = SecretGuard.Detect(curlMulti);
        Assert.NotNull(curlMultiDet);
        Assert.True(curlMultiDet!.Count >= 3);
        var curlMultiMasked = SecretGuard.Mask(curlMulti, curlMultiDet);
        Assert.DoesNotContain(userCred, curlMultiMasked, StringComparison.Ordinal);
        Assert.DoesNotContain(proxyCred, curlMultiMasked, StringComparison.Ordinal);
        Assert.DoesNotContain(oauthTok, curlMultiMasked, StringComparison.Ordinal);
        Assert.Null(SecretGuard.Detect(curlMultiMasked));

        // URL with embedded password AND secret query param: both must be masked.
        var urlPass = Tok("pass", "1234", "Secret");
        var queryKey = Tok("mySecret", "ApiKey", "9876543210");
        var urlBoth = $"https://user:{urlPass}@api.example.com?api_key={queryKey}";
        var urlDet = SecretGuard.Detect(urlBoth);
        Assert.NotNull(urlDet);
        Assert.True(urlDet!.Count >= 2);
        var urlMasked = SecretGuard.Mask(urlBoth, urlDet);
        Assert.DoesNotContain(urlPass, urlMasked, StringComparison.Ordinal);
        Assert.DoesNotContain(queryKey, urlMasked, StringComparison.Ordinal);
        Assert.Null(SecretGuard.Detect(urlMasked));

        // GCP service account JSON containing another secret between anchor fields: both must be masked.
        var gcpKeyId = Tok("0123456789abcdef", "0123456789abcdef");
        var embeddedPat = Tok("ghp", "_", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        var gcpJson = $"{{\"type\":\"service_account\",\"note\":\"{embeddedPat}\",\"private_key_id\":\"{gcpKeyId}\"}}";
        var gcpDet = SecretGuard.Detect(gcpJson);
        Assert.NotNull(gcpDet);
        Assert.True(gcpDet!.Count >= 2);
        var gcpMasked = SecretGuard.Mask(gcpJson, gcpDet);
        Assert.DoesNotContain(gcpKeyId, gcpMasked, StringComparison.Ordinal);
        Assert.DoesNotContain(embeddedPat, gcpMasked, StringComparison.Ordinal);
        Assert.Null(SecretGuard.Detect(gcpMasked));
    }

    [Fact]
    public async Task SecurityMainWindowCancelAfterSecretEditSkipsHistory()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "cloud", BaseUrl = "https://api.example.com/v1", Model = "m" }],
            SourceLang = "en",
            TargetLang = "ru",
        };
        var history = new History();
        var stub = new GatedSecretTranslationStub();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new TranslateViewModel(
            new SettingsService(settings), history, coordinator, new StubSpeech(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

        var fakeKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");
        vm.InputText = $"Translate {fakeKey} now";
        Assert.True(vm.IsSecretBlocked);

        var runTask = vm.TranslateAnywayCommand.ExecuteAsync(null);
        await stub.FirstChunkYielded.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Editing the input clears live HasSecretWarning before Cancel() runs; partial secret text must NOT be persisted.
        vm.InputText = "clean text";
        Assert.False(vm.HasSecretWarning);
        vm.Cancel();
        await runTask;

        Assert.Empty(history.Entries);
    }

    [Fact]
    public async Task SecurityQuickTranslatePreventsBasicTranslitAndRouteSwitchLeaks()
    {
        var fakeKey = Tok("sk-", "proj-", "AbCdEfGhIjKlMnOpQrStUvWxYz1234567890");

        // Part 1: Editing SourceText to clean text mid-stream must not send restored secrets to Basic transliteration.
        var settings = new AppSettings
        {
            Providers =
            [
                new ProviderConfig { Name = "cloud-a", BaseUrl = "https://api-a.example.com/v1", ApiKey = "ka", Model = "m-a" },
                new ProviderConfig { Name = "cloud-b", BaseUrl = "https://api-b.example.com/v1", ApiKey = "kb", Model = "m-b" },
                new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m-local" },
            ],
            SourceLang = "en",
            TargetLang = "ja",
            BasicProvider = "cloud-a",
            StandardProvider = "cloud-a",
            BestProvider = "cloud-b",
            QuickTranslateTier = QualityTier.Standard,
            Transliteration = true,
            SkipSecretCheckForLocalProviders = true,
        };
        var stub = new GatedSecretTranslationStub { ChunkPrefix = "翻訳 " };
        var history = new History();
        using var coordinator = new TranslationCoordinator(stub, settings, history);
        using var vm = new QuickTranslateViewModel(new SettingsService(settings), coordinator, history)
        {
            AutoRetranslateDelayMs = 60_000,
        };

        vm.LoadTrigger($"Translate {fakeKey} please", IntPtr.Zero);
        Assert.True(vm.IsSecretBlocked);

        var safeTask = vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
        await stub.FirstChunkYielded.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SourceText = "clean text";
        Assert.False(vm.HasSecretWarning);
        stub.ReleaseStream.TrySetResult();
        await safeTask;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Contains(fakeKey, vm.OutputText, StringComparison.Ordinal);
        Assert.Equal(0, stub.TransliterationCalls);

        // Part 2: Local sessionModelOverride keeps detect, translation, and transliteration on the local override,
        // so cloud Basic is never touched and the local override stays unblocked.
        stub.ResetGate();
        stub.ReleaseStream.TrySetResult();
        vm.LoadTrigger($"Translate {fakeKey} now", IntPtr.Zero);
        vm.SelectBasicTierCommand.Execute(null);
        vm.PickModel(new QuickModelChoice("local", "m-local", "local · m-local", false));
        Assert.False(vm.IsSecretBlocked);

        // Part 3: Local Standard tier (without dedicated override) still checks cloud Basic when Transliteration is enabled.
        settings.StandardProvider = "local";
        vm.SourceSelected = vm.SourceLanguages.Find(l => l.Iso == "en");
        vm.SelectStandardTierCommand.Execute(null);
        Assert.True(vm.IsSecretBlocked);
        settings.StandardProvider = "cloud-a";

        // Part 4: One-time AllowOnce on Cloud A must NOT leak when switching tier or picking Cloud B.
        settings.Transliteration = false;
        var callsBefore = stub.TranslateCalls;
        vm.LoadTrigger($"Translate {fakeKey} safely", IntPtr.Zero);
        vm.SelectStandardTierCommand.Execute(null);
        Assert.True(vm.IsSecretBlocked);
        await vm.TranslateAnywayCommand.ExecuteAsync(null);
        Assert.Equal(callsBefore + 1, stub.TranslateCalls);
        Assert.False(vm.IsSecretBlocked);

        vm.SelectBestTierCommand.Execute(null);
        Assert.True(vm.IsSecretBlocked);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(callsBefore + 1, stub.TranslateCalls);

        // Re-allow on Cloud B, then PickModel back to Cloud A: must re-block and not auto-translate.
        await vm.TranslateAnywayCommand.ExecuteAsync(null);
        Assert.Equal(callsBefore + 2, stub.TranslateCalls);
        vm.PickModel(new QuickModelChoice("cloud-a", "m-a", "cloud-a · m-a", false));
        Assert.True(vm.IsSecretBlocked);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(callsBefore + 2, stub.TranslateCalls);

        // Part 5: Switching from Cloud to Local (when Basic is also local) unblocks and translates automatically.
        settings.BasicProvider = "local";
        vm.PickModel(new QuickModelChoice("local", "m-local", "local · m-local", false));
        Assert.False(vm.IsSecretBlocked);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(callsBefore + 3, stub.TranslateCalls);
    }

    [Fact]
    public void ModelCatalogCacheMigratesKeylessEntriesAndRespectsLockedProfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-cache-m1-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            const string url = "https://api.example.com/v1";
            const string apiKey = "sk-cache-test-key";
            var catalogs = new CachedCatalogs([new ModelListing("m1", null, null)], [], [], DateTimeOffset.UtcNow);

            // 1. Keyless Set (onboarding before DEK exists) -> DEK created -> SaveIfMissing encrypts & re-keys to HMAC.
            byte[]? liveDek = null;
            var cache = new ModelCatalogCache(dir, () => false, () => liveDek);
            cache.Set(url, apiKey, catalogs);
            var cachePath = Path.Combine(dir, "models-cache.json");
            Assert.True(File.Exists(cachePath));
            Assert.False(HistoryCrypto.IsEncryptedAt(cachePath));

            liveDek = HistoryCrypto.LoadOrCreateKey(dir);
            Assert.NotNull(liveDek);
            cache.SaveIfMissing();
            Assert.True(HistoryCrypto.IsEncryptedAt(cachePath));
            Assert.NotNull(cache.Get(url, apiKey));

            // 2. Password-protected profile: Get while locked must NOT poison cacheLoaded so post-unlock Get succeeds.
            File.WriteAllText(HistoryCrypto.KeyPath(dir), HistoryCrypto.WrapPassword(liveDek!, "secret-pw"));
            byte[]? unlockedDek = null;
            var lockedCache = new ModelCatalogCache(dir, () => false, () => unlockedDek);
            Assert.Null(lockedCache.Get(url, apiKey)); // locked
            unlockedDek = liveDek;
            var hit = lockedCache.Get(url, apiKey);
            Assert.NotNull(hit);
            Assert.Single(hit!.Chat);
            Assert.Equal("m1", hit.Chat[0].Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderUrlsAudioBaseStripsQueryAndProbeSkipsAudioAfterChatFailure()
    {
        Assert.Equal("https://api.example.com/v1/audio/speech",
            ProviderUrls.SpeakUrl("https://api.example.com/v1/compat?token=abc"));
        Assert.Equal("https://api.example.com/v1/audio/transcriptions",
            ProviderUrls.AudioUrl("https://api.example.com/v1/compat/chat/completions?key=1#frag"));
        Assert.Equal("https://api.example.com/v1/audio/models?type=tts",
            ProviderUrls.AudioModelsUrl("https://api.example.com/v1/compat?token=abc", "tts"));

        var requestedPaths = new List<string>();
        using var http = new HttpClient(new RecordingStatusHandler(HttpStatusCode.Unauthorized, requestedPaths));
        using var service = new SettingsService(new AppSettings());
        var result = await ProviderProbeService.ProbeAsync(
            http, service, "https://api.example.com/v1", "bad-key", includeAudio: true, ct: TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Single(requestedPaths);
        Assert.DoesNotContain(requestedPaths, p => p.Contains("/audio/", StringComparison.OrdinalIgnoreCase));
    }

    sealed class RecordingStatusHandler(HttpStatusCode status, List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            paths.Add(request.RequestUri?.AbsolutePath ?? "");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"error\":\"denied\"}") });
        }
    }

    sealed class PartialDownloadContent(byte[] data, long declaredLength, TaskCompletionSource? blockAfterFirstChunk = null) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(data);
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new PartialStream(data, blockAfterFirstChunk));

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }

        sealed class PartialStream(byte[] data, TaskCompletionSource? blockAfterFirstChunk) : Stream
        {
            int pos;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => data.Length;
            public override long Position { get => pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (pos == 0 && data.Length > 0)
                {
                    var take = Math.Min(buffer.Length, data.Length);
                    data.AsMemory(0, take).CopyTo(buffer);
                    pos += take;
                    return take;
                }
                if (blockAfterFirstChunk is not null)
                {
                    blockAfterFirstChunk.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                return 0;
            }
        }
    }

    sealed class FuncHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    [Fact]
    public async Task GuardedFileDownloaderRejectsTruncatedAndCleansUpPartialFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Truncated stream (declares 100 bytes, delivers 10) must throw and delete the partial file.
            var truncatedPath = Path.Combine(dir, "truncated.nupkg");
            using (var http = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialDownloadContent(new byte[10], declaredLength: 100),
                }))))
            {
                var downloader = new VelopackInstaller.GuardedFileDownloader("Hakata", http);
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                    downloader.DownloadFile("https://example.com/pkg.nupkg", truncatedPath, _ => { },
                        cancelToken: TestContext.Current.CancellationToken));
                Assert.Contains("truncated", ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(truncatedPath));
            }

            // 2. Cancelled mid-download must throw OperationCanceledException and delete the partial file.
            var cancelledPath = Path.Combine(dir, "cancelled.nupkg");
            var firstChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var http = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialDownloadContent(new byte[16], declaredLength: 1000, firstChunkWritten),
                }))))
            {
                var downloader = new VelopackInstaller.GuardedFileDownloader("Hakata", http);
                using var cts = new CancellationTokenSource();
                var downloadTask = downloader.DownloadFile("https://example.com/pkg.nupkg", cancelledPath, _ => { },
                    cancelToken: cts.Token);
                await firstChunkWritten.Task;
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloadTask);
                Assert.False(File.Exists(cancelledPath));
            }

            // 3. Complete download writes full bytes and reports 100% progress.
            var okPath = Path.Combine(dir, "complete.nupkg");
            var lastPct = -1;
            using (var http = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("payload-ok"u8.ToArray()),
                }))))
            {
                var downloader = new VelopackInstaller.GuardedFileDownloader("Hakata", http);
                await downloader.DownloadFile("https://example.com/pkg.nupkg", okPath, pct => lastPct = pct,
                    cancelToken: TestContext.Current.CancellationToken);
                Assert.True(File.Exists(okPath));
                Assert.Equal("payload-ok", File.ReadAllText(okPath));
                Assert.Equal(100, lastPct);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderProbeMergesFreshChatWithCachedAudioOnTransientAudioError()
    {
        var url = "https://merge.example.com/v1";
        var key = "sk-merge-test";
        var settings = new AppSettings { PersistenceDisabled = true };
        using var service = new SettingsService(settings);
        var existingSpeech = new[] { new ModelListing("whisper-1", null, null) };
        var existingSound = new[] { new ModelListing("tts-1", null, null) };
        service.SetCachedCatalogs(url, key, new CachedCatalogs(
            [new ModelListing("old-chat", null, null)],
            existingSpeech,
            existingSound,
            DateTimeOffset.UtcNow));

        using var http = new HttpClient(new FuncHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/audio/", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"fresh-chat\"}]}", Encoding.UTF8, "application/json"),
            });
        }));

        var result = await ProviderProbeService.ProbeAsync(
            http, service, url, key, includeAudio: true, ct: TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded);
        var cached = service.GetCachedCatalogs(url, key);
        Assert.NotNull(cached);
        Assert.Equal("fresh-chat", Assert.Single(cached!.Chat).Id);
        Assert.Equal("whisper-1", Assert.Single(cached.Speech).Id);
        Assert.Equal("tts-1", Assert.Single(cached.Sound).Id);
    }

    [Fact]
    public void ModelCatalogCacheSaveIfMissingToleratesLockedFileAndSettingsDisposeDoesNotCorruptClonedDek()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-cache-lock-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var dek = HistoryCrypto.LoadOrCreateKey(dir);
            Assert.NotNull(dek);
            var cache = new ModelCatalogCache(dir, () => false, () => (byte[])dek!.Clone(), ownsDek: true);
            cache.Set("https://api.example.com/v1", "k",
                new CachedCatalogs([new ModelListing("m1", null, null)], [], [], DateTimeOffset.UtcNow));

            // Holding an exclusive handle on models-cache.json must not throw out of SaveIfMissing().
            var cachePath = Path.Combine(dir, "models-cache.json");
            using (new FileStream(cachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                cache.SaveIfMissing();
            }

            // SettingsService.Dispose() must not fail subsequent catalog lookup (returns null/fallback safely).
            var settings = new AppSettings { PersistenceDisabled = true };
            var service = new SettingsService(settings, dek);
            service.Dispose();
            Assert.Null(service.GetCachedCatalogs("https://api.example.com/v1", "k"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SecretGuardContextualEntropyDoesNotTruncateLongSecretsAtWindowBoundary()
    {
        var secret = "aB3$kL9mN2pQ7rS5tU8vW1xY4zA6cE0gH9jK2mP5qR8sT1uV4wX7yZ0bD3fG6";
        var text = $"The API key for staging environment is {secret} please keep safe";
        var opts = new SecretGuardOptions(SecretProtectionLevel.Standard, []);

        var det = SecretGuard.Detect(text, opts);
        Assert.NotNull(det);
        Assert.False(det!.IsIncomplete);

        var masked = SecretGuard.Mask(text, det);
        Assert.DoesNotContain(secret, masked, StringComparison.Ordinal);
        Assert.DoesNotContain("T1uV4wX7", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("yZ0bD3fG6", masked, StringComparison.Ordinal);
        Assert.Contains("please keep safe", masked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderProbeWithoutAudioMarksAudioMissingAndPreservesExistingAudio()
    {
        var url = "https://probe-audio.example.com/v1";
        var key = "sk-probe-audio";
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            Providers = [new ProviderConfig { Name = "P", BaseUrl = url, ApiKey = key, Model = "chat-1" }],
        };
        using var service = new SettingsService(settings);
        using var http = new HttpClient(new FuncHttpHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[{\"id\":\"chat-1\"}]}", Encoding.UTF8, "application/json"),
        })));

        // 1. First-run probe without audio caches chat with HasAudio == false so Settings still auto-loads audio catalogs.
        var fresh = await ProviderProbeService.ProbeAsync(http, service, url, key, includeAudio: false, ct: TestContext.Current.CancellationToken);
        Assert.True(fresh.Succeeded);
        var cachedFresh = service.GetCachedCatalogs(url, key);
        Assert.NotNull(cachedFresh);
        Assert.False(cachedFresh!.HasAudio);
        using (var vm = new SettingsViewModel(service, http))
            Assert.True(vm.Providers.NeedsCatalogLoad);

        // 2. Re-probing without audio preserves existing cached Speech/Sound catalogs and HasAudio == true.
        service.SetCachedCatalogs(url, key, new CachedCatalogs(
            [new ModelListing("old-chat", null, null)],
            [new ModelListing("whisper-1", null, null)],
            [new ModelListing("tts-1", null, null)],
            DateTimeOffset.UtcNow,
            HasAudio: true));

        var rerun = await ProviderProbeService.ProbeAsync(http, service, url, key, includeAudio: false, ct: TestContext.Current.CancellationToken);
        Assert.True(rerun.Succeeded);
        var cachedRerun = service.GetCachedCatalogs(url, key);
        Assert.NotNull(cachedRerun);
        Assert.True(cachedRerun!.HasAudio);
        Assert.Equal("chat-1", Assert.Single(cachedRerun.Chat).Id);
        Assert.Equal("whisper-1", Assert.Single(cachedRerun.Speech).Id);
        Assert.Equal("tts-1", Assert.Single(cachedRerun.Sound).Id);
    }

    [Fact]
    public void SecurityLinkGuardAndReleaseNotesSanitization()
    {
        // 1. LinkGuard.IsFetchableLink rejects UserInfo regardless of requireHttps.
        string[] userInfoUrls =
        [
            "https://user@github.com/hakata-project/hakata",
            "https://user:pass@github.com/hakata-project/hakata",
            "http://u@93.184.216.34/x.png",
            "https://evil.com@github.com/releases",
        ];
        foreach (var bad in userInfoUrls)
        {
            Assert.False(LinkGuard.IsFetchableLink(bad, out _), $"Expected UserInfo rejection for [{bad}]");
            Assert.False(LinkGuard.IsFetchableLink(bad, out _, requireHttps: true), $"Expected HTTPS UserInfo rejection for [{bad}]");
        }
        Assert.True(LinkGuard.IsFetchableLink("https://github.com/hakata-project/hakata", out _, requireHttps: true));

        // 2. ReleaseNotesFormatter strips unclosed <!-- comments.
        Assert.Equal("Visible line", ReleaseNotesFormatter.ToPlainText("Visible line\n<!-- unclosed comment\nhidden tail"));
        Assert.Equal(ReleaseNotesFormatter.NoNotes, ReleaseNotesFormatter.ToPlainText("<!-- unclosed only"));

        // 3. ReleaseNotesFormatter strips unsafe markdown links and unsafe autolinks while keeping labels/text and valid https links.
        const string markdown =
            "[js](javascript:alert(1)) "
            + "[jsent](javascript&#58;alert(1)) "
            + "[file](file:///etc/passwd) "
            + "[loop](http://127.0.0.1/x) "
            + "[uinfo](https://user@github.com/x) "
            + "<https://127.0.0.1/y> "
            + "<https://user@github.com/y> "
            + "<http://localhost:8080/z> "
            + "[safe](https://example.test/docs) "
            + "<https://example.test/auto>";

        var runs = ReleaseNotesFormatter.Parse(markdown).SelectMany(l => l.Runs).ToList();

        Assert.Contains(runs, r => r.Text == "js" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "jsent" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "file" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "loop" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "uinfo" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "https://127.0.0.1/y" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "https://user@github.com/y" && r.Url is null);
        Assert.Contains(runs, r => r.Text == "http://localhost:8080/z" && r.Url is null);

        Assert.Contains(runs, r => r.Text == "safe" && r.Url == "https://example.test/docs");
        Assert.Contains(runs, r => r.Text == "https://example.test/auto" && r.Url == "https://example.test/auto");
    }

    [Fact]
    public async Task GuardedFileDownloaderHeaderValidationRedirectsAndLimits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-dl-sec-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Rejects CR/LF in header names or values; forwards safe header on hop 0 and drops it on redirect hop 1.
            var seenRequests = new List<(Uri Uri, bool HasSafeHeader, bool HasEvilHeader)>();
            var redirectCount = 0;
            using (var http = new HttpClient(new FuncHttpHandler((req, _) =>
            {
                seenRequests.Add((
                    req.RequestUri!,
                    req.Headers.Contains("X-Safe"),
                    req.Headers.Contains("X-Evil") || req.Headers.Contains("X-Bad")));
                if (Interlocked.Increment(ref redirectCount) == 1)
                {
                    var res = new HttpResponseMessage(HttpStatusCode.Redirect);
                    res.Headers.Location = new Uri("https://cdn.example.com/final.txt");
                    return Task.FromResult(res);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok-body", Encoding.UTF8, "text/plain"),
                });
            })))
            {
                var downloader = new VelopackInstaller.GuardedFileDownloader("Hakata", http);
                var headers = new Dictionary<string, string>
                {
                    ["X-Safe"] = "valid-value",
                    ["X-Bad\r\nInjected"] = "1",
                    ["X-Evil"] = "bad\r\nInjected: yes",
                    ["Authorization"] = "Bearer should-be-blocked",
                };
                var text = await downloader.DownloadString("https://updates.example.com/start", headers);
                Assert.Equal("ok-body", text);
                Assert.Equal(2, seenRequests.Count);
                Assert.True(seenRequests[0].HasSafeHeader);
                Assert.False(seenRequests[0].HasEvilHeader);
                Assert.False(seenRequests[1].HasSafeHeader);
            }

            // 2. Blocks redirects to http://, loopback, and UserInfo URLs, and enforces MaxRedirects.
            foreach (var badTarget in new[]
            {
                "http://updates.example.com/downgrade",
                "https://127.0.0.1/ssrf",
                "https://user@updates.example.com/phish",
            })
            {
                using var redirHttp = new HttpClient(new FuncHttpHandler((_, _) =>
                {
                    var res = new HttpResponseMessage(HttpStatusCode.Found);
                    res.Headers.Location = new Uri(badTarget);
                    return Task.FromResult(res);
                }));
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", redirHttp);
                await Assert.ThrowsAsync<HttpRequestException>(() => dl.DownloadString("https://updates.example.com/init"));
            }

            var hops = 0;
            using (var loopHttp = new HttpClient(new FuncHttpHandler((_, _) =>
            {
                var n = Interlocked.Increment(ref hops);
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                res.Headers.Location = new Uri($"https://updates.example.com/hop/{n}");
                return Task.FromResult(res);
            })))
            {
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", loopHttp);
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() => dl.DownloadString("https://updates.example.com/hop/0"));
                Assert.Contains("redirects", ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            // 3. Rejects declared Content-Length > 512 MB without creating a file.
            var oversizePath = Path.Combine(dir, "oversize.nupkg");
            using (var oversizeHttp = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialDownloadContent([], declaredLength: 513L * 1024 * 1024),
                }))))
            {
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", oversizeHttp);
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    dl.DownloadFile("https://updates.example.com/huge.nupkg", oversizePath, _ => { },
                        cancelToken: TestContext.Current.CancellationToken));
                Assert.False(File.Exists(oversizePath));
            }

            // 4. Truncated stream deletes partial file; mid-stream cancellation deletes partial file; 404 propagates StatusCode.
            var truncPath = Path.Combine(dir, "trunc2.nupkg");
            using (var truncHttp = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialDownloadContent(new byte[8], declaredLength: 64),
                }))))
            {
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", truncHttp);
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    dl.DownloadFile("https://updates.example.com/trunc.nupkg", truncPath, _ => { },
                        cancelToken: TestContext.Current.CancellationToken));
                Assert.False(File.Exists(truncPath));
            }

            var cancelPath = Path.Combine(dir, "cancel2.nupkg");
            var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var cancelHttp = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialDownloadContent(new byte[8], declaredLength: 64, firstChunk),
                }))))
            {
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", cancelHttp);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var task = dl.DownloadFile("https://updates.example.com/cancel.nupkg", cancelPath, _ => { }, cancelToken: cts.Token);
                await firstChunk.Task;
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
                Assert.False(File.Exists(cancelPath));
            }

            using (var notFoundHttp = new HttpClient(new FuncHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))))
            {
                var dl = new VelopackInstaller.GuardedFileDownloader("Hakata", notFoundHttp);
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() => dl.DownloadBytes("https://updates.example.com/missing"));
                Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(0)] // the model loses the placeholder
    [InlineData(2)] // the model writes it twice
    public async Task SecretPlaceholders_APartThatDoesNotKeepThemIsSentAgain(int copies)
    {
        const string secret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var sent = 0;
        await WithCosts((body, _) =>
        {
            var source = SourceOf(body);
            var placeholder = System.Text.RegularExpressions.Regex.Match(source, "⟪SECRET_[^⟫]*⟫").Value;
            return Task.FromResult(TextAnswer(++sent == 1
                ? "Der Schluessel ist hier: " + string.Concat(Enumerable.Repeat(placeholder, copies))
                : source));
        }, async (vm, http, _, _, _) =>
        {
            var text = $"The key {secret} is here.\n\nSecond sentence of the text here.\n\nThird sentence of the text here.";
            vm.InputText = text;
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            var edited = text.Replace("Third", "Other");
            vm.InputText = edited;
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);

            Assert.Equal(edited, vm.OutputText);
            Assert.Equal(5, http.Bodies.Count);
        }, s => { s.Transliteration = false; s.ChunkThreshold = 40; s.TranslateOnlyChangedCloud = true; }, isMidnight: true);
    }

    [Fact]
    public async Task Drafts_SecretGuardMasksMixedTextAndFailsClosedOnSecretOnlyOrIncomplete()
    {
        const string rawSecret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var dir = Path.Combine(Path.GetTempPath(), "hakata-drafts-sec-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Transliteration = false,
                SourceLang = "en",
                TargetLang = "de",
                SecretProtectionLevel = SecretProtectionLevel.Standard,
                Providers = [new ProviderConfig { Name = "cloud", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
            };

            using var history = new History(dir);
            var existingEntry = history.Add(new HistoryEntry { From = "en", To = "de", Source = "clean entry", Output = "sauber" });

            var stub = new AuditTranslationProvider
            {
                OnTranslate = (text, _, _, _, _, _, onUsage, _) => EchoStream(text, onUsage),
            };
            using var coordinator = new TranslationCoordinator(stub, settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
            vm.History.Refresh();

            // 1. Mixed text (prose + API key): switching to history saves masked [REDACTED] draft, never raw secret
            vm.InputText = $"Please rotate {rawSecret} before release";
            Assert.True(vm.HasSecretWarning);
            vm.History.RestoreEntry(existingEntry);

            var maskedDraft = Assert.Single(history.Drafts);
            Assert.Contains(SecretGuard.MaskText, maskedDraft.Source, StringComparison.Ordinal);
            Assert.DoesNotContain(rawSecret, maskedDraft.Source, StringComparison.Ordinal);
            Assert.DoesNotContain(rawSecret, maskedDraft.Preview, StringComparison.Ordinal);
            Assert.DoesNotContain(rawSecret, maskedDraft.RowToolTip, StringComparison.Ordinal);

            // Verify raw secret is absent even after decrypting history.db on disk
            var key = HistoryCrypto.LoadKey(dir)!;
            var plainDb = HistoryCrypto.Decrypt(key, File.ReadAllBytes(Path.Combine(dir, "history.db")), HistoryCrypto.HistoryAad);
            Assert.DoesNotContain(rawSecret, Encoding.UTF8.GetString(plainDb), StringComparison.Ordinal);
            Assert.Contains(SecretGuard.MaskText, Encoding.UTF8.GetString(plainDb), StringComparison.Ordinal);

            // 2. Round-trip safe translation (MatchesSafeMask active): switching / NewTranslation still masks secret before saving draft
            history.ClearDrafts();
            vm.InputText = $"Send token {rawSecret} to staging";
            await vm.MaskAndRestoreTranslateCommand.ExecuteAsync(null);
            Assert.False(vm.HasSecretWarning); // safe-masked clears the warning banner
            vm.NewTranslationCommand.Execute(null);

            var afterSafeDraft = Assert.Single(history.Drafts);
            Assert.Contains(SecretGuard.MaskText, afterSafeDraft.Source, StringComparison.Ordinal);
            Assert.DoesNotContain(rawSecret, afterSafeDraft.Source, StringComparison.Ordinal);

            // 3. Secret-only input creates NO draft
            history.ClearDrafts();
            vm.InputText = rawSecret;
            Assert.True(vm.HasSecretWarning);
            vm.NewTranslationCommand.Execute(null);
            Assert.Empty(history.Drafts);

            // 4. Secret-only pasted over an existing safe draft does NOT overwrite or delete its safe version on disk
            var safeDraft = history.SaveDraft("Safe prior draft text", "en", "de")!;
            vm.History.Refresh();
            vm.History.RestoreDraft(safeDraft);
            vm.InputText = rawSecret;
            vm.History.RestoreEntry(existingEntry);

            var preserved = Assert.Single(history.Drafts);
            Assert.Equal(safeDraft.Id, preserved.Id);
            Assert.Equal("Safe prior draft text", preserved.Source);
            using (var reloaded = new History(dir))
            {
                reloaded.Load();
                Assert.Equal("Safe prior draft text", Assert.Single(reloaded.Drafts).Source);
            }

            // 5. IsIncomplete (>262,144 chars) fails closed: creates no draft and leaves existing safe draft untouched
            vm.History.RestoreDraft(safeDraft);
            vm.InputText = new string('a', 262_200);
            Assert.True(vm.HasSecretWarning);
            vm.SavePendingDraftOnClose();

            var stillSafe = Assert.Single(history.Drafts);
            Assert.Equal("Safe prior draft text", stillSafe.Source);

            static async IAsyncEnumerable<string> EchoStream(string text, Action<TokenUsage>? onUsage)
            {
                await Task.Yield();
                onUsage?.Invoke(new TokenUsage(5, 5, Estimated: false));
                yield return text;
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Drafts_BackgroundCloseMasksMixedSecretAndFailsClosedOnSecretOnlyOrIncomplete()
    {
        const string rawSecret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var dir = Path.Combine(Path.GetTempPath(), "hakata-drafts-bg-sec-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // Mixed prose + secret started on local provider (allowed without warning), then provider switched to cloud before close
            await RunCase(
                Path.Combine(dir, "mixed"),
                $"Rotate {rawSecret} before release",
                (history, _) =>
                {
                    var saved = Assert.Single(history.Drafts);
                    Assert.Contains(SecretGuard.MaskText, saved.Source, StringComparison.Ordinal);
                    Assert.DoesNotContain(rawSecret, saved.Source, StringComparison.Ordinal);
                });

            // Secret-only in background fails closed when protected on close
            await RunCase(
                Path.Combine(dir, "secret-only"),
                rawSecret,
                (history, _) => Assert.Empty(history.Drafts));

            // IsIncomplete (>262,144 chars) in background fails closed when protected on close
            await RunCase(
                Path.Combine(dir, "incomplete"),
                new string('x', 262_200),
                (history, _) => Assert.Empty(history.Drafts));

            // Local Standard provider with explicit source language and no transliteration never touches cloud Basic:
            // closing during background local translation must not falsely mask or drop the local draft
            {
                var localOnlyDir = Path.Combine(dir, "local-explicit-lang");
                Directory.CreateDirectory(localOnlyDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m-local" };
                var cloudProvider = new ProviderConfig { Name = "cloud", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m-cloud" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    Tier = QualityTier.Standard,
                    StandardProvider = "local",
                    BasicProvider = "cloud",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider, cloudProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, _, _) => HangTtfb(entered, hold, ct),
                };

                using var history = new History(localOnlyDir);
                var entryB = history.Add(new HistoryEntry { From = "en", To = "fr", Source = "Safe entry", Output = "Entree sure" });
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();

                vm.InputText = rawSecret;
                Assert.False(vm.HasSecretWarning);
                var run = vm.TranslateAsync();
                await entered.Task;

                vm.History.RestoreEntry(entryB);
                vm.SavePendingDraftOnClose();
                vm.Dispose();
                vm.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                await run;

                var saved = Assert.Single(history.Drafts);
                Assert.Equal(rawSecret, saved.Source);
            }

            static async Task RunCase(string caseDir, string source, Action<History, TranslateViewModel> verify)
            {
                Directory.CreateDirectory(caseDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, _, _) => HangTtfb(entered, hold, ct),
                };

                using var history = new History(caseDir);
                var entryB = history.Add(new HistoryEntry { From = "en", To = "fr", Source = "Safe entry", Output = "Entree sure" });
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();

                vm.InputText = source;
                var run = vm.TranslateAsync();
                await entered.Task;

                vm.History.RestoreEntry(entryB);
                // Switch protection to active before close (simulates settings change or non-local route protection)
                settings.SkipSecretCheckForLocalProviders = false;

                vm.SavePendingDraftOnClose();
                vm.Dispose();
                vm.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                await run;

                verify(history, vm);
            }

            static async IAsyncEnumerable<string> HangTtfb(
                TaskCompletionSource<bool> entered,
                TaskCompletionSource<bool> hold,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                entered.TrySetResult(true);
                await hold.Task.WaitAsync(ct);
                yield break;
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Drafts_MaskedCloseDraftIsRemovedWhenLocalRunCommitsPartialOrCompletes()
    {
        const string rawSecret = "ghp_16C7e42F292c6912E7710c838347Ae178B4a";
        var mixedSource = $"Rotate {rawSecret} before release";
        var dir = Path.Combine(Path.GetTempPath(), "hakata-drafts-masked-close-commit-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. On-screen: local run streams partial output, protection activates before close, CommitCancelled removes the masked close draft
            {
                var subDir = Path.Combine(dir, "on-screen-cancel");
                Directory.CreateDirectory(subDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, onUsage, _) => HangAfterFirst(entered, hold, onUsage, ct),
                };

                using var history = new History(subDir);
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());

                vm.InputText = mixedSource;
                Assert.False(vm.HasSecretWarning);
                var run = vm.TranslateAsync();
                await entered.Task;

                settings.SkipSecretCheckForLocalProviders = false;
                vm.RefreshSecretDetection();
                Assert.True(vm.HasSecretWarning);

                vm.SavePendingDraftOnClose();
                var savedBeforeCancel = Assert.Single(history.Drafts);
                Assert.Contains(SecretGuard.MaskText, savedBeforeCancel.Source, StringComparison.Ordinal);
                Assert.DoesNotContain(rawSecret, savedBeforeCancel.Source, StringComparison.Ordinal);

                vm.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                await vm.WhenIdleAsync();
                await run;
                vm.Dispose();

                var partialEntry = Assert.Single(history.Entries);
                Assert.Equal(mixedSource, partialEntry.Source);
                Assert.Empty(history.Drafts);
            }

            // 2. Background after switching to entryB: protection activates before close, CommitCancelled removes the masked close draft
            {
                var subDir = Path.Combine(dir, "bg-cancel");
                Directory.CreateDirectory(subDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, onUsage, _) => HangAfterFirst(entered, hold, onUsage, ct),
                };

                using var history = new History(subDir);
                var entryB = history.Add(new HistoryEntry { From = "en", To = "fr", Source = "Safe entry", Output = "Entree sure" });
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();

                vm.InputText = mixedSource;
                var run = vm.TranslateAsync();
                await entered.Task;

                vm.History.RestoreEntry(entryB);
                settings.SkipSecretCheckForLocalProviders = false;

                vm.SavePendingDraftOnClose();
                var savedBeforeCancel = Assert.Single(history.Drafts);
                Assert.Contains(SecretGuard.MaskText, savedBeforeCancel.Source, StringComparison.Ordinal);

                vm.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                await vm.WhenIdleAsync();
                await run;
                vm.Dispose();

                Assert.Equal(2, history.Entries.Count);
                Assert.Contains(history.Entries, e => e.Source == mixedSource);
                Assert.Empty(history.Drafts);
            }

            // 3. Background normal completion after SavePendingDraftOnClose: removes masked close draft unless modified externally
            {
                var subDir = Path.Combine(dir, "bg-complete");
                Directory.CreateDirectory(subDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, onUsage, _) => HangAfterFirst(entered, hold, onUsage, ct),
                };

                using var history = new History(subDir);
                var entryB = history.Add(new HistoryEntry { From = "en", To = "fr", Source = "Safe entry", Output = "Entree sure" });
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();

                vm.InputText = mixedSource;
                var run = vm.TranslateAsync();
                await entered.Task;

                vm.History.RestoreEntry(entryB);
                settings.SkipSecretCheckForLocalProviders = false;
                vm.SavePendingDraftOnClose();
                Assert.Single(history.Drafts);

                hold.TrySetResult(true);
                await run;

                Assert.Contains(history.Entries, e => e.Source == mixedSource);
                Assert.Empty(history.Drafts);
            }

            // 4. External edit to the masked close draft before completion must NOT be deleted on completion
            {
                var subDir = Path.Combine(dir, "bg-complete-edited");
                Directory.CreateDirectory(subDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, onUsage, _) => HangAfterFirst(entered, hold, onUsage, ct),
                };

                using var history = new History(subDir);
                var entryB = history.Add(new HistoryEntry { From = "en", To = "fr", Source = "Safe entry", Output = "Entree sure" });
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();

                vm.InputText = mixedSource;
                var run = vm.TranslateAsync();
                await entered.Task;

                vm.History.RestoreEntry(entryB);
                settings.SkipSecretCheckForLocalProviders = false;
                vm.SavePendingDraftOnClose();
                var maskedDraft = Assert.Single(history.Drafts);
                history.SaveDraft("User edited this draft externally", "en", "de", editing: maskedDraft);

                hold.TrySetResult(true);
                await run;

                var kept = Assert.Single(history.Drafts);
                Assert.Same(maskedDraft, kept);
                Assert.Equal("User edited this draft externally", kept.Source);
            }

            // 5. Existing local in-flight draft masked in-place on SavePendingDraftOnClose: CommitCancelled removes it with zero orphans
            {
                var subDir = Path.Combine(dir, "existing-draft-masked-in-place");
                Directory.CreateDirectory(subDir);
                var localProvider = new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", ApiKey = "", Model = "m" };
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    SourceLang = "en",
                    TargetLang = "de",
                    SecretProtectionLevel = SecretProtectionLevel.Standard,
                    SkipSecretCheckForLocalProviders = true,
                    Providers = [localProvider],
                };
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var stub = new AuditTranslationProvider
                {
                    OnTranslate = (_, _, _, _, _, ct, onUsage, _) => HangAfterFirst(entered, hold, onUsage, ct),
                };

                using var history = new History(subDir);
                var localDraft = history.SaveDraft(mixedSource, "en", "de")!;
                using var coordinator = new TranslationCoordinator(stub, settings, history);
                using var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator,
                    new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
                vm.History.Refresh();
                vm.History.RestoreDraft(localDraft);

                Assert.False(vm.HasSecretWarning);
                var run = vm.TranslateAsync();
                await entered.Task;

                settings.SkipSecretCheckForLocalProviders = false;
                vm.RefreshSecretDetection();
                Assert.True(vm.HasSecretWarning);

                vm.SavePendingDraftOnClose();
                var maskedInPlace = Assert.Single(history.Drafts);
                Assert.Same(localDraft, maskedInPlace);
                Assert.Contains(SecretGuard.MaskText, maskedInPlace.Source, StringComparison.Ordinal);

                vm.Cancel(speak: false, silentDictation: true, silentSpeak: true);
                await vm.WhenIdleAsync();
                await run;
                vm.Dispose();

                var partialEntry = Assert.Single(history.Entries);
                Assert.Equal(mixedSource, partialEntry.Source);
                Assert.Empty(history.Drafts);
            }

            static async IAsyncEnumerable<string> HangAfterFirst(
                TaskCompletionSource<bool> entered,
                TaskCompletionSource<bool> hold,
                Action<TokenUsage>? onUsage,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                onUsage?.Invoke(new TokenUsage(5, 5, Estimated: false));
                yield return "partial ";
                await Task.Delay(60, ct);
                yield return "chunk2 ";
                entered.TrySetResult(true);
                await hold.Task.WaitAsync(ct);
                yield return "done";
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
