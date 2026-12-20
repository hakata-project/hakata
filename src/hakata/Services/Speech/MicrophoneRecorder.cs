using System;
using System.IO;
using System.Threading;
using Hakata.Infrastructure;
using NAudio.Wave;
using NAudio.Wave.Alsa;

namespace Hakata.Services;

/// <summary>Reason an <see cref="IAudioRecorder"/> stopped capturing audio.</summary>
public enum AudioStopReason { Normal, DeviceError, MaxDurationReached }

/// <summary>Microphone capture, feeding the mic button that dictates the source text.</summary>
public interface IAudioRecorder : IDisposable
{
    bool IsRecording { get; }

    /// <summary>Raised when capture stops (unexpected device error, max duration limit, or normal stop).</summary>
    event Action<AudioStopReason, Exception?>? RecordingStopped { add { } remove { } }

    /// <summary>Opens the default input device; throws when there is none, or Windows refuses the permission.</summary>
    void Start();

    /// <summary>Closes the device and returns everything captured as a WAV file.</summary>
    byte[] Stop();
}

/// <summary>
/// Records 16 kHz mono 16-bit PCM: the one shape every speech-to-text endpoint accepts, and about
/// 1.9 MB per minute. The device is opened on Start, so a headless run never touches the sound card.
/// </summary>
public sealed class MicrophoneRecorder : IAudioRecorder
{
    public const int SampleRate = 16000;
    const int Bits = 16;
    const int Channels = 1;

    /// <summary>Five minutes of 16 kHz mono 16-bit PCM; past that a take stops automatically.</summary>
    public const int MaxPcm = SampleRate * 2 * 60 * 5;

    sealed class RecordingSession(IWaveIn mic, MemoryStream buffer)
    {
        public readonly IWaveIn Mic = mic;
        public readonly MemoryStream Buffer = buffer;
        public readonly ManualResetEventSlim StoppedSignal = new(false);
        public readonly object BufferLock = new(); // NAudio's DataAvailable thread vs Stop()'s ToArray
        public bool Recording = true;
        public volatile bool StopRequested;
        public volatile bool MaxDurationReached;
        public volatile bool Ended;
        public int StopEmitted;
        public EventHandler<WaveInEventArgs>? DataHandler;
        public EventHandler<StoppedEventArgs>? StoppedHandler;
    }

    RecordingSession? active;
    readonly Lock stateLock = new();

    public event Action<AudioStopReason, Exception?>? RecordingStopped;

    public bool IsRecording { get { lock (stateLock) return active is { Ended: false }; } }

    /// <summary>The capture backend is per-OS - WinMM WaveInEvent on Windows, ALSA on Linux, and
    /// AudioQueue on macOS - so nothing above this point knows which one it got.</summary>
    static IWaveIn NewMic(WaveFormat format)
    {
#pragma warning disable CS0618 // NAudio 3.x marks WaveInEvent obsolete as an alias of event-based WaveIn
        if (OperatingSystem.IsWindows()) return new WaveInEvent { WaveFormat = format };
#pragma warning restore CS0618
        if (OperatingSystem.IsLinux()) return new AlsaIn { WaveFormat = format };
        if (OperatingSystem.IsMacOS()) return new MacOsAudioQueueWaveIn { WaveFormat = format };
        throw new PlatformNotSupportedException(Loc.T("Services_Speech_MicUnsupportedPlatform"));
    }

    public void Start()
    {
        RecordingSession? stale = null;
        lock (stateLock)
        {
            if (active is { Ended: false }) return;
            if (active is not null)
            {
                stale = active;
                active = null;
            }
        }
        if (stale is not null) CleanupSession(stale);

        lock (stateLock)
        {
            if (active is { Ended: false }) return;
            var mic = NewMic(new WaveFormat(SampleRate, Bits, Channels));
            var buffer = new MemoryStream();
            var session = new RecordingSession(mic, buffer);

            session.DataHandler = (_, e) =>
            {
                var hitMax = false;
                lock (session.BufferLock)
                {
                    if (!session.Recording) return;
                    var room = MaxPcm - (int)session.Buffer.Length;
                    if (room > 0) session.Buffer.Write(e.Buffer, 0, Math.Min(e.BytesRecorded, room));
                    if (session.Buffer.Length >= MaxPcm)
                    {
                        session.Recording = false;
                        hitMax = true;
                    }
                }
                if (hitMax)
                {
                    session.MaxDurationReached = true;
                    session.Ended = true;
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { mic.StopRecording(); }
                        catch (Exception)
                        {
                            try { session.StoppedSignal.Set(); } catch (ObjectDisposedException) { }
                            if (Interlocked.Exchange(ref session.StopEmitted, 1) == 0)
                                RecordingStopped?.Invoke(AudioStopReason.MaxDurationReached, null);
                        }
                    });
                }
            };

            session.StoppedHandler = (_, e) =>
            {
                session.Ended = true;
                try { session.StoppedSignal.Set(); } catch (ObjectDisposedException) { }
                if (Interlocked.Exchange(ref session.StopEmitted, 1) == 0)
                {
                    var reason = session.MaxDurationReached ? AudioStopReason.MaxDurationReached
                        : session.StopRequested ? AudioStopReason.Normal
                        : AudioStopReason.DeviceError;
                    var ex = reason == AudioStopReason.DeviceError ? e.Exception : null;
                    RecordingStopped?.Invoke(reason, ex);
                }
            };

            mic.DataAvailable += session.DataHandler;
            mic.RecordingStopped += session.StoppedHandler;
            try
            {
                mic.StartRecording();
            }
            catch
            {
                lock (session.BufferLock) session.Recording = false;
                mic.DataAvailable -= session.DataHandler;
                mic.RecordingStopped -= session.StoppedHandler;
                try { mic.Dispose(); } catch (Exception) { }
                buffer.Dispose();
                session.StoppedSignal.Dispose();
                throw; // no device or no permission: the caller reports it, nothing is left half open
            }
            active = session;
        }
    }

    public byte[] Stop()
    {
        RecordingSession? session;
        lock (stateLock)
        {
            session = active;
            active = null;
        }
        if (session is null) return Wav.FromPcm([], SampleRate, Channels, Bits);
        var audio = CleanupSession(session);
        return Wav.FromPcm(audio, SampleRate, Channels, Bits);
    }

    static byte[] CleanupSession(RecordingSession session)
    {
        session.StopRequested = true;
        session.Ended = true;
        if (!session.StoppedSignal.IsSet)
        {
            try { session.Mic.StopRecording(); } catch (Exception) { /* already stopped by the OS */ }
            try { session.StoppedSignal.Wait(200); } catch (ObjectDisposedException) { }
        }
        byte[] audio;
        // Stop callbacks from touching buffer before disposing it: a late audio thread callback
        // waiting on BufferLock must see Recording == false instead of hitting a disposed stream.
        lock (session.BufferLock)
        {
            session.Recording = false;
            audio = session.Buffer.ToArray();
        }
        if (session.DataHandler is not null)
            session.Mic.DataAvailable -= session.DataHandler;
        if (session.StoppedHandler is not null)
            session.Mic.RecordingStopped -= session.StoppedHandler;
        try { session.Mic.Dispose(); } catch (Exception) { /* disconnected mic must not drop buffered WAV */ }
        session.Buffer.Dispose();
        session.StoppedSignal.Dispose();
        return audio;
    }

    public void Dispose() => Stop();
}
