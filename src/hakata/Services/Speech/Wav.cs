using System;
using System.IO;
using System.Text;

namespace Hakata.Services;

/// <summary>A canonical 44-byte RIFF header over raw PCM. Transcribers read the header, so it has to be right.</summary>
public static class Wav
{
    public const int HeaderBytes = 44;

    /// <summary>Playback seconds of a WAV file, read from its own header. 0 when the header is not one.</summary>
    public static double Seconds(byte[] wav)
    {
        if (wav.Length < HeaderBytes || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") return 0;
        var byteRate = BitConverter.ToInt32(wav, 28);
        var dataBytes = BitConverter.ToInt32(wav, 40);
        return byteRate > 0 && dataBytes > 0 ? dataBytes / (double)byteRate : 0;
    }

    public static byte[] FromPcm(byte[] pcm, int sampleRate, int channels, int bits)
    {
        var blockAlign = channels * bits / 8;
        using var stream = new MemoryStream(HeaderBytes + pcm.Length);
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8);
        w.Write(36 + pcm.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);                                  // PCM chunk size
        w.Write((short)1);                            // format: PCM
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * blockAlign);             // byte rate
        w.Write((short)blockAlign);
        w.Write((short)bits);
        w.Write("data"u8);
        w.Write(pcm.Length);
        w.Write(pcm);
        w.Flush();
        return stream.ToArray();
    }
}
