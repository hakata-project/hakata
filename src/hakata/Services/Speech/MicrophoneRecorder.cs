using System;
using System.IO;
using System.Threading;
using Hakata.Infrastructure;
using NAudio.Wave;
using NAudio.Wave.Alsa;

namespace Hakata.Services;

/// <summary>Microphone capture, feeding the mic button that dictates the source text.</summary>
public interface IAudioRecorder : IDisposable
{
    bool IsRecording { get; }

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

    IWaveIn? device;
    MemoryStream? pcm;
    bool recording;
    readonly Lock stateLock = new();
    readonly object bufferLock = new(); // NAudio's DataAvailable thread vs Stop()'s ToArray

    public bool IsRecording { get { lock (stateLock) return device is not null; } }

    /// <summary>Five minutes of 16 kHz mono 16-bit PCM; past that a take is clipped, never buffered whole.</summary>
    const int MaxPcm = SampleRate * 2 * 60 * 5;

    /// <summary>The capture backend is per-OS - WinMM on Windows, ALSA on Linux - so nothing above this
    /// point knows which one it got. shortcut: no macOS backend (NAudio.MacOS is not referenced), the
    /// mic reports itself unavailable there.</summary>
    static IWaveIn NewMic(WaveFormat format)
    {
        if (OperatingSystem.IsWindows()) return new WaveIn { WaveFormat = format };
        if (OperatingSystem.IsLinux()) return new AlsaIn { WaveFormat = format };
        throw new PlatformNotSupportedException(Loc.T("Services_Speech_MicUnsupportedPlatform"));
    }

    public void Start()
    {
        lock (stateLock)
        {
            if (device is not null) return;
            var buffer = new MemoryStream();
            var mic = NewMic(new WaveFormat(SampleRate, Bits, Channels));
            lock (bufferLock) recording = true;
            mic.DataAvailable += (_, e) =>
            {
                lock (bufferLock)
                {
                    if (!recording) return;
                    var room = MaxPcm - (int)buffer.Length;
                    if (room > 0) buffer.Write(e.Buffer, 0, Math.Min(e.BytesRecorded, room));
                }
            };
            try
            {
                mic.StartRecording();
            }
            catch
            {
                lock (bufferLock) recording = false;
                mic.Dispose();
                buffer.Dispose();
                throw; // no device or no permission: the caller reports it, nothing is left half open
            }
            device = mic;
            pcm = buffer;
        }
    }

    public byte[] Stop()
    {
        MemoryStream? buffer;
        IWaveIn? mic;
        lock (stateLock)
        {
            buffer = pcm;
            mic = device;
            pcm = null;
            device = null;
        }
        if (mic is null || buffer is null) return Wav.FromPcm([], SampleRate, Channels, Bits);

        try { mic.StopRecording(); } catch (Exception) { /* already stopped by the OS */ }
        byte[] audio;
        // Stop callbacks from touching buffer before disposing it: a late audio thread callback
        // waiting on bufferLock must see recording == false instead of hitting a disposed stream.
        lock (bufferLock)
        {
            recording = false;
            audio = buffer.ToArray();
        }
        mic.Dispose();
        buffer.Dispose();
        return Wav.FromPcm(audio, SampleRate, Channels, Bits);
    }

    public void Dispose() => Stop();
}
