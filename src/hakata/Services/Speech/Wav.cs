using System;
using System.IO;
using System.Text;

namespace Hakata.Services;

/// <summary>A canonical 44-byte RIFF header over raw PCM. Transcribers read the header, so it has to be right.</summary>
public static class Wav
{
    public const int HeaderBytes = 44;

    /// <summary>Playback seconds of a WAV file, read by walking its RIFF/WAVE chunks. 0 when invalid.</summary>
    public static double Seconds(byte[] wav)
    {
        if (wav is null || wav.Length < 12) return 0;
        if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F' ||
            wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E')
            return 0;

        uint byteRate = 0;
        uint dataBytes = 0;
        var foundFmt = false;
        var foundData = false;
        long pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var id0 = wav[pos];
            var id1 = wav[pos + 1];
            var id2 = wav[pos + 2];
            var id3 = wav[pos + 3];
            uint size = BitConverter.ToUInt32(wav, (int)(pos + 4));
            var payload = pos + 8;

            if (id0 == 'f' && id1 == 'm' && id2 == 't' && id3 == ' ')
            {
                if (size >= 16 && payload + 12 <= wav.Length)
                {
                    byteRate = BitConverter.ToUInt32(wav, (int)(payload + 8));
                    foundFmt = true;
                }
            }
            else if (id0 == 'd' && id1 == 'a' && id2 == 't' && id3 == 'a')
            {
                var remaining = Math.Max(0L, wav.Length - payload);
                dataBytes = size == uint.MaxValue ? 0u : (uint)Math.Min((long)size, remaining);
                foundData = true;
            }

            if (foundFmt && foundData) break;
            long padded = size + (size & 1L);
            long next = payload + padded;
            if (next <= pos || next > wav.Length) break;
            pos = next;
        }
        return foundFmt && foundData && byteRate > 0 && dataBytes > 0 ? dataBytes / (double)byteRate : 0;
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
