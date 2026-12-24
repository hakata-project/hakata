using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata.Tests;

/// <summary>What goes to hakata.log and requests.log, and what never does.</summary>
public sealed class LogTests : IDisposable
{
    const string Key = "hk-Zq81vMw5TnR0pXc72LbY";

    readonly string profile = Directory.CreateTempSubdirectory("hakata-log-").FullName;

    public LogTests() => Log.Use(profile);

    public void Dispose()
    {
        Log.Dir = null;
        Log.Level = LogLevel.Warnings;
        // an entry written in the background may still hold its file for a moment
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }

    string LogPath => Path.Combine(profile, "logs", Log.FileName);
    string RequestsPath => Path.Combine(profile, "logs", Log.RequestsFileName);
    string LogText => ReadShared(LogPath);
    string RequestsText => ReadShared(RequestsPath);

    // a request is written in the background, so the file may be open for writing at this moment
    static string ReadShared(string path)
    {
        if (!File.Exists(path)) return "";
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(file).ReadToEnd();
    }

    [Fact]
    public void NothingIsWrittenBeforeUse()
    {
        Log.Dir = null;
        Log.Level = LogLevel.Max;
        Log.Error("lost", new InvalidOperationException());
        Log.Request(Log.Dir, "lost");
        Assert.Empty(Directory.GetFileSystemEntries(profile));
    }

    [Theory]
    [InlineData(LogLevel.None, 0)]
    [InlineData(LogLevel.Errors, 1)]
    [InlineData(LogLevel.Warnings, 2)]
    [InlineData(LogLevel.Normal, 3)]
    [InlineData(LogLevel.Max, 4)]
    public void EachLevelWritesOnlyItsOwnEntries(LogLevel level, int entries)
    {
        Log.Level = level;
        Log.Error("an error", null);
        Log.Warn("a warning");
        Log.Info("an event");
        Log.Debug("a step");
        Log.Request(Log.Dir, "a request");

        string[] all = ["ERROR [LogTests] an error", "WARN  [LogTests] a warning", "INFO  [LogTests] an event", "DEBUG [LogTests] a step"];
        for (var i = 0; i < all.Length; i++)
            Assert.Equal(i < entries, LogText.Contains(all[i]));
        Assert.Equal(level == LogLevel.Max, File.Exists(RequestsPath));
        Assert.Equal(level != LogLevel.None, Directory.Exists(Path.Combine(profile, "logs")));
    }

    [Fact]
    public void AnErrorKeepsItsStackAndInnerException()
    {
        try
        {
            try { throw new IOException("disk is full"); }
            catch (IOException ex) { throw new InvalidOperationException("saving failed", ex); }
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("the action failed", ex);
            Assert.Contains(ex.ToString(), LogText); // the search for secrets left the stack as it was
        }
        Assert.Contains("System.IO.IOException: disk is full", LogText);
        Assert.Contains(nameof(AnErrorKeepsItsStackAndInnerException), LogText);
    }

    [Fact]
    public void AnEntryIsWrittenWhileTheLogIsBeingRead()
    {
        Log.Warn("the first entry");
        using var reader = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Log.Warn("the second entry");
        Assert.Contains("the second entry", LogText);
    }

    [Fact]
    public void AFullFileIsKeptOnceAsOld()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        File.WriteAllText(LogPath + ".old", "the oldest");
        File.WriteAllText(LogPath, new string('x', (int)Log.MaxFileBytes + 1));

        Log.Warn("a new entry");

        Assert.Equal(Log.MaxFileBytes + 1, new FileInfo(LogPath + ".old").Length);
        Assert.EndsWith("a new entry", LogText.TrimEnd());
        Assert.True(LogText.Length < 200);
    }

    [Fact]
    public void ThreadsDoNotLoseEachOthersEntries()
    {
        Parallel.For(0, 200, i => Log.Warn($"entry {i}."));

        var lines = File.ReadAllLines(LogPath);
        Assert.Equal(200, lines.Length);
        for (var i = 0; i < 200; i++)
            Assert.Single(lines, l => l.EndsWith($"entry {i}.", StringComparison.Ordinal));
    }

    [Fact]
    public void AnInaccessibleFolderDoesNotThrow()
    {
        File.WriteAllText(Path.Combine(profile, "logs"), "a file where the folder should be");
        Log.Error("cannot be written", new InvalidOperationException());
    }

    [Fact]
    public async Task KeysAreHiddenInBothFiles()
    {
        Log.Level = LogLevel.Max;
        // no secret format is recognized here: only the key that was sent tells it is one
        using var http = Client(_ => Json($$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}."}}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => TranslateAsync(http));
        Log.Warn("translation failed", ex);

        await WaitForAsync(() => RequestsText.Contains("Incorrect API key provided"));
        Assert.Contains("401", LogText);
        Assert.DoesNotContain(Key, LogText + RequestsText);
    }

    [Fact]
    public async Task RequestsAreWrittenOnlyAtTheHighestLevel()
    {
        using var http = Client(_ => Json("""{"answer":"здравствуй"}"""));
        Log.Level = LogLevel.Normal;
        await PostAsync(http, """{"text":"hello"}""");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(RequestsPath));

        Log.Level = LogLevel.Max;
        await PostAsync(http, """{"text":"hello"}""");
        await WaitForAsync(() => RequestsText.Contains("здравствуй"));
        Assert.Contains("\"text\": \"hello\"", RequestsText);
        Assert.DoesNotContain("hello", LogText);
    }

    [Fact]
    public async Task AStreamedAnswerArrivesUnchangedAndInParts()
    {
        Log.Level = LogLevel.Max;
        string[] events = [Delta("Hel"), Delta("lo"), """data: {"choices":[{"delta":{},"finish_reason":"stop"}]}""" + "\n\n", "data: [DONE]\n\n"];
        var answer = new PartsStream(events);
        using var http = Client(_ => Stream(answer));
        using var response = await SendAsync(http);
        await using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);

        var buffer = new byte[4096];
        foreach (var part in events)
        {
            answer.ReleaseNext();
            var read = await body.ReadAsync(buffer, TestContext.Current.CancellationToken);
            Assert.Equal(part, Encoding.UTF8.GetString(buffer, 0, read));
        }
        answer.ReleaseNext();
        Assert.Equal(0, await body.ReadAsync(buffer, TestContext.Current.CancellationToken));
        response.Dispose();

        await WaitForAsync(() => RequestsText.Contains("finish reason: stop"));
        Assert.Contains("Hello", RequestsText);
        Assert.DoesNotContain("not read to the end", RequestsText);
    }

    [Theory]
    [InlineData(false, "not read to the end: IOException: the connection was reset")]
    [InlineData(true, "not read to the end: cancelled or timed out")]
    public async Task ACutOrCancelledAnswerIsRecorded(bool cancel, string expected)
    {
        Log.Level = LogLevel.Max;
        using var cts = new CancellationTokenSource();
        var answer = new PartsStream([Delta("Hel")]) { FailsAtTheEnd = !cancel };
        using var http = Client(_ => Stream(answer));
        using (var response = await SendAsync(http))
        {
            await using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            var buffer = new byte[4096];
            answer.ReleaseNext();
            await body.ReadExactlyAsync(buffer.AsMemory(0, 5), TestContext.Current.CancellationToken);
            if (cancel) cts.CancelAfter(50);
            else answer.ReleaseNext();
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                while (await body.ReadAsync(buffer, cts.Token) > 0) { }
            });
        }

        await WaitForAsync(() => RequestsText.Contains(expected));
        Assert.Contains("none, the answer was cut", RequestsText);
        Assert.Contains("Hel", RequestsText);
        Assert.Contains(expected, LogText);
    }

    [Fact]
    public async Task ARequestWithoutAnAnswerIsRecorded()
    {
        Log.Level = LogLevel.Max;
        using var http = Client(_ => throw new HttpRequestException("no such host"));
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync(http, """{"text":"hello"}"""));

        await WaitForAsync(() => RequestsText.Contains("no answer after"));
        Assert.Contains(": no such host", RequestsText);
        Assert.Contains(": no such host", LogText);
        Assert.DoesNotContain("hello", LogText);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task AnErrorAnswerIsRecordedWholeWithItsLength(HttpStatusCode status)
    {
        Log.Level = LogLevel.Max;
        var message = "the reason " + new string('.', 5000) + " the end";
        using var http = Client(_ => Json(message, status));
        using var response = await SendAsync(http);

        Assert.Equal(message.Length, response.Content.Headers.ContentLength);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(message, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await WaitForAsync(() => RequestsText.Contains(message));
    }

    [Fact]
    public async Task AudioIsReplacedByItsSize()
    {
        Log.Level = LogLevel.Max;
        var sound = Enumerable.Range(0, 6000).Select(i => (byte)(i * 7)).ToArray();
        var recording = new ByteArrayContent(sound);
        recording.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var form = new MultipartFormDataContent { { new StringContent("whisper-1"), "model" }, { recording, "file", "speech.wav" } };
        using var http = Client(_ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sound) };
            answer.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            return answer;
        });

        using (var response = await http.PostAsync("https://example.test/v1/audio", form, TestContext.Current.CancellationToken))
            Assert.Equal(sound, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        await PostAsync(http, JsonSerializer.Serialize(new { data = Convert.ToBase64String(sound) }));

        await WaitForAsync(() => RequestsText.Split("[audio, 6000 bytes]").Length == 5); // two requests and their answers
        Assert.Contains("whisper-1", RequestsText);
        Assert.True(RequestsText.Length < 2000);
    }

    [Fact]
    public async Task AFailedTranslationNamesTheModelAndHostButNotTheText()
    {
        Log.Level = LogLevel.Normal;
        using var http = Client(_ => Json("""{"error":{"message":"overloaded"}}""", HttpStatusCode.BadRequest));
        await Assert.ThrowsAnyAsync<Exception>(() => TranslateAsync(http));

        Assert.Contains("WARN  [TranslationCoordinator] translation failed, model test-model at example.test", LogText);
        Assert.DoesNotContain("private words", LogText);
    }

    [Theory]
    [InlineData("private words as plain text")]
    [InlineData("""{"choices":[{"message":{"content":[{"text":"private words"}]}}]}""")]
    public async Task AnAnswerOfAnotherShapeIsNotQuoted(string body)
    {
        Log.Level = LogLevel.Normal;
        using var http = Client(_ => Json(body));
        var settings = Settings();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, new History(profile));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => coordinator.BackTranslateAsync("source", "translation", "en", "ru"));
        Log.Error("unexpected", new InvalidOperationException("wrapper", ex));

        Assert.Contains("private words", ex.Message); // the status line still shows it
        Assert.Contains("back-translation failed, model test-model", LogText);
        Assert.DoesNotContain("private words", LogText);
    }

    [Theory]
    [InlineData("""data: {"choices":[{"delta":{"content":"private words"}}],"error":{}}""")]
    [InlineData("""data: {"choices":[{"delta":{"content":[{"text":"private words"}]},"finish_reason":"error"}]}""")]
    public async Task AStreamEndedByAnErrorIsNotQuoted(string line)
    {
        Log.Level = LogLevel.Normal;
        using var http = Client(_ => Stream(new MemoryStream(Encoding.UTF8.GetBytes(line + "\n\n"))));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => TranslateAsync(http));

        Assert.Contains("private words", ex.Message);
        Assert.Contains("translation failed, model test-model", LogText);
        Assert.DoesNotContain("private words", LogText);
    }

    [Fact]
    public void AWarningNamesTheInnerReasonOnOneLine()
    {
        Log.Warn("translation failed", new HttpRequestException("The SSL connection could not be established, see inner exception.",
            new InvalidOperationException("the certificate\nhas expired")));

        var entry = Assert.Single(File.ReadAllLines(LogPath));
        Assert.EndsWith("see inner exception. <- InvalidOperationException: the certificate has expired", entry);
    }

    [Theory]
    [InlineData("application/json", """{"text":"\ud83d"}""", """{"text":"\ud83d"}""")]
    [InlineData("text/event-stream", """data: {"choices":[{"delta":{"content":"cut \ud83d"}}]}""", "cut \uFFFD")]
    [InlineData("text/event-stream", """
        data: {"choices":[{"delta":{"content":"whole \ud83d"}}]}
        data: {"choices":[{"delta":{"content":"\ude00"}}]}
        """, "whole 😀")]
    [InlineData("text/event-stream", """data: {"error":{"message":"bad input \ud83d"}}""", "error: bad input \uFFFD")]
    public async Task AnAnswerWithASplitEmojiIsLogged(string mediaType, string body, string logged)
    {
        Log.Level = LogLevel.Max;
        using var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
        using (var response = await SendAsync(http))
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        await WaitForAsync(() => RequestsText.Contains(logged));
    }

    [Fact]
    public async Task UnreadableInsightsLeaveAWarning()
    {
        using var http = Client(_ => Json("""{"choices":[{"message":{"content":"Sure! Here are private words"}}]}"""));
        var provider = new OpenAiCompatibleProvider(http, Settings());
        var items = await provider.InsightsWithOptionsAsync("private words", "личные слова", "en", "ru",
            new InsightRequestOptions(), null, TestContext.Current.CancellationToken);

        Assert.Empty(items);
        Assert.Contains("word insights", LogText);
        Assert.Contains("test-model", LogText);
        Assert.DoesNotContain("private words", LogText);
    }

    [AvaloniaFact]
    public void TheLevelIsSavedAndCancelledWithTheDialog()
    {
        var settings = Settings();
        Log.Level = settings.LogLevel;
        using (var vm = new SettingsViewModel(new SettingsService(settings)))
        {
            Assert.False(vm.About.IsMaxLogLevel);
            Choose(vm, LogLevel.Max);
            Assert.True(vm.IsDirty);
            Assert.True(vm.About.IsMaxLogLevel);
        }
        Assert.Equal(LogLevel.Normal, settings.LogLevel);
        Assert.Equal(LogLevel.Normal, Log.Level);

        using (var vm = new SettingsViewModel(new SettingsService(settings)))
        {
            Choose(vm, LogLevel.Errors);
            vm.SaveCommand.Execute(null);
            Assert.False(vm.IsDirty);
        }
        Assert.Equal(LogLevel.Errors, settings.LogLevel);
        Assert.Equal(LogLevel.Errors, Log.Level);

        static void Choose(SettingsViewModel vm, LogLevel level) =>
            vm.About.SelectedLogLevel = AboutViewModel.LogLevelChoices.Single(c => c.Value == level);
    }

    [Fact]
    public void AnUnknownLevelInTheFileBecomesNormal()
    {
        var settings = Settings();
        settings.LogLevel = (LogLevel)42;
        SettingsNormalizer.Normalize(settings);
        Assert.Equal(LogLevel.Normal, settings.LogLevel);
    }

    /// <summary>The old profile's level must not hide that the settings of the new one cannot be read.</summary>
    [AvaloniaTheory]
    [InlineData(LogLevel.Max, false)]
    [InlineData(LogLevel.None, true)]
    public async Task ARolledBackProfileSwitchReturnsToTheOldLog(LogLevel oldLevel, bool isNewProfileBroken)
    {
        var baseDir = Path.Combine(profile, "home");
        var previousHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
        var previousDir = AppSettings.DirOverride;
        try
        {
            Environment.SetEnvironmentVariable("HAKATA_HOME", baseDir);
            var oldDir = Profiles.Create(baseDir, "A");
            var newDir = Profiles.Create(baseDir, "B");
            AppSettings.DirOverride = newDir;
            new SettingsService(new AppSettings { LogLevel = LogLevel.Errors }).Save();
            if (isNewProfileBroken) File.WriteAllText(AppSettings.FilePath, "not settings");
            AppSettings.DirOverride = oldDir;
            Log.Use(oldDir);
            Log.Level = oldLevel;

            // there is no desktop to show the new window on, so the switch fails after the new services were created
            var result = await new ProfileSessionCoordinator().SwitchProfileAsync("B", null, () => null, _ => { }, (_, _, _) => { });

            Assert.Equal(ProfileSwitchResult.Failed, result);
            Assert.Equal(oldLevel, Log.Level);
            Assert.Equal(Path.Combine(oldDir, "logs"), Log.Dir);
            Assert.Equal(oldLevel != LogLevel.None,
                ReadShared(Path.Combine(oldDir, "logs", Log.FileName)).Contains("the profile switch failed"));
            Assert.Equal(isNewProfileBroken,
                ReadShared(Path.Combine(newDir, "logs", Log.FileName)).Contains("settings.json was not read"));
        }
        finally
        {
            AppSettings.DirOverride = previousDir;
            Environment.SetEnvironmentVariable("HAKATA_HOME", previousHome);
        }
    }

    static AppSettings Settings() => new()
    {
        Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "test-model", ApiKey = Key }],
    };

    async Task TranslateAsync(HttpClient http)
    {
        var settings = Settings();
        var coordinator = new TranslationCoordinator(new OpenAiCompatibleProvider(http, settings), settings, new History(profile));
        await coordinator.TranslateAsync("private words", "en", "ru", QualityTier.Standard, _ => { });
    }

    static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new RequestLogHandler(new StubHandler(respond)));

    static async Task PostAsync(HttpClient http, string json)
    {
        using var response = await http.PostAsync("https://example.test/v1/chat/completions",
            new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
    }

    static Task<HttpResponseMessage> SendAsync(HttpClient http) => http.SendAsync(
        new HttpRequestMessage(HttpMethod.Post, "https://example.test/v1/chat/completions") { Content = new StringContent("{}") },
        HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);

    static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static HttpResponseMessage Stream(Stream body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    static string Delta(string text) => $$$"""data: {"choices":[{"delta":{"content":"{{{text}}}"}}]}""" + "\n\n";

    static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    /// <summary>A network stream that hands out one part each time the test releases it.</summary>
    sealed class PartsStream(string[] parts) : MemoryStream
    {
        readonly SemaphoreSlim released = new(0);
        int next;

        public bool FailsAtTheEnd { get; init; }

        public void ReleaseNext() => released.Release();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return Read(buffer.Span);
            await released.WaitAsync(cancellationToken);
            if (next == parts.Length)
                return FailsAtTheEnd ? throw new IOException("the connection was reset") : 0;
            SetLength(0);
            Write(Encoding.UTF8.GetBytes(parts[next++]));
            Position = 0;
            return Read(buffer.Span);
        }
    }
}
