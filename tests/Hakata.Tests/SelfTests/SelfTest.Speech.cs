using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.SoundFile;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    /// <summary>Cancel during a speak render (the profile-swap path): the in-flight request is dropped, no clip
    /// reaches the player, the command reports the cancelled status, and the coordinator goes idle.</summary>
    [Fact]
    public async Task SpeakCancelDropsInFlightRender()
    {
        var prefix = LocalPrefix();
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try { _ = await listener.GetContextAsync(); } // never answered: the render hangs until Cancel
                catch { return; }
            }
        }, TestContext.Current.CancellationToken);

        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SoundUrl = prefix + "hold/audio/speech",
        };
        var history = new History(dir);
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var player = new FakePlayer();
        var vm = new TranslateViewModel(new SettingsService(settings), history,
            new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), player);
        try
        {
            vm.OutputText = "Hallo world";
            var speaking = vm.Speak.ToggleCommand.ExecuteAsync(null);
            await Task.Delay(200, TestContext.Current.CancellationToken); // the mock holds the answer, so the render is in flight
            vm.Speak.Cancel();
            await WithTimeout(speaking, "speak cancel: the command returns after Cancel");
            Assert.True(!player.IsPlaying && player.LastClip is null,
                "speak cancel: a cancelled render never reaches the player");
            Assert.True(vm.Status == "Playback stopped" && !vm.Speak.IsSpeaking,
                $"speak cancel: the command reports the cancelled status ('{vm.Status}')");
            Assert.True(vm.WhenIdleAsync().IsCompleted, "speak cancel: the coordinator is idle once the render is dropped");

            // the same through TranslateViewModel.Cancel(), the path a profile swap takes
            var speaking2 = vm.Speak.ToggleCommand.ExecuteAsync(null);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            vm.Cancel();
            await WithTimeout(speaking2, "speak cancel: vm.Cancel returns after the render is dropped");
            Assert.True(!player.IsPlaying && vm.Status == "Playback stopped" && !vm.Speak.IsSpeaking,
                $"speak cancel: vm.Cancel() reaches the speak render too ('{vm.Status}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Issue #0057: a failed catalog fetch must not cache its null forever - the next call retries.</summary>
    [Fact]
    public async Task SpeechCatalogRetry()
    {
        var catalogGets = 0;
        using var http = new HttpClient(new CatalogRetryHandler(() => ++catalogGets));
        var provider = new OpenAiCompatibleProvider(http, new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", Model = "mock" }], SpeechModel = "whisper-1" });
        var wav = Wav.FromPcm(new byte[3200], 16000, 1, 16); // one second of audio
        var cost1 = 0.0;
        await provider.TranscribeAsync(wav, TestContext.Current.CancellationToken, c => cost1 = c);
        var cost2 = 0.0;
        await provider.TranscribeAsync(wav, TestContext.Current.CancellationToken, c => cost2 = c);
        Assert.True(catalogGets == 2, $"speech retry: a failed catalog fetch is re-fetched on the next call (got {catalogGets} gets)");
        Assert.True(cost1 == 0, $"speech retry: the failed fetch prices as free ({cost1})");
        Assert.True(Math.Abs(cost2 - 0.01) < 1e-9, $"speech retry: the retried fetch prices from the catalog ({cost2})");
    }

    sealed class CatalogRetryHandler(Func<int> nextCatalogGet) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                // the first catalog read fails the way a dropped connection does; later ones publish a price
                if (nextCatalogGet() == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"models\":[{\"id\":\"whisper-1\",\"pricing\":{\"billing_unit\":\"per_minute\",\"price_per_minute\":6}}]}", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"text\":\"hallo\"}", Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void SpeechUrls()
    {
        Assert.True(ProviderUrls.AudioUrl("https://api.openai.com/v1") == "https://api.openai.com/v1/audio/transcriptions",
            "speech url: /v1 base");
        Assert.True(ProviderUrls.AudioUrl("http://localhost:8000") == "http://localhost:8000/v1/audio/transcriptions",
            "speech url: bare base gets /v1");
        Assert.True(ProviderUrls.AudioUrl("https://gw/v1/proxy") == "https://gw/v1/proxy/audio/transcriptions",
            "speech url: pathed base keeps its path");
        Assert.True(ProviderUrls.AudioUrl("https://api.vendor.example/v3/compat") == "https://api.vendor.example/v3/audio/transcriptions",
            "speech url: a /compat chat mirror drops that segment, the audio route sits on the native base");
        Assert.True(ProviderUrls.AudioModelsUrl("https://api.vendor.example/v3/compat") == "https://api.vendor.example/v3/audio/models",
            "speech models url: the audio catalog sits beside the transcription route");
        Assert.True(ProviderUrls.AudioModelsUrl("http://localhost:8000") == "http://localhost:8000/v1/audio/models",
            "speech models url: bare base gets /v1");
        Assert.True(ProviderUrls.AudioUrl("https://openrouter.ai/api/v1") == "https://openrouter.ai/api/v1/audio/transcriptions",
            "speech url: openrouter keeps its own path");
        Assert.True(ProviderUrls.AudioUrl("https://api.groq.com/openai/v1") == "https://api.groq.com/openai/v1/audio/transcriptions",
            "speech url: groq's nested /v1 doubles up like its chat route");
        Assert.True(new AppSettings().EffectiveSpeechModel == "", "speech model: empty field stays empty (provider default)");
        Assert.True(new AppSettings { SpeechModel = " whisper-large-v3 " }.EffectiveSpeechModel == "whisper-large-v3",
            "speech model: a typed id is trimmed and sent as is");

        Assert.True(ProviderUrls.SpeakUrl("https://api.openai.com/v1") == "https://api.openai.com/v1/audio/speech",
            "sound url: /v1 base");
        Assert.True(ProviderUrls.SpeakUrl("http://localhost:8000") == "http://localhost:8000/v1/audio/speech",
            "sound url: bare base gets /v1");
        Assert.True(ProviderUrls.SpeakUrl("https://api.vendor.example/v3/compat") == "https://api.vendor.example/v3/audio/speech",
            "sound url: a /compat chat mirror drops that segment");
        Assert.True(ProviderUrls.AudioModelsUrl("https://api.vendor.example/v3/compat", "tts") ==
              "https://api.vendor.example/v3/audio/models?type=tts",
            "sound models url: the catalog filters by type");
        Assert.True(new AppSettings().EffectiveSoundModel == "" && new AppSettings().EffectiveSoundVoice == "",
            "sound model: empty fields stay empty (provider default)");
        Assert.True(new AppSettings { SoundModel = " gpt-4o-mini-tts ", SoundVoice = " nova " }.EffectiveSoundModel == "gpt-4o-mini-tts" &&
                    new AppSettings { SoundVoice = " nova " }.EffectiveSoundVoice == "nova",
            "sound model: a typed id and voice are trimmed and sent as is");

        var wav = Wav.FromPcm(new byte[8], 16000, 1, 16);
        Assert.True(wav.Length == Wav.HeaderBytes + 8, "wav: header plus payload");
        Assert.True(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wav, 8, 4) == "WAVE",
            "wav: RIFF/WAVE tags");
        Assert.True(BitConverter.ToInt32(wav, 24) == 16000 && BitConverter.ToInt16(wav, 34) == 16,
            "wav: sample rate and bit depth in the fmt chunk");
        Assert.True(Encoding.ASCII.GetString(wav, 36, 4) == "data" && BitConverter.ToInt32(wav, 40) == 8,
            "wav: data chunk declares the payload");
        Assert.True(Wav.FromPcm([], 16000, 1, 16).Length == Wav.HeaderBytes, "wav: an empty take is just the header");
    }

    /// <summary>A player that behaves like a device: Play blocks until Stop, as a real clip does.</summary>
    sealed class BlockingPlayer : ISpeechPlayer
    {
        readonly ManualResetEventSlim finished = new();

        public bool Stopped { get; private set; }

        public bool IsPlaying { get; private set; }

        public void Play(byte[] audio, string mimeType)
        {
            IsPlaying = true;
            finished.Wait(TimeSpan.FromSeconds(20));
            IsPlaying = false;
        }

        public void Stop()
        {
            Stopped = true;
            finished.Set();
        }

        public void Dispose() => Stop();
    }

    /// <summary>The mic button: record, upload to /audio/transcriptions, land the text in the source box.</summary>
    [Fact]
    public async Task DictationRoundTrip()
    {
        var prefix = LocalPrefix();
        string? seenBody = null;
        string? seenAuth = null;
        string? seenPath = null;


        using var listener = StartMock(prefix, async ctx =>
        {
            // the per-minute price lookup runs after the transcript; it is not the request under test
            if (ctx.Request.Url?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }
            var path = ctx.Request.Url?.AbsolutePath;
            // construction-time pricing probe, not the request under test
            if (path?.EndsWith("/models", StringComparison.Ordinal) == true)
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"mock\"}]}"));
                ctx.Response.Close();
                return;
            }
            seenAuth = ctx.Request.Headers["Authorization"];
            seenPath = path;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                seenBody = await sr.ReadToEndAsync();
            // this route mirrors a base64-only gateway: a file upload is the wrong content type for it
            var wantsBase64 = seenPath?.StartsWith("/base64/", StringComparison.Ordinal) == true;
            if (wantsBase64 && ctx.Request.ContentType?.StartsWith("multipart/", StringComparison.Ordinal) == true)
            {
                ctx.Response.StatusCode = 415;
                ctx.Response.Close();
                return;
            }
            // a route that answers the transcript as plain text instead of a JSON envelope
            if (seenPath?.StartsWith("/raw/", StringComparison.Ordinal) == true)
            {
                ctx.Response.ContentType = "text/plain";
                try { await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("  Hallo rohe Welt  ")); }
                catch (Exception) { /* the client hung up */ }
                ctx.Response.Close();
                return;
            }
            // a route that answers slowly, so a cancel can be pressed while the upload is in flight
            if (seenPath?.StartsWith("/slow/", StringComparison.Ordinal) == true) await Task.Delay(800);
            ctx.Response.ContentType = "application/json";
            try { await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"text\":\"Hallo Welt\"}")); }
            catch (Exception) { /* the client hung up: the cancel case, not a failure */ }
            ctx.Response.Close();
        }, "dictation: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SpeechModel = "whisper-large-v3",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var vm = NewTranslateVm(settings, dir, http);
        try
        {
            vm.InputText = "Schon getippt:";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(vm.Dictation.IsRecording && vm.Dictation.MicLabel == "Stop", "dictation: the first press starts recording");
            vm.Dictation.TickRecording();
            Assert.True(vm.Status.StartsWith("Recording - 0:0", StringComparison.Ordinal) &&
                        vm.Status.EndsWith("- click mic to stop and transcribe", StringComparison.Ordinal),
                $"dictation: the status line counts the take up ('{vm.Status}')");
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(!vm.Dictation.IsRecording, "dictation: the second press stops recording");
            Assert.True(vm.InputText == "Schon getippt: Hallo Welt", $"dictation: the transcript extends the source box ('{vm.InputText}')");
            Assert.True(seenPath == "/v1/audio/transcriptions", $"dictation: posted to the transcriptions endpoint ({seenPath})");
            Assert.True(seenAuth == "Bearer test-key", "dictation: the provider key is used");
            Assert.True(seenBody?.Contains("whisper-large-v3") == true, "dictation: the selected speech model is sent");
            Assert.True(seenBody?.Contains("speech.wav") == true && seenBody?.Contains("audio/wav") == true,
                "dictation: the recording is a WAV upload");

            vm.InputText = "";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(vm.InputText == "Hallo Welt", "dictation: an empty source box takes the transcript alone");

            // an empty speech model omits "model" so the provider uses its own default
            settings.SpeechModel = "";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(seenBody?.Contains("name=\"model\"") == false,
                $"dictation: empty model omits the model part ({seenBody})");
            settings.SpeechModel = "whisper-large-v3";

            // a chat-only base URL (gateway /v3/compat, OpenRouter, Ollama) has no transcription route
            settings.SpeechUrl = prefix + "stt/audio/transcriptions";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(seenPath == "/stt/audio/transcriptions", $"dictation: an explicit transcription URL wins over the guess ({seenPath})");

            // a gateway that wants base64 in a JSON body answers the multipart upload with 415
            settings.Providers[0].BaseUrl = prefix + "base64";
            settings.SpeechUrl = "";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(seenPath == "/base64/audio/transcriptions", $"dictation: the fallback keeps the derived route ({seenPath})");
            Assert.True(seenBody?.Contains("data:audio/wav;base64,") == true,
                "dictation: a 415 answer is retried with base64 audio in a JSON body");

            var settingsVm = new SettingsViewModel(new SettingsService(settings), http);
            Assert.True(settingsVm.SpeechUrlHint.Contains(prefix + "base64/audio/transcriptions"),
                "speech settings: the hint names the derived endpoint so the guess is never invisible");
            Assert.True(settingsVm.SpeechUrl == settings.SpeechUrl, "speech settings: the override loads back into the field");

            // Esc during an upload drops it: the transcript must not land after the box was cleared
            vm.InputText = "";
            settings.Providers[0].BaseUrl = prefix + "slow";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            var upload = vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await Task.Delay(150, TestContext.Current.CancellationToken);
            vm.Cancel();
            await upload;
            Assert.True(vm.InputText == "" && vm.Status == "Transcription cancelled",
                $"dictation: a cancelled upload leaves the box alone ('{vm.InputText}' / '{vm.Status}')");

            // a provider that answers the transcript as plain text: the body is the transcript
            settings.SpeechUrl = prefix + "raw/audio/transcriptions";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(vm.InputText == "Hallo rohe Welt", $"dictation: a plain-text answer is the transcript ('{vm.InputText}')");
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>The sound button: post the translation to /audio/speech, hand the audio to the player.</summary>
    [Fact]
    public async Task SpeakRoundTrip()
    {
        var prefix = LocalPrefix();
        string? seenBody = null;
        string? seenAuth = null;
        string? seenPath = null;
        var clip = Encoding.ASCII.GetBytes("ID3-fake-mp3-payload");
        var speechPosts = new int[1];
        var wavClip = Wav.FromPcm(new byte[64], 16000, 1, 16);


        using var listener = StartMock(prefix, async ctx =>
        {
            // the per-character price lookup runs after the clip; it is not the request under test
            if (ctx.Request.Url?.AbsolutePath.EndsWith("/audio/models", StringComparison.Ordinal) == true)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }
            var path = ctx.Request.Url?.AbsolutePath;
            // the view model prices itself from /models on construction (and again after a run);
            // answer that probe without letting it overwrite the recorded request under test
            if (path?.EndsWith("/models", StringComparison.Ordinal) == true)
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"mock\"}]}"));
                ctx.Response.Close();
                return;
            }
            seenAuth = ctx.Request.Headers["Authorization"];
            seenPath = path;
            if (path?.EndsWith("/audio/speech", StringComparison.Ordinal) == true) speechPosts[0]++;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                seenBody = await sr.ReadToEndAsync();
            // a chat-only gateway answers the speech route with JSON instead of audio
            if (seenPath?.StartsWith("/chatty/", StringComparison.Ordinal) == true)
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"no speech route here\"}}"));
                ctx.Response.Close();
                return;
            }
            // a slow render, so the Stop can arrive while the provider is still working
            if (seenPath?.StartsWith("/slow/", StringComparison.Ordinal) == true)
            {
                await Task.Delay(600);
                try
                {
                    ctx.Response.ContentType = "audio/mpeg";
                    await ctx.Response.OutputStream.WriteAsync(clip);
                }
                catch (Exception) { /* the client gave up on the clip */ }
                ctx.Response.Close();
                return;
            }
            // a connection that drops mid-body: headers promise 1000 bytes, 10 arrive
            if (seenPath?.StartsWith("/short/", StringComparison.Ordinal) == true)
            {
                try
                {
                    ctx.Response.ContentLength64 = 1000;
                    await ctx.Response.OutputStream.WriteAsync(clip, 0, 10);
                    // Abort, not Close: a reset reaches the client's in-flight read at once on
                    // every OS; a plain Close can leave a Windows client waiting for the rest
                    // of the declared body until the read deadline
                    ctx.Response.Abort();
                }
                catch (Exception) { /* aborting short of the declared length may throw here */ }
                return;
            }
            // the native surface hands the audio back in a JSON envelope instead of raw bytes
            if (seenPath?.StartsWith("/native/", StringComparison.Ordinal) == true)
            {
                ctx.Response.ContentType = "application/json";
                var envelope = "{\"id\":\"s1\",\"audio\":{\"b64_json\":\"" + Convert.ToBase64String(wavClip) +
                               "\",\"mime_type\":\"audio/wav\"}}";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(envelope));
                ctx.Response.Close();
                return;
            }
            ctx.Response.ContentType = "audio/mpeg";
            await ctx.Response.OutputStream.WriteAsync(clip);
            ctx.Response.Close();
        }, "sound: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SoundModel = "gpt-4o-mini-tts", SoundVoice = "nova",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        using var http = new HttpClient();
        var player = new FakePlayer();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var vm = new TranslateViewModel(new SettingsService(settings), history,
            new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), player);
        try
        {
            // nothing translated yet: the button explains itself instead of posting an empty input
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(vm.Status == "Translate first, then listen" && player.LastClip is null,
                $"sound: an empty translation is not spoken ('{vm.Status}')");

            vm.OutputText = "Hallo world";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(seenPath == "/v1/audio/speech", $"sound: posted to the speech endpoint ({seenPath})");
            Assert.True(seenAuth == "Bearer test-key", "sound: the provider key is used");
            Assert.True(seenBody?.Contains("gpt-4o-mini-tts") == true && seenBody?.Contains("\"nova\"") == true,
                $"sound: the selected model and voice are sent ({seenBody})");
            Assert.True(seenBody?.Contains("Hallo world") == true, "sound: the translation is the input");
            Assert.True(player.LastClip is { Length: > 0 } && player.LastClip!.SequenceEqual(clip) && player.LastMime == "audio/mpeg",
                "sound: the returned audio reaches the player with its type");
            Assert.True(!vm.Speak.IsSpeaking && vm.Status == "Playback finished", $"sound: playback ends and says so ('{vm.Status}')");

            // an empty voice omits "voice" and an empty model omits "model" so the provider uses its own defaults
            settings.SoundVoice = "";
            settings.SoundModel = "";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(seenBody?.Contains("\"voice\"") == false && seenBody?.Contains("\"model\"") == false,
                $"sound: empty model and voice omit those fields ({seenBody})");
            settings.SoundVoice = "nova";

            // a chat-only base URL has no speech route: the user can name the endpoint instead
            settings.SoundUrl = prefix + "native/audio/speech";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(seenPath == "/native/audio/speech", $"sound: an explicit speech URL wins over the guess ({seenPath})");
            Assert.True(player.LastClip is { Length: > 0 } && player.LastClip!.SequenceEqual(wavClip) && player.LastMime == "audio/wav",
                $"sound: a JSON envelope is unwrapped into real audio ({player.LastMime})");

            // a JSON body where audio belongs is an error, not a clip to play
            settings.SoundUrl = prefix + "chatty/audio/speech";
            player.LastClip = null;
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(vm.IsError && vm.Status.Contains("no speech route here") && player.LastClip is null,
                $"sound: a JSON answer is reported instead of played ('{vm.Status}')");

            // a body cut mid-transfer is an error, never playback; HttpListener resets the
            // connection here, so the reset wins over the declared-length message - the exact
            // "cut short" wording is checked at the helper level in BoundedResponses
            settings.SoundUrl = prefix + "short/audio/speech";
            player.LastClip = null;
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(vm.IsError && !vm.Status.Contains("Playback finished") && player.LastClip is null,
                $"sound: a body cut mid-transfer is refused ('{vm.Status}')");

            await SpeakCacheCases(prefix, clip, http, speechPosts);
            await StopStopsEverything(prefix, clip);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Rendered audio is kept on disk per history entry, and retention follows the history.</summary>
    static async Task SpeakCacheCases(string prefix, byte[] clip, HttpClient http, int[] speechPosts)
    {
        await WithTempHomeAsync(async home =>
        {
            // the cache lives under the app data folder
            var clips = Path.Combine(home, "sound-cache");
            int Files(string entryId) => Directory.Exists(clips) ? Directory.GetFiles(clips, entryId + "-*.audio").Length : 0;
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
                SoundModel = "m", SoundVoice = "v", CacheSound = true, SoundCacheEntries = 20,
            };
            var provider = new OpenAiCompatibleProvider(http, settings);
            var history = new History(home);
            var player = new FakePlayer();
            var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), player);

            // the clip belongs to the entry the sound button is speaking for
            var older = new HistoryEntry { Source = "Hallo world", Output = "Hallo world" };
            history.Add(older);
            vm.History.Current = older;
            vm.OutputText = older.Output;

            var before = speechPosts[0];
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == before + 1 && vm.Status == "Playback finished",
                $"sound cache: the first press renders and stores ('{vm.Status}')");
            Assert.True(Files(older.Id) == 1, $"sound cache: one clip for the entry ({Files(older.Id)})");

            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == before + 1, "sound cache: the second press sends no request");
            Assert.True(vm.Status == "Played from cache" && player.LastClip!.SequenceEqual(clip),
                $"sound cache: the stored clip is what plays ('{vm.Status}')");

            // export serves the cached clip without another request
            var exported = await vm.Speak.ClipForExportAsync();
            Assert.True(speechPosts[0] == before + 1 && exported is { } ex && ex.Audio.SequenceEqual(clip) && ex.MimeType.Length > 0,
                "export: the cached clip is exported without a new render");

            // Ctrl+click ignores the stored clip and renders again; the fresh one replaces it
            await vm.Speak.ForceToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == before + 2 && vm.Status == "Playback finished",
                $"sound cache: the force press renders again ('{vm.Status}')");
            Assert.True(Files(older.Id) == 1, $"sound cache: the re-render replaces the stored clip ({Files(older.Id)})");

            // another voice, another text: more clips of the same entry
            settings.SoundVoice = "w";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == before + 3 && Files(older.Id) == 2,
                "sound cache: a different voice renders its own clip");
            vm.OutputText = "Ganz andere Worte";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == before + 4 && Files(older.Id) == 3, "sound cache: new text renders again");

            // retention: the limit counts history entries, newest first
            settings.SoundCacheEntries = 1;
            var newest = new HistoryEntry { Source = "Hallo world", Output = "Hallo world" };
            history.Add(newest); // adding raises Changed, so the policy applies without a press
            Assert.True(Files(older.Id) == 0, $"sound cache: an entry past the limit loses its audio ({Files(older.Id)})");
            vm.History.Current = newest;
            vm.OutputText = newest.Output;
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(Files(newest.Id) == 1, $"sound cache: the newest entry keeps its audio ({Files(newest.Id)})");

            // a favorite keeps its audio however old it is, even with the limit at zero
            settings.SoundCacheEntries = 0;
            older.Favorite = true;
            history.Save(); // raises Changed
            Assert.True(Files(newest.Id) == 0, "sound cache: limit zero drops a non-favorite entry");
            vm.History.Current = older;
            vm.OutputText = older.Output;
            settings.SoundVoice = "v";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(Files(older.Id) == 1, $"sound cache: a favorite keeps its audio ({Files(older.Id)})");
            Assert.True(Files(newest.Id) == 0, "sound cache: the non-favorite stays out");

            // clearing the history clears the audio with it
            history.Clear();
            Assert.True(Files(older.Id) == 0 && Files(newest.Id) == 0, "sound cache: clearing the history removes the audio");

            // the switch off means always fresh audio and nothing stored
            settings.CacheSound = false;
            vm.History.Current = older;
            var rendered = speechPosts[0];
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(speechPosts[0] == rendered + 1 && vm.Status == "Playback finished" && Files(older.Id) == 0,
                "sound cache: switched off, the same text is rendered again and nothing is kept");
        });
    }

    /// <summary>Speech is billed like the translation: the provider's own number first, its published rate second.</summary>
    [Fact]
    public async Task SpeechCostCases()
    {
        var prefix = LocalPrefix();
        var clip = Encoding.ASCII.GetBytes("ID3-fake-mp3-payload");


        using var listener = StartMock(prefix, async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            var tts = ctx.Request.Url?.Query.Contains("type=tts", StringComparison.Ordinal) == true;
            string body;
            if (path.StartsWith("/manual/", StringComparison.Ordinal))
            {
                // a provider that publishes no audio catalog at all: only the manual fields price it
                if (path.EndsWith("/audio/models", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }
                if (path.EndsWith("/audio/speech", StringComparison.Ordinal))
                {
                    ctx.Response.ContentType = "audio/mpeg";
                    await ctx.Response.OutputStream.WriteAsync(clip);
                    ctx.Response.Close();
                    return;
                }
                body = "{\"text\":\"hallo\"}";
            }
            else if (path.EndsWith("/audio/models", StringComparison.Ordinal))
                // a speech catalog that publishes its own flat prices
                body = tts
                    ? "{\"models\":[{\"id\":\"tts-model\",\"pricing\":{\"billing_unit\":\"per_m_chars\",\"price_per_m_chars\":22}}]}"
                    : "{\"models\":[{\"id\":\"stt-model\",\"pricing\":{\"billing_unit\":\"per_minute\",\"price_per_minute\":6}}]}";
            else if (path.StartsWith("/costedstt/", StringComparison.Ordinal))
                body = "{\"text\":\"hallo\",\"usage\":{\"cost\":0.004,\"seconds\":1}}";
            else if (path.EndsWith("/audio/transcriptions", StringComparison.Ordinal))
                body = "{\"text\":\"hallo\"}"; // a provider that bills but says nothing
            else if (path.StartsWith("/costed/", StringComparison.Ordinal))
                body = "{\"audio\":{\"b64_json\":\"" + Convert.ToBase64String(clip) +
                       "\",\"mime_type\":\"audio/mpeg\"},\"usage\":{\"characters\":12,\"cost\":0.005}}";
            else if (path.EndsWith("/audio/speech", StringComparison.Ordinal))
            {
                ctx.Response.ContentType = "audio/mpeg";
                await ctx.Response.OutputStream.WriteAsync(clip);
                ctx.Response.Close();
                return;
            }
            else body = "{\"data\":[{\"id\":\"mock\"}]}";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
            ctx.Response.Close();
        }, "speech cost: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SpeechModel = "stt-model", SoundModel = "tts-model", SoundVoice = "v", CacheSound = false,
        };
        await WithTempHomeAsync(async home =>
        {
            var history = new History(home);
            using var http = new HttpClient();
            // manual prices are set from the start and must lose to the reported costs and catalog rates below
            settings.SpeechPricePerMinute = 60;
            settings.SoundPricePerMChars = 44;
            var provider = new OpenAiCompatibleProvider(http, settings);
            var coordinator = new TranslationCoordinator(provider, settings, history);
            var vm = new TranslateViewModel(new SettingsService(settings), history, coordinator, provider,
                new FakeRecorder(), new FakePlayer());

            var entry = new HistoryEntry { Source = "Hallo world", Output = "Hallo world" };
            history.Add(entry);
            vm.History.Current = entry;
            vm.OutputText = entry.Output;

            // the provider's own number wins
            settings.SoundUrl = prefix + "costed/audio/speech";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            Assert.True(Math.Abs(entry.Cost - 0.005) < 1e-9, $"speech cost: the reported render cost lands on the entry ({entry.Cost})");
            Assert.True(vm.History.SpendLabel.Contains("0.0050"), $"speech cost: the spend label counts it ('{vm.History.SpendLabel}')");
            // #0033 core regression: speech cost is visible in the footer, straight from the entry
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains("~$0.0050"),
                $"speech cost: the footer shows the entry's grown cost ('{vm.Usage.UsageLabel}')");

            // no usage in the response: the published per-character price decides
            settings.SoundUrl = prefix + "priced/audio/speech";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            var expected = entry.Output.Length / 1_000_000d * 22;
            Assert.True(Math.Abs(entry.Cost - (0.005 + expected)) < 1e-9,
                $"speech cost: an unpublished render is priced from the catalog ({entry.Cost:0.000000} vs {0.005 + expected:0.000000})");
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel,
                $"speech cost: the footer follows the entry after the catalog-priced render ('{vm.Usage.UsageLabel}')");

            // dictation: no usage in the answer, so seconds × the published per-minute price
            settings.SpeechUrl = "";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            var dictated = 0.005 + expected + Wav.Seconds(Wav.FromPcm(new byte[3200], 16000, 1, 16)) / 60d * 6;
            Assert.True(Math.Abs(entry.Cost - dictated) < 1e-9, $"speech cost: dictation adds its minutes ({entry.Cost:0.000000})");
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel,
                $"speech cost: the footer follows the entry after dictation ('{vm.Usage.UsageLabel}')");

            // a reported transcription cost beats the published rate
            settings.SpeechUrl = prefix + "costedstt/audio/transcriptions";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(Math.Abs(entry.Cost - (dictated + 0.004)) < 1e-9,
                $"speech cost: a reported transcription cost wins ({entry.Cost:0.000000})");
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel && vm.Usage.UsageLabel.Contains(Pricing.CostLabel(dictated + 0.004)),
                $"speech cost: the footer carries the reported transcription cost ('{vm.Usage.UsageLabel}')");

            // a provider with no catalog and no reported cost: the manual settings fields price it
            settings.SpeechPricePerMinute = 12;
            settings.SoundPricePerMChars = 30;
            settings.Providers[0].BaseUrl = prefix + "manual/v1";
            settings.SoundUrl = prefix + "manual/audio/speech";
            await vm.Speak.ToggleCommand.ExecuteAsync(null);
            var manualTts = entry.Output.Length / 1_000_000d * 30;
            Assert.True(Math.Abs(entry.Cost - (dictated + 0.004 + manualTts)) < 1e-9,
                $"speech cost: an unpublished render falls back to the manual per-M-chars price ({entry.Cost:0.000000})");
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel,
                $"speech cost: the footer follows the entry after the manual-priced render ('{vm.Usage.UsageLabel}')");
            settings.SpeechUrl = prefix + "manual/audio/transcriptions";
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            await vm.Dictation.ToggleMicCommand.ExecuteAsync(null);
            var manualStt = Wav.Seconds(Wav.FromPcm(new byte[3200], 16000, 1, 16)) / 60d * 12;
            Assert.True(Math.Abs(entry.Cost - (dictated + 0.004 + manualTts + manualStt)) < 1e-9,
                $"speech cost: dictation without a catalog falls back to the manual per-minute price ({entry.Cost:0.000000})");
            Assert.True(vm.Usage.UsageLabel == entry.UsageLabel,
                $"speech cost: the footer follows the entry after the manual-priced dictation ('{vm.Usage.UsageLabel}')");

            // with no entry to sit on, the amount rides the next one
            vm.History.Current = null;
            coordinator.AddPendingCost(0.25);
            var next = coordinator.Commit("a", "b", "en", "de");
            Assert.True(Math.Abs(next.Cost - 0.25) < 1e-9, $"speech cost: an entryless cost rides the next entry ({next.Cost})");
        });
    }

    /// <summary>Stop is the same button's second press: it must reach a playing clip and a running render.</summary>
    static async Task StopStopsEverything(string prefix, byte[] clip)
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SoundModel = "m", SoundVoice = "v",
        };
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        using var http = new HttpClient();
        var provider = new OpenAiCompatibleProvider(http, settings);
        var blocker = new BlockingPlayer();
        var sharedHistory = new History(dir);
        var vm = new TranslateViewModel(new SettingsService(settings), sharedHistory,
            new TranslationCoordinator(provider, settings, sharedHistory), provider, new FakeRecorder(), blocker);
        try
        {
            vm.OutputText = "Hallo world";
            var playing = vm.Speak.ToggleCommand.ExecuteAsync(null);
            for (var i = 0; i < 100 && !blocker.IsPlaying; i++) await Task.Delay(50);
            Assert.True(blocker.IsPlaying && vm.Speak.IsSpeaking, "sound stop: a clip is playing before the second press");
            Assert.True(vm.Speak.ToggleCommand.CanExecute(null), "sound stop: the running press leaves the button clickable");

            await vm.Speak.ToggleCommand.ExecuteAsync(null); // the Stop press
            await playing;
            Assert.True(blocker.Stopped && !blocker.IsPlaying, "sound stop: the playing clip stops");
            Assert.True(!vm.Speak.IsSpeaking && vm.Status == "Playback stopped", $"sound stop: the button returns to Listen ('{vm.Status}')");

            // the same press during the render: the request is dropped and no clip is played
            var silent = new BlockingPlayer();
            settings.SoundUrl = prefix + "slow/audio/speech";
            settings.Providers[0].BaseUrl = prefix + "v1";
            var renderHistory = new History(dir + "b");
            var renderVm = new TranslateViewModel(new SettingsService(settings), renderHistory,
                new TranslationCoordinator(provider, settings, renderHistory), provider, new FakeRecorder(), silent);
            renderVm.OutputText = "Hallo world";
            var rendering = renderVm.Speak.ToggleCommand.ExecuteAsync(null);
            await Task.Delay(200); // the mock holds the answer for 600ms
            Assert.True(!silent.IsPlaying && renderVm.Speak.SoundLabel == "Stop", "sound stop: the render phase shows Stop too");
            await renderVm.Speak.ToggleCommand.ExecuteAsync(null);
            await rendering;
            Assert.True(!silent.IsPlaying && renderVm.Status == "Playback stopped" && !renderVm.IsError,
                $"sound stop: a render in flight is dropped, not played ('{renderVm.Status}')");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
            try { Directory.Delete(dir + "b", true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// A render's cost is billed to the entry that was current when the render started, not to whichever
    /// entry the panel shows when the answer finally arrives.
/// </summary>
    [Fact]
    public async Task SpeechCostHitsCapturedEntry()
    {
        var prefix = LocalPrefix();
        var clip = Encoding.ASCII.GetBytes("ID3-fake-mp3-payload");


        // the render is held back so the selection switch lands while it is in flight
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = StartMock(prefix, async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            var tts = ctx.Request.Url?.Query.Contains("type=tts", StringComparison.Ordinal) == true;
            string body;
            if (path.EndsWith("/audio/models", StringComparison.Ordinal))
                body = tts
                    ? "{\"models\":[{\"id\":\"tts-model\",\"pricing\":{\"billing_unit\":\"per_m_chars\",\"price_per_m_chars\":22}}]}"
                    : "{\"models\":[{\"id\":\"stt-model\",\"pricing\":{\"billing_unit\":\"per_minute\",\"price_per_minute\":6}}]}";
            else if (path.StartsWith("/slow/", StringComparison.Ordinal))
            {
                renderStarted.TrySetResult();
                await gate.Task;
                ctx.Response.ContentType = "audio/mpeg";
                await ctx.Response.OutputStream.WriteAsync(clip);
                ctx.Response.Close();
                return;
            }
            else body = "{\"data\":[{\"id\":\"mock\"}]}";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
            ctx.Response.Close();
        }, "speech cost: mock server start: ");
        if (listener is null) return;

        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = prefix + "v1", ApiKey = "test-key", Model = "mock" }],
            SoundModel = "tts-model", SoundVoice = "v", CacheSound = false,
            SoundUrl = prefix + "slow/audio/speech",
        };
        await WithTempHomeAsync(async home =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            var history = new History(dir);
            var e1 = new HistoryEntry { Source = "Hallo", Output = "Hello", From = "en", To = "de" };
            var e2 = new HistoryEntry { Source = "Tag", Output = "Day", From = "en", To = "de" };
            history.Add(e1);
            history.Add(e2);
            using var http = new HttpClient();
            var vm = NewTranslateVm(settings, dir, http, history);
            try
            {
                vm.History.Current = e1;
                vm.OutputText = e1.Output;
                var speaking = vm.Speak.ToggleCommand.ExecuteAsync(null);
                for (var i = 0; i < 100 && !renderStarted.Task.IsCompleted; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                Assert.True(renderStarted.Task.IsCompleted, "speech cost: the render is in flight before the switch");

                vm.History.SelectedEntry = e2; // the panel moves to e2 while the render for e1 runs
                gate.TrySetResult();
                await speaking;
                Assert.True(e1.Cost > 0, $"speech cost: the captured entry carries the render's cost ({e1.Cost})");
                Assert.True(e2.Cost == 0, $"speech cost: the entry selected mid-render stays free ({e2.Cost})");
            }
            finally
            {
                listener.Stop();
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        });
    }

    /// <summary>The clip the player decodes itself: whichever backend the OS gets - Media Foundation/ACM
    /// on Windows, libsndfile elsewhere - must read back the WAV the recorder wrote. Skipped out loud when
    /// the native library is absent, because that is a deployment fact, not an app bug.</summary>
    [Fact]
    public async Task AudioDecodeRoundTrip()
    {
        // exactly what the recorder produces: 16 kHz mono 16-bit PCM, 3200 bytes = 100 ms
        var wav = Wav.FromPcm(new byte[3200], MicrophoneRecorder.SampleRate, 1, 16);
        var path = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n") + ".wav");
        try
        {
            File.WriteAllBytes(path, wav);
            WaveStream reader = null!;
            try { reader = SpeechPlayer.OpenAudio(path); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException)
            {
                Assert.Skip("audio decode: no native decoder on this machine (" + e.GetType().Name + ")");
            }
            using (reader)
            {
                // pinning the choice, not just the result: on Windows a WAV decodes with either backend
                Assert.True(OperatingSystem.IsWindows() ? reader is AudioFileReader : reader is SoundFileReader,
                    $"audio decode: the {(OperatingSystem.IsWindows() ? "Windows" : "Linux")} decoder is the one in use ({reader.GetType().Name})");
                Assert.True(reader.WaveFormat.SampleRate == MicrophoneRecorder.SampleRate && reader.WaveFormat.Channels == 1,
                    $"audio decode: the clip reads back as 16 kHz mono (got {reader.WaveFormat.SampleRate} Hz, {reader.WaveFormat.Channels} ch)");
                Assert.True(Math.Abs(reader.TotalTime.TotalSeconds - 0.1) < 0.01,
                    $"audio decode: the clip's length survives the round trip ({reader.TotalTime.TotalSeconds:0.###} s)");
            }
            return;
        }
        finally
        {
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    /// <summary>ClipForExportAsync catches provider errors and surfaces them on the status bar instead of
    /// letting them escape to SafeUi.Guard.</summary>
    [Fact]
    public async Task SpeakExportErrorReportsToUi()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://stub/v1", ApiKey = "test-key", Model = "mock" }],
        };
        var history = new History(dir);
        using var http = new HttpClient(new FailingHttpHandler(HttpStatusCode.InternalServerError, "tts boom"));
        var provider = new OpenAiCompatibleProvider(http, settings);
        var vm = new TranslateViewModel(new SettingsService(settings), history,
            new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());
        try
        {
            vm.OutputText = "Hallo";
            var clip = await vm.Speak.ClipForExportAsync();
            Assert.True(clip is null, "speak export error: returns null on provider failure");
            Assert.True(vm.IsError, "speak export error: sets IsError");
            Assert.True(!string.IsNullOrEmpty(vm.Status), "speak export error: sets Status");
            Assert.True(!string.IsNullOrEmpty(vm.StatusDetail), "speak export error: sets StatusDetail");
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    /// <summary>Zero-byte TTS audio responses must throw instead of poisoning the sound cache.</summary>
    [Fact]
    public async Task SpeakRejectsEmptyAudio()
    {
        var settings = new AppSettings
        {
            Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "test-key", Model = "mock" }],
        };
        using var rawHttp = new HttpClient(new EmptyAudioHandler("audio/mpeg", []));
        var rawProvider = new OpenAiCompatibleProvider(rawHttp, settings);
        await Assert.ThrowsAsync<HttpRequestException>(() => rawProvider.SpeakAsync("Hallo", CancellationToken.None));

        using var jsonHttp = new HttpClient(new EmptyAudioHandler("application/json",
            Encoding.UTF8.GetBytes("{\"b64_json\":\"\"}")));
        var jsonProvider = new OpenAiCompatibleProvider(jsonHttp, settings);
        await Assert.ThrowsAsync<HttpRequestException>(() => jsonProvider.SpeakAsync("Hallo", CancellationToken.None));
    }

    [Fact]
    public async Task SpeechOverridesAndChunkedDeadlineAndExtensionCase()
    {
        Assert.Equal(".wav", SpeechPlayer.Extension("AUDIO/WAV"));
        Assert.Equal(".aiff", SpeechPlayer.Extension(" Audio/X-Aiff "));
        Assert.Equal(".mp3", SpeechPlayer.Extension("audio/mpeg"));

        // Lazy fallback allows an override URL when route BaseUrl is empty, and invalid override throws HttpRequestException.
        Assert.Equal("https://tts.example.com/speak",
            ProviderUrls.OrOverride("https://tts.example.com/speak?token=abc", () => ProviderUrls.SpeakUrl("")));
        Assert.Throws<HttpRequestException>(() =>
            ProviderUrls.OrOverride("relative/path", () => "https://fallback.example.com"));

        // Chunked response (no Content-Length) timing out on BodyDeadline throws HttpRequestException, not OperationCanceledException.
        var stalledContent = new StalledStreamContent();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            ProviderHttp.ReadUpToAsync(stalledContent, ProviderHttp.MaxBody, strict: true,
                TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(40)));

        // Disposing SpeechPlayer prevents subsequent Play() from running.
        using var player = new SpeechPlayer(new AppSettings());
        player.Dispose();
        player.Play([1, 2, 3], "audio/mpeg");
        Assert.False(player.IsPlaying);
    }

    sealed class StalledStreamContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StalledStream());
    }

    sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    sealed class EmptyAudioHandler(string mediaType, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            res.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return Task.FromResult(res);
        }
    }

    sealed class BlockingSpeechPlayer : ISpeechPlayer
    {
        readonly ManualResetEventSlim stopped = new(false);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls;
        public bool IsPlaying { get; private set; }

        public void Play(byte[] audio, string mimeType)
        {
            IsPlaying = true;
            Started.TrySetResult();
            stopped.Wait(TimeSpan.FromSeconds(5));
            IsPlaying = false;
        }

        public void Stop()
        {
            Interlocked.Increment(ref StopCalls);
            stopped.Set();
        }

        public void Dispose()
        {
            Stop();
            stopped.Dispose();
        }
    }

    [Fact]
    public async Task SpeakViewModelDisposeStopsActivePlaybackAndQuickTranslateCancelStopsSpeak()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-speak-dispose-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = "k", Model = "m" }],
                CacheSound = false,
            };
            using var service = new SettingsService(settings);
            using var history = new History(dir);
            using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, history);
            var player = new BlockingSpeechPlayer();
            var speech = new StubSpeech();

            using (var vm = new QuickTranslateViewModel(service, coordinator, history, speech, player))
            {
                vm.OutputText = "Hello world";
                var closeCount = 0;
                vm.CloseRequested += (_, _) => closeCount++;

                var playTask = vm.Speak!.ToggleCommand.ExecuteAsync(null);
                await player.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.True(vm.Speak.IsSpeaking);

                // First Cancel stops active speech instead of closing the popup.
                vm.CancelCommand.Execute(null);
                await playTask;
                Assert.True(player.StopCalls >= 1);
                Assert.Equal(0, closeCount);

                // Second Cancel closes when idle.
                vm.CancelCommand.Execute(null);
                Assert.Equal(1, closeCount);
            }

            // Disposing SpeakViewModel directly while playing must also stop the player.
            var player2 = new BlockingSpeechPlayer();
            var speakVm = new SpeakViewModel(speech, settings, player2, history, () => null, () => "Hello", _ => { }, _ => { }, (_, _) => { }, coordinator);
            var task2 = speakVm.ToggleCommand.ExecuteAsync(null);
            await player2.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            speakVm.Dispose();
            await task2;
            Assert.True(player2.StopCalls >= 1);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WavSecondsWalksNonCanonicalChunksAndGuardAllowsUnpaddedOddTrailingChunk()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            // JUNK (8) + fmt (16) + data (32000 = 1s at 16kHz 16-bit mono) + unpadded odd INFO (5 bytes, no trailing pad)
            uint riffSize = 4 + (8 + 8) + (8 + 16) + (8 + 32000) + (8 + 5);
            w.Write("RIFF"u8); w.Write(riffSize); w.Write("WAVE"u8);
            w.Write("JUNK"u8); w.Write(8u); w.Write(new byte[8]);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write("data"u8); w.Write(32000u); w.Write(new byte[32000]);
            w.Write("INFO"u8); w.Write(5u); w.Write("hello"u8);
        }
        var bytes = ms.ToArray();
        SpeechPlayer.ThrowIfHostileWav(bytes, bytes.Length);
        Assert.Equal(1.0, Wav.Seconds(bytes), 3);
    }

    sealed class NonEmptyRecorder : IAudioRecorder
    {
        public int StartCalls { get; private set; }
        public bool IsRecording { get; private set; }
        public void Start() { StartCalls++; IsRecording = true; }
        public byte[] Stop()
        {
            IsRecording = false;
            return new byte[Wav.HeaderBytes + 64];
        }
        public void Dispose() => IsRecording = false;
    }

    sealed class CancellableTranscribeProvider(TaskCompletionSource started, Action<CancellationToken> onToken) : ISpeechProvider
    {
        public async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null)
        {
            onToken(ct);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "never";
        }

        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Array.Empty<byte>(), "audio/mpeg", 0d));
    }

    [Fact]
    public async Task DictationSilentCancelAndSpeechPlayerPreCancelledToken()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-dictation-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                Providers = [new ProviderConfig { Name = "p", BaseUrl = "http://mock/v1", Model = "m" }],
            };
            using var history = new History(dir);
            using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, history);

            // 1. Silent cancel cancels transcription without overwriting status.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observedCt = default;
            var lastStatus = "";
            using var vm = new DictationViewModel(
                new NonEmptyRecorder(),
                new CancellableTranscribeProvider(started, ct => observedCt = ct),
                coordinator,
                settings,
                s => lastStatus = s,
                _ => { },
                _ => { },
                _ => { });

            await vm.ToggleMicCommand.ExecuteAsync(null); // start recording
            var transcribeTask = vm.ToggleMicCommand.ExecuteAsync(null); // stop & transcribe
            await started.Task;
            lastStatus = "custom-keep";
            vm.Cancel(silent: true);
            await transcribeTask;
            Assert.True(observedCt.IsCancellationRequested);
            Assert.Equal("custom-keep", lastStatus);
            Assert.False(vm.IsTranscribing);

            // 2. Non-silent cancel reports cancelled status.
            var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vm2 = new DictationViewModel(
                new NonEmptyRecorder(),
                new CancellableTranscribeProvider(started2, _ => { }),
                coordinator,
                settings,
                s => lastStatus = s,
                _ => { },
                _ => { },
                _ => { });
            await vm2.ToggleMicCommand.ExecuteAsync(null);
            var task2 = vm2.ToggleMicCommand.ExecuteAsync(null);
            await started2.Task;
            vm2.Cancel(silent: false);
            await task2;
            Assert.Contains("cancel", lastStatus, StringComparison.OrdinalIgnoreCase);

            // 3. SpeechPlayer.PlayCancellable with an already-cancelled token returns immediately without opening audio.
            using var player = new SpeechPlayer(settings);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            player.PlayCancellable([1, 2, 3], "audio/wav", cts.Token);
            Assert.False(player.IsPlaying);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DictationBlocksRecordingWhenNoProviderConfigured()
    {
        var settings = new AppSettings { PersistenceDisabled = true };
        var history = new History();
        using var coordinator = new TranslationCoordinator(new EchoTranslationStub(), settings, history);
        var recorder = new NonEmptyRecorder();
        var gotError = false;
        int? gotTab = null;
        using var vm = new DictationViewModel(
            recorder,
            new CancellableTranscribeProvider(new TaskCompletionSource(), _ => { }),
            coordinator,
            settings,
            new StatusSink(_ => { }, err => gotError = err, null, t => gotTab = t),
            _ => { },
            _ => { });

        await vm.ToggleMicCommand.ExecuteAsync(null);
        Assert.False(vm.IsRecording);
        Assert.Equal(0, recorder.StartCalls);
        Assert.True(gotError);
        Assert.Equal(ProviderErrors.SpeechTab, gotTab);
    }

    [Fact]
    public void WavSecondsRejectsStreamingSentinelAndClampsTruncatedData()
    {
        byte[] BuildWav(uint declaredDataSize, int actualDataBytes)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            w.Write("RIFF"u8); w.Write(36u + (uint)actualDataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16u);
            w.Write((ushort)1); w.Write((ushort)1); w.Write(16000u); w.Write(32000u); w.Write((ushort)2); w.Write((ushort)16);
            w.Write("data"u8); w.Write(declaredDataSize); w.Write(new byte[actualDataBytes]);
            return ms.ToArray();
        }

        // 0xFFFFFFFF streaming sentinel must report 0 instead of ~37 hours.
        Assert.Equal(0.0, Wav.Seconds(BuildWav(uint.MaxValue, 3200)), 5);
        // Truncated file declaring 320,000 bytes (10s) with only 16,000 bytes (0.5s) clamps to actual bytes.
        Assert.Equal(0.5, Wav.Seconds(BuildWav(320_000u, 16_000)), 3);
    }

    sealed class TrackingSpeechPlayer : ISpeechPlayer
    {
        public bool IsPlaying { get; private set; }
        public int StopCalls { get; private set; }
        public int PlayCalls { get; private set; }
        public void Play(byte[] audio, string mimeType) { PlayCalls++; IsPlaying = true; }
        public void Stop() { StopCalls++; IsPlaying = false; }
        public void Dispose() { }
    }

    [Fact]
    public void SpeechPlayerPlayCancellableWithCancelledTokenDoesNotStopActivePlayback()
    {
        // Default interface implementation must not invoke Stop() on an already-cancelled token.
        ISpeechPlayer tracking = new TrackingSpeechPlayer();
        tracking.Play([1, 2, 3], "audio/wav");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        tracking.PlayCancellable([4, 5, 6], "audio/wav", cancelled.Token);
        Assert.True(tracking.IsPlaying);
        Assert.Equal(0, ((TrackingSpeechPlayer)tracking).StopCalls);

        // Concrete SpeechPlayer must not bump generation on an already-cancelled token.
        var dir = Path.Combine(Path.GetTempPath(), "hakata-player-gen-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var player = new SpeechPlayer(new AppSettings());
            var genField = typeof(SpeechPlayer).GetField("generation",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var genBefore = (long)genField.GetValue(player)!;
            player.PlayCancellable([1, 2, 3], "audio/wav", cancelled.Token);
            Assert.Equal(genBefore, (long)genField.GetValue(player)!);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
