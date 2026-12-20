using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.Alsa;
using NAudio.SoundFile;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Plays one rendered speech clip: the sound button in the translation toolbar.</summary>
public interface ISpeechPlayer : IDisposable
{
    bool IsPlaying { get; }

    /// <summary>Plays the audio and returns when the clip ends or <see cref="Stop"/> cuts it short.</summary>
    void Play(byte[] audio, string mimeType);

    /// <summary>Plays the audio while observing <paramref name="cancellationToken"/> so a cancellation
    /// racing against <see cref="Play(byte[], string)"/> entry cannot miss stopping playback.</summary>
    void PlayCancellable(byte[] audio, string mimeType, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;
        using var reg = cancellationToken.Register(Stop);
        if (!cancellationToken.IsCancellationRequested)
            Play(audio, mimeType);
    }

    /// <summary>Plays the clip while claiming ownership for <paramref name="owner"/>;
    /// returns <c>true</c> if playback finished normally, or <c>false</c> if stopped/preempted/cancelled.</summary>
    bool PlayOwned(byte[] audio, string mimeType, CancellationToken cancellationToken, object owner)
    {
        PlayCancellable(audio, mimeType, cancellationToken);
        return !cancellationToken.IsCancellationRequested;
    }

    void Stop();

    /// <summary>Stops active playback only if <paramref name="owner"/> currently owns it.</summary>
    void StopOwned(object owner) => Stop();
}

/// <summary>
/// Audio playback through NAudio: WinMM on Windows, ALSA on Linux, and the decoder follows - Media
/// Foundation/ACM by file extension on Windows, libsndfile by content elsewhere. Both decoders need a
/// seekable stream, so the bytes go to a temp file first.
/// The temp directory is captured at construction (per DI graph), so a hot profile swap cannot land a clip
/// in the other profile's directory. The device is opened on Play, so a headless run never touches the sound card.
/// </summary>
public sealed class SpeechPlayer : ISpeechPlayer
{
    // AppSettings.Dir is static and re-pointed by a profile swap, so it is read here, once per graph, not at Play time
    readonly string dir;

    public SpeechPlayer(AppSettings settings) => dir = AppSettings.Dir;

    readonly SemaphoreSlim playLock = new(1, 1);
    readonly Lock gate = new();
    IWavePlayer? activeOutput;
    object? activeOutputLock;
    ManualResetEventSlim? activeDone;
    object? activeOwner;
    long generation;
    bool stoppedByStop;
    bool disposed;

    public bool IsPlaying { get { lock (gate) return activeOutput is not null; } }

    public void Play(byte[] audio, string mimeType) => PlayCancellable(audio, mimeType, CancellationToken.None);

    public void PlayCancellable(byte[] audio, string mimeType, CancellationToken cancellationToken) =>
        PlayCore(audio, mimeType, cancellationToken, owner: null);

    public bool PlayOwned(byte[] audio, string mimeType, CancellationToken cancellationToken, object owner) =>
        PlayCore(audio, mimeType, cancellationToken, owner);

    bool PlayCore(byte[] audio, string mimeType, CancellationToken cancellationToken, object? owner)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        long myGen;
        IWavePlayer? prevOutput;
        object? prevOutputLock;
        ManualResetEventSlim? prevDone;
        lock (gate)
        {
            if (disposed || cancellationToken.IsCancellationRequested) return false;
            myGen = ++generation;
            stoppedByStop = false;
            activeOwner = owner;
            DetachActiveLocked(out prevOutput, out prevOutputLock, out prevDone);
        }
        StopAndSignal(prevOutput, prevOutputLock, prevDone);

        CancellationTokenRegistration cancelReg = default;
        try
        {
            cancelReg = cancellationToken.Register(() => StopGeneration(myGen));
        }
        catch (ObjectDisposedException)
        {
            StopGeneration(myGen);
            return false;
        }
        using var _ = cancelReg;
        if (cancellationToken.IsCancellationRequested)
        {
            StopGeneration(myGen);
            return false;
        }

        var acquiredLock = false;
        try
        {
            playLock.Wait(cancellationToken);
            acquiredLock = true;
        }
        catch (OperationCanceledException)
        {
            StopGeneration(myGen);
            return false;
        }

        var path = Path.Combine(dir, $"hakata-speech-{Guid.NewGuid():n}{Extension(mimeType)}");
        WaveStream? reader = null;
        IWavePlayer? output = null;
        var outputLock = new object();
        EventHandler<StoppedEventArgs>? onStopped = null;
        Exception? playbackException = null;
        using var done = new ManualResetEventSlim();
        try
        {
            lock (gate)
            {
                if (disposed || Volatile.Read(ref generation) != myGen || cancellationToken.IsCancellationRequested)
                    return false;
            }
            StoreFile.EnsurePrivateDir(dir);
            // the clip is the user's text spoken aloud: created owner-only (0600 off Windows), never world-readable
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(path, options)) file.Write(audio);
            reader = OpenAudio(path); // inside the try so a bad clip still reaches the delete
            output = NewOut();
            onStopped = (_, e) =>
            {
                if (e?.Exception is { } ex)
                    Volatile.Write(ref playbackException, ex);
                try { done.Set(); } catch (ObjectDisposedException) { }
            };
            output.PlaybackStopped += onStopped;
            lock (gate)
            {
                if (disposed || Volatile.Read(ref generation) != myGen || cancellationToken.IsCancellationRequested)
                    return false;
                // assigned before the Init/Play gap: a Stop landing in that window must not be lost
                activeOutput = output;
                activeOutputLock = outputLock;
                activeDone = done;
            }
            output.Init(reader);
            lock (gate)
            {
                if (disposed || Volatile.Read(ref generation) != myGen || cancellationToken.IsCancellationRequested)
                    return false;
            }
            output.Play();

            var abortStart = false;
            IWavePlayer? abortOutput = null;
            object? abortLock = null;
            ManualResetEventSlim? abortDone = null;
            lock (gate)
            {
                if (disposed || Volatile.Read(ref generation) != myGen || cancellationToken.IsCancellationRequested)
                {
                    abortStart = true;
                    if (ReferenceEquals(activeOutput, output))
                        DetachActiveLocked(out abortOutput, out abortLock, out abortDone);
                }
            }
            if (abortStart)
            {
                StopAndSignal(abortOutput ?? output, abortLock ?? outputLock, abortDone);
                return false;
            }

            var totalSeconds = double.IsFinite(reader.TotalTime.TotalSeconds) ? reader.TotalTime.TotalSeconds : 0;
            var maxWait = TimeSpan.FromSeconds(Math.Max(totalSeconds + 30, 30));
            if (!done.Wait(maxWait))
                StopGeneration(myGen);

            bool completedNaturally;
            lock (gate)
            {
                completedNaturally = !disposed
                    && Volatile.Read(ref generation) == myGen
                    && !stoppedByStop
                    && !cancellationToken.IsCancellationRequested;
            }
            var deviceEx = Volatile.Read(ref playbackException);
            if (deviceEx is not null)
            {
                if (completedNaturally)
                    ExceptionDispatchInfo.Throw(deviceEx);
                return false;
            }
            return completedNaturally;
        }
        finally
        {
            if (output is not null && onStopped is not null)
                output.PlaybackStopped -= onStopped;
            IWavePlayer? toStopOnExit = null;
            lock (gate)
            {
                if (ReferenceEquals(activeOutput, output))
                {
                    toStopOnExit = activeOutput;
                    activeOutput = null;
                    activeOutputLock = null;
                }
                if (ReferenceEquals(activeDone, done)) activeDone = null;
                if (generation == myGen && ReferenceEquals(activeOwner, owner)) activeOwner = null;
            }
            if (output is not null)
            {
                lock (outputLock)
                {
                    if (toStopOnExit is not null)
                    {
                        try { toStopOnExit.Stop(); } catch (Exception) { /* the device is already gone */ }
                    }
                    try { output.Dispose(); } catch (Exception) { }
                }
            }
            reader?.Dispose();
            try { File.Delete(path); } catch (Exception) { /* the decoder still holds it; the app dir keeps it private */ }
            if (acquiredLock) playLock.Release();
        }
    }

    public void Stop()
    {
        IWavePlayer? toStop;
        object? toStopLock;
        ManualResetEventSlim? toSignal;
        lock (gate)
        {
            generation++;
            stoppedByStop = true;
            activeOwner = null;
            DetachActiveLocked(out toStop, out toStopLock, out toSignal);
        }
        StopAndSignal(toStop, toStopLock, toSignal);
    }

    public void StopOwned(object owner)
    {
        IWavePlayer? toStop;
        object? toStopLock;
        ManualResetEventSlim? toSignal;
        lock (gate)
        {
            if (!ReferenceEquals(activeOwner, owner)) return;
            generation++;
            stoppedByStop = true;
            activeOwner = null;
            DetachActiveLocked(out toStop, out toStopLock, out toSignal);
        }
        StopAndSignal(toStop, toStopLock, toSignal);
    }

    void StopGeneration(long targetGen)
    {
        IWavePlayer? toStop;
        object? toStopLock;
        ManualResetEventSlim? toSignal;
        lock (gate)
        {
            if (generation != targetGen) return;
            generation++;
            stoppedByStop = true;
            activeOwner = null;
            DetachActiveLocked(out toStop, out toStopLock, out toSignal);
        }
        StopAndSignal(toStop, toStopLock, toSignal);
    }

    public void Dispose()
    {
        IWavePlayer? toStop;
        object? toStopLock;
        ManualResetEventSlim? toSignal;
        lock (gate)
        {
            disposed = true;
            generation++;
            stoppedByStop = true;
            activeOwner = null;
            DetachActiveLocked(out toStop, out toStopLock, out toSignal);
        }
        StopAndSignal(toStop, toStopLock, toSignal);
    }

    void DetachActiveLocked(out IWavePlayer? output, out object? outputLock, out ManualResetEventSlim? done)
    {
        output = activeOutput;
        outputLock = activeOutputLock;
        done = activeDone;
        activeOutput = null;
        activeOutputLock = null;
        activeDone = null;
    }

    static void StopAndSignal(IWavePlayer? output, object? outputLock, ManualResetEventSlim? done)
    {
        if (output is not null)
        {
            if (outputLock is not null)
            {
                lock (outputLock)
                {
                    try { output.Stop(); } catch (Exception) { /* the device is already gone */ }
                }
            }
            else
            {
                try { output.Stop(); } catch (Exception) { /* the device is already gone */ }
            }
        }
        try { done?.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>WinMM WaveOutEvent on Windows, ALSA on Linux, and AudioQueue on macOS.</summary>
    static IWavePlayer NewOut()
    {
#pragma warning disable CS0618 // NAudio 3.x marks WaveOutEvent obsolete as an alias of event-based WaveOut
        if (OperatingSystem.IsWindows()) return new WaveOutEvent();
#pragma warning restore CS0618
        if (OperatingSystem.IsLinux()) return new AlsaOut();
        if (OperatingSystem.IsMacOS()) return new MacOsAudioPlayer();
        throw new PlatformNotSupportedException(Loc.T("Services_Speech_PlaybackUnsupportedPlatform"));
    }

    /// <summary>Windows reads by file extension (mp3, wav, aiff); libsndfile on Linux and CoreAudio
    /// ExtAudioFile on macOS decode by content. The header guard runs first on every OS, so no native
    /// decoder ever parses a hostile WAV.</summary>
    internal static WaveStream OpenAudio(string path)
    {
        ThrowIfHostileWav(path);
        if (OperatingSystem.IsWindows()) return new AudioFileReader(path);
        if (OperatingSystem.IsLinux()) return new SoundFileReader(path);
        if (OperatingSystem.IsMacOS()) return new MacOsExtAudioWaveStream(path);
        throw new PlatformNotSupportedException(Loc.T("Services_Speech_PlaybackUnsupportedPlatform"));
    }

    const int MaxWavChunks = 1024;
    const int MaxFmtChunkBytes = 65536;

    // KSDATAFORMAT_SUBTYPE_PCM and KSDATAFORMAT_SUBTYPE_IEEE_FLOAT trailing 12 bytes
    static ReadOnlySpan<byte> WaveExtensibleGuidTail =>
        [0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>Managed pre-check of a WAV container and codec before any native decoder parses the file.
    /// Rejects RF64/BW64/W64 containers, all ADPCM/non-PCM codecs, duplicate/desynced chunks, and
    /// oversized frame math before the native library sees the bytes.</summary>
    internal static void ThrowIfHostileWav(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ThrowIfHostileWav(f, f.Length);
    }

    /// <summary>Byte-level form of the guard. <paramref name="fileLen"/> is the real file size.</summary>
    internal static void ThrowIfHostileWav(byte[] wav, long fileLen)
    {
        using var ms = new MemoryStream(wav, writable: false);
        ThrowIfHostileWav(ms, fileLen);
    }

    static void ThrowIfHostileWav(Stream stream, long fileLen)
    {
        Span<byte> head = stackalloc byte[12];
        var headRead = ReadExact(stream, head);
        if (headRead < 4) return;

        var magic = Encoding.ASCII.GetString(head[..4]);
        if (magic is "RF64" or "BW64" or "riff")
            throw new InvalidDataException(Loc.T("Services_Speech_WavDisallowedContainer", magic));

        if (magic is not ("RIFF" or "RIFX"))
            return; // non-RIFF audio (e.g. MP3, Ogg, FLAC)

        if (headRead < 12)
            throw new InvalidDataException(Loc.T("Services_Speech_WavTruncatedRiff"));

        if (Encoding.ASCII.GetString(head[8..12]) != "WAVE")
            return;

        bool big = magic == "RIFX";
        ushort U16(ReadOnlySpan<byte> buf, int o) => big
            ? BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(o, 2))
            : BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(o, 2));
        uint U32(ReadOnlySpan<byte> buf, int o) => big
            ? BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(o, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(o, 4));

        long walkLimit = Math.Min(stream.Length, OpenAiCompatibleProvider.MaxSpeechBytes);
        long pos = 12;
        int chunkCount = 0;
        byte[]? fmtBytes = null;
        long fmtSize = 0;
        long dataOffset = -1;
        long dataDeclared = 0;
        Span<byte> chunkHeader = stackalloc byte[8];

        while (pos + 8 <= walkLimit)
        {
            if (stream.Position != pos) stream.Position = pos;
            if (ReadExact(stream, chunkHeader) < 8) break;

            if (++chunkCount > MaxWavChunks)
                throw new InvalidDataException(Loc.T("Services_Speech_WavTooManyChunks"));

            var id = Encoding.ASCII.GetString(chunkHeader[..4]);
            long size = U32(chunkHeader, 4);
            long paddedSize = size + (size & 1L);
            long payloadStart = pos + 8L;
            long nextPos = payloadStart + paddedSize;

            if (id == "fmt ")
            {
                if (fmtBytes is not null)
                    throw new InvalidDataException(Loc.T("Services_Speech_WavDuplicateFmt"));
                if (size < 16 || size > MaxFmtChunkBytes || payloadStart + size > walkLimit)
                    throw new InvalidDataException(Loc.T("Services_Speech_WavInvalidFmtChunk"));
                fmtSize = size;
                fmtBytes = new byte[size];
                if (ReadExact(stream, fmtBytes) != size)
                    throw new InvalidDataException(Loc.T("Services_Speech_WavTruncatedFmtPayload"));
            }
            else if (id == "data")
            {
                if (dataOffset >= 0)
                    throw new InvalidDataException(Loc.T("Services_Speech_WavDuplicateData"));
                dataOffset = payloadStart;
                dataDeclared = size;
                if (nextPos > walkLimit) break;
            }
            else if (payloadStart + size > walkLimit || (nextPos <= payloadStart && size > 0))
            {
                throw new InvalidDataException(Loc.T("Services_Speech_WavChunkPastEnd", id));
            }
            else if (nextPos > walkLimit)
            {
                // Valid unpadded odd-length trailing metadata chunk at exact EOF.
                break;
            }

            pos = nextPos;
        }

        if (fmtBytes is null || dataOffset < 0)
            throw new InvalidDataException(Loc.T("Services_Speech_WavMissingChunks"));

        ValidateWavFormat(fmtBytes, fmtSize, dataOffset, dataDeclared, fileLen, big, U16, U32);
    }

    static void ValidateWavFormat(
        byte[] fmt, long fmtSize, long dataOffset, long dataDeclared, long fileLen, bool big,
        Func<ReadOnlySpan<byte>, int, ushort> u16, Func<ReadOnlySpan<byte>, int, uint> u32)
    {
        ushort tag = u16(fmt, 0);
        ushort channels = u16(fmt, 2);
        uint sampleRate = u32(fmt, 4);
        ushort blockAlign = u16(fmt, 12);
        ushort bits = u16(fmt, 14);

        if (channels == 0 || channels > 16 || sampleRate == 0 || blockAlign == 0 || bits == 0)
            throw new InvalidDataException(Loc.T("Services_Speech_WavInvalidFmtParams"));

        ushort codecTag = tag;
        if (tag == 0xFFFE) // WAVE_FORMAT_EXTENSIBLE
        {
            if (fmtSize < 40 || fmt.Length < 40)
                throw new InvalidDataException(Loc.T("Services_Speech_WavTruncatedExtensible"));
            ushort validBits = u16(fmt, 18);
            if (validBits > bits)
                throw new InvalidDataException(Loc.T("Services_Speech_WavInvalidValidBits"));
            var subFormat = fmt.AsSpan(24, 16);
            if (!subFormat[4..].SequenceEqual(WaveExtensibleGuidTail))
                throw new InvalidDataException(Loc.T("Services_Speech_WavUnsupportedSubformat"));
            uint subTag = u32(subFormat, 0);
            if (subTag is not (1u or 3u))
                throw new InvalidDataException(Loc.T("Services_Speech_WavUnsupportedExtensibleCodec", subTag));
            codecTag = (ushort)subTag;
        }

        if (codecTag is not (1 or 3))
            throw new InvalidDataException(Loc.T("Services_Speech_WavUnsupportedCodec", codecTag));

        if (codecTag == 1 && bits is not (8 or 16 or 24 or 32))
            throw new InvalidDataException(Loc.T("Services_Speech_WavUnsupportedPcmDepth", bits));
        if (codecTag == 3 && bits is not (32 or 64))
            throw new InvalidDataException(Loc.T("Services_Speech_WavUnsupportedFloatDepth", bits));

        long expectedBlockAlign = (long)channels * (bits / 8);
        if (blockAlign != expectedBlockAlign)
            throw new InvalidDataException(Loc.T("Services_Speech_WavInvalidBlockAlign"));

        long clamped = Math.Min(dataDeclared, Math.Max(0L, fileLen - dataOffset));
        if (clamped / blockAlign > int.MaxValue || clamped * 8L / ((long)bits * channels) > int.MaxValue)
            throw new InvalidDataException(Loc.T("Services_Speech_WavFrameOverflow"));
    }

    static int ReadExact(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>NAudio decodes these by file extension on Windows. shortcut: ogg, flac and pcm have no
    /// Windows decoder here, the play attempt fails with its own message; add a decoder when a provider
    /// returns one by default. On Linux libsndfile decodes them and only the extension is optimistic.</summary>
    internal static string Extension(string? mimeType)
    {
        var normalized = mimeType?.Trim().ToLowerInvariant() ?? "";
        var semi = normalized.IndexOf(';');
        if (semi >= 0) normalized = normalized[..semi].TrimEnd();
        return normalized switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
            "audio/aiff" or "audio/x-aiff" => ".aiff",
            "audio/ogg" or "audio/opus" => ".ogg",
            "audio/flac" => ".flac",
            "audio/webm" => ".webm",
            "audio/mp4" or "audio/m4a" or "audio/aac" => ".m4a",
            _ => ".mp3",
        };
    }
}
