using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata.Tests;

public sealed class MacOsAudioAndIpcTests : SelfTestBase
{
    [Fact]
    public void MacOsInstanceIpc_ResolveSocketPath_StaysWithinUnixSunPathLimit_EvenForLongPaths()
    {
        var longProfileDir = Path.Combine(
            Path.GetTempPath(),
            new string('p', 60),
            new string('q', 60),
            "profile");

        var defaultPath = MacOsInstanceIpc.ResolveSocketPath(longProfileDir, getEuidOverride: () => 501);
        Assert.True(
            Encoding.UTF8.GetByteCount(defaultPath) <= MacOsInstanceIpc.MaxSunPathBytes,
            $"Socket path exceeded {MacOsInstanceIpc.MaxSunPathBytes} UTF-8 bytes: {defaultPath}");

        var fallbackPath = MacOsInstanceIpc.ResolveSocketPath(
            longProfileDir,
            getEuidOverride: () => 501,
            tempRootOverride: "/tmp");
        Assert.True(
            Encoding.UTF8.GetByteCount(fallbackPath) <= MacOsInstanceIpc.MaxSunPathBytes,
            $"Fallback socket path exceeded {MacOsInstanceIpc.MaxSunPathBytes} UTF-8 bytes: {fallbackPath}");
        Assert.StartsWith("/private/tmp/hakata-501/", fallbackPath.Replace('\\', '/'), StringComparison.Ordinal);
    }

    [Fact]
    public void MacOsInstanceIpc_CanonicalizeMacOsPath_NormalizesTmpAndVarAliases()
    {
        Assert.Equal("/private/tmp", MacOsInstanceIpc.CanonicalizeMacOsPath("/tmp"));
        Assert.Equal("/private/tmp/hakata-501/abc.sock", MacOsInstanceIpc.CanonicalizeMacOsPath("/tmp/hakata-501/abc.sock"));
        Assert.Equal("/private/var/folders/x", MacOsInstanceIpc.CanonicalizeMacOsPath("/var/folders/x"));
        Assert.Equal("/Users/test/hakata", MacOsInstanceIpc.CanonicalizeMacOsPath("/Users/test/hakata"));
    }

    [Fact]
    public async Task MacOsInstanceIpc_ServerAndClient_AllowValidCommands_RejectInvalidOversizedWrongUidAndSymlinks()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hkipc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(baseDir);
        try
        {
            var sockDir = Path.Combine(baseDir, "hakata-501");
            var sockPath = Path.Combine(sockDir, "test.sock");
            Assert.True(Encoding.UTF8.GetByteCount(sockPath) <= MacOsInstanceIpc.MaxSunPathBytes);

            var received = new List<string>();
            var signal = new SemaphoreSlim(0);
            var ok = MacOsInstanceIpc.TryStartServerAtSocketPath(
                sockPath,
                profileDir: Path.Combine(baseDir, "profile"),
                onCommand: cmd =>
                {
                    received.Add(cmd);
                    signal.Release();
                },
                out var server,
                getPeerUidOverride: _ => 501,
                getExpectedUidOverride: () => 501);

            Assert.True(ok);
            Assert.NotNull(server);
            using (server!)
            {
                Assert.True(MacOsInstanceIpc.TrySendCommandToSocketPath(sockPath, MacOsInstanceIpc.RaiseCommand));
                Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

                Assert.True(MacOsInstanceIpc.TrySendCommandToSocketPath(sockPath, MacOsInstanceIpc.QuickTranslateCommand));
                Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

                // Unsupported command and oversized payload are ignored.
                await SendRawAsync(sockPath, "shutdown\n");
                await SendRawAsync(sockPath, new string('x', MacOsInstanceIpc.MaxCommandBytes + 64) + "\n");
                Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken));

                Assert.Equal([MacOsInstanceIpc.RaiseCommand, MacOsInstanceIpc.QuickTranslateCommand], received);
            }

            // Peer UID mismatch rejects valid commands.
            var mismatchReceived = new List<string>();
            var mismatchSock = Path.Combine(sockDir, "uid.sock");
            Assert.True(MacOsInstanceIpc.TryStartServerAtSocketPath(
                mismatchSock,
                profileDir: Path.Combine(baseDir, "profile"),
                onCommand: cmd => mismatchReceived.Add(cmd),
                out var uidServer,
                getPeerUidOverride: _ => 502,
                getExpectedUidOverride: () => 501));
            using (uidServer!)
            {
                await SendRawAsync(mismatchSock, MacOsInstanceIpc.RaiseCommand + "\n");
                await Task.Delay(150, TestContext.Current.CancellationToken);
                Assert.Empty(mismatchReceived);
            }

            // Symlink on hakata-<uid> directory or .sock path is refused when OS allows symlink creation.
            var symlinkReal = Path.Combine(baseDir, "real-target");
            Directory.CreateDirectory(symlinkReal);
            var symlinkDir = Path.Combine(baseDir, "hakata-link");
            if (TryCreateDirectorySymlink(symlinkDir, symlinkReal))
            {
                var symlinkSock = Path.Combine(symlinkDir, "s.sock");
                var logs = new List<string>();
                var started = MacOsInstanceIpc.TryStartServerAtSocketPath(
                    symlinkSock,
                    profileDir: Path.Combine(baseDir, "profile"),
                    onCommand: _ => { },
                    out var rejectedServer,
                    logDiagnostic: msg => logs.Add(msg));
                rejectedServer?.Dispose();
                Assert.False(started);
                Assert.Contains(logs, m => m.Contains("symlink", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SpeechPlayer_ThrowIfHostileWav_RejectsInvalidAndOversizedFilesBeforePlayback()
    {
        WithTempHome(_ =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "hkwav-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                var missing = Path.Combine(dir, "missing.wav");
                Assert.ThrowsAny<Exception>(() => SpeechPlayer.ThrowIfHostileWav(missing));

                var rf64 = Path.Combine(dir, "rf64.wav");
                File.WriteAllBytes(rf64, "RF64\x00\x00\x00\x00WAVE"u8.ToArray());
                Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(rf64));

                // Truncated RIFF container header is rejected.
                var truncatedHeader = Path.Combine(dir, "short.wav");
                File.WriteAllBytes(truncatedHeader, "RIFF\x10\x00\x00\x00"u8.ToArray());
                Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(truncatedHeader));

                // Non-PCM ADPCM WAV codec (format tag 2) is rejected.
                var adpcmWav = BuildValidPcmWav(sampleRate: 16000, channels: 1, sampleCount: 16);
                adpcmWav[20] = 2; // WAVE_FORMAT_ADPCM
                var adpcmPath = Path.Combine(dir, "adpcm.wav");
                File.WriteAllBytes(adpcmPath, adpcmWav);
                Assert.Throws<InvalidDataException>(() => SpeechPlayer.ThrowIfHostileWav(adpcmPath));

                // Valid minimal 16-bit mono PCM WAV passes.
                var validWav = Path.Combine(dir, "valid.wav");
                File.WriteAllBytes(validWav, BuildValidPcmWav(sampleRate: 16000, channels: 1, sampleCount: 160));
                SpeechPlayer.ThrowIfHostileWav(validWav);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    [Theory]
    [InlineData(MacOsPermissionState.Denied, "")]
    [InlineData(MacOsPermissionState.Restricted, "")]
    [InlineData(MacOsPermissionState.Unavailable, "missing-mic-usage-description")]
    public async Task DictationViewModel_AbortsSafelyWithoutStartingRecorder_WhenMicrophonePermissionBlocked(
        MacOsPermissionState state,
        string detail)
    {
        await WithTempHomeAsync(async _ =>
        {
            var settings = SettingsService.Load();
            settings.Providers.Add(new ProviderConfig
            {
                Name = "P1",
                BaseUrl = "https://api.example.test",
                ApiKey = "k",
            });
            settings.BasicProvider = "P1";

            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new FixedTranslationProvider(), settings, history);
            var recorder = new CountingRecorder();
            var statuses = new List<(string Msg, bool Error)>();
            var sink = new StatusSink(
                msg => statuses.Add((msg, false)),
                err =>
                {
                    if (statuses.Count > 0)
                        statuses[^1] = (statuses[^1].Msg, err);
                },
                _ => { },
                _ => { });

            var macPerms = new ControllableMicPermissionService(
                new MacOsPermissionStatus(MacOsPermissionKind.Microphone, state, CanRequestInline: false, CanOpenSettings: true, DetailCode: detail));

            var vm = new DictationViewModel(
                recorder,
                new StubSpeechProvider(),
                coordinator,
                settings,
                sink,
                _ => { },
                _ => { },
                macOsPermissions: macPerms);

            await vm.ToggleMicCommand.ExecuteAsync(null);

            Assert.Equal(0, recorder.StartCalls);
            Assert.Equal(0, macPerms.RequestCalls);
            Assert.True(vm.MicEnabled);
            Assert.False(vm.IsRequestingMicPermission);
            Assert.False(vm.IsRecording);
            Assert.True(vm.CanOpenMicrophoneSettings);
            Assert.Contains(statuses, s => !string.IsNullOrWhiteSpace(s.Msg));
        });
    }

    [Fact]
    public async Task DictationViewModel_MicrophonePermissionNotDetermined_GuardsAgainstReentrancyWhilePending()
    {
        await WithTempHomeAsync(async _ =>
        {
            var settings = SettingsService.Load();
            settings.Providers.Add(new ProviderConfig
            {
                Name = "P1",
                BaseUrl = "https://api.example.test",
                ApiKey = "k",
            });
            settings.BasicProvider = "P1";

            using var history = new History(null);
            using var coordinator = new TranslationCoordinator(new FixedTranslationProvider(), settings, history);
            var recorder = new CountingRecorder();
            var sink = new StatusSink(_ => { }, _ => { }, _ => { }, _ => { });

            var pendingRequest = new TaskCompletionSource<MacOsPermissionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var macPerms = new ControllableMicPermissionService(
                new MacOsPermissionStatus(MacOsPermissionKind.Microphone, MacOsPermissionState.NotDetermined, CanRequestInline: true, CanOpenSettings: true),
                pendingRequest.Task);

            var vm = new DictationViewModel(
                recorder,
                new StubSpeechProvider(),
                coordinator,
                settings,
                sink,
                _ => { },
                _ => { },
                macOsPermissions: macPerms);

            var first = vm.ToggleMicCommand.ExecuteAsync(null);
            Assert.True(vm.IsRequestingMicPermission);
            Assert.False(vm.MicEnabled);
            Assert.Equal(0, recorder.StartCalls);
            Assert.Equal(1, macPerms.RequestCalls);

            // Second toggle while permission prompt is open must be ignored.
            await vm.ToggleMicCommand.ExecuteAsync(null);
            Assert.Equal(1, macPerms.RequestCalls);

            pendingRequest.SetResult(new MacOsPermissionStatus(MacOsPermissionKind.Microphone, MacOsPermissionState.Denied, CanRequestInline: false, CanOpenSettings: true));
            await first;

            Assert.False(vm.IsRequestingMicPermission);
            Assert.True(vm.MicEnabled);
            Assert.False(vm.IsRecording);
            Assert.Equal(0, recorder.StartCalls);
            Assert.True(vm.CanOpenMicrophoneSettings);
        });
    }

    [AvaloniaFact]
    public void TrayTemplateAsset_LoadsCleanlyAsNonEmptyPngBitmap()
    {
        var uri = new Uri("avares://hakata/Assets/tray-template.png");
        Assert.True(AssetLoader.Exists(uri));

        using var stream = AssetLoader.Open(uri);
        using var bitmap = new Bitmap(stream);
        Assert.True(bitmap.PixelSize.Width > 0);
        Assert.True(bitmap.PixelSize.Height > 0);
    }

    static async Task SendRawAsync(string sockPath, string payload)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(sockPath));
        await client.SendAsync(Encoding.UTF8.GetBytes(payload), SocketFlags.None);
    }

    static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    static byte[] BuildValidPcmWav(int sampleRate, short channels, int sampleCount)
    {
        short bitsPerSample = 16;
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int byteRate = sampleRate * blockAlign;
        int dataBytes = sampleCount * blockAlign;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        bw.Flush();
        return ms.ToArray();
    }

    sealed class CountingRecorder : IAudioRecorder
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsRecording { get; private set; }
        public double Level => 0;

        public void Start()
        {
            StartCalls++;
            IsRecording = true;
        }

        public byte[] Stop()
        {
            StopCalls++;
            IsRecording = false;
            return [];
        }

        public void Dispose() { }
    }

    sealed class FixedTranslationProvider : StubTranslationProvider
    {
        public override async IAsyncEnumerable<string> TranslateAsync(
            string text,
            string from,
            string to,
            TranslationOptions options,
            QualityTier tier,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null,
            Action<bool>? onCut = null)
        {
            await Task.Yield();
            yield return "ok";
        }
    }

    sealed class StubSpeechProvider : ISpeechProvider
    {
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct, Action<double>? onCost = null) =>
            Task.FromResult("dictated text");

        public Task<(byte[] Audio, string MimeType, double Cost)> SpeakAsync(string text, CancellationToken ct) =>
            Task.FromResult((Array.Empty<byte>(), "audio/wav", 0.0));
    }

    sealed class ControllableMicPermissionService(
        MacOsPermissionStatus initial,
        Task<MacOsPermissionStatus>? pendingRequest = null) : IMacOsPermissionService
    {
        public int RequestCalls { get; private set; }

        public event Action<MacOsPermissionSnapshot>? SnapshotChanged;

        public MacOsPermissionSnapshot GetSnapshot() => new(
            Check(MacOsPermissionKind.Accessibility),
            Check(MacOsPermissionKind.InputMonitoring),
            Check(MacOsPermissionKind.Microphone),
            Check(MacOsPermissionKind.Keychain),
            IsPackagedBundle: initial.DetailCode != "missing-mic-usage-description",
            HasMicUsageDescription: initial.DetailCode != "missing-mic-usage-description");

        public MacOsPermissionStatus Check(MacOsPermissionKind kind) =>
            kind == MacOsPermissionKind.Microphone
                ? initial
                : new MacOsPermissionStatus(kind, MacOsPermissionState.Granted, false, true);

        public Task<MacOsPermissionStatus> RequestAsync(MacOsPermissionKind kind, CancellationToken ct = default)
        {
            RequestCalls++;
            SnapshotChanged?.Invoke(GetSnapshot());
            return pendingRequest ?? Task.FromResult(initial);
        }

        public bool OpenSystemSettings(MacOsPermissionKind kind) => true;
    }
}
