using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Hakata.Infrastructure;
using NAudio.Wave;

namespace Hakata.Services;

/// <summary>
/// Shared P/Invoke declarations and AudioToolbox / CoreFoundation layouts for native macOS audio capture,
/// decoding, and playback. Safe to load on all operating systems; native entry points are only invoked
/// behind <see cref="OperatingSystem.IsMacOS"/> guards.
/// </summary>
internal static class MacOsAudioToolbox
{
    const string AudioToolboxPath = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    internal const uint FormatLinearPcm = 0x6C70636D; // 'lpcm'
    internal const uint FormatFlagIsFloat = 1u << 0;
    internal const uint FormatFlagIsSignedInteger = 1u << 2;
    internal const uint FormatFlagIsPacked = 1u << 3;

    internal const uint ExtAudioPropFileDataFormat = 0x66666D74; // 'ffmt'
    internal const uint ExtAudioPropFileLengthFrames = 0x2366726D; // '#frm'
    internal const uint ExtAudioPropClientDataFormat = 0x63666D74; // 'cfmt'

    internal const uint AudioQueueParamVolume = 1u;
    internal const uint AudioQueuePropIsRunning = 0x6171726E; // 'aqrn'

    static readonly Guid WaveSubformatPcm = new("00000001-0000-0010-8000-00AA00389B71");
    static readonly Guid WaveSubformatIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    internal static readonly int OffsetAudioDataBytesCapacity =
        Marshal.OffsetOf<AudioQueueBufferLayout>(nameof(AudioQueueBufferLayout.AudioDataBytesCapacity)).ToInt32();
    internal static readonly int OffsetAudioData =
        Marshal.OffsetOf<AudioQueueBufferLayout>(nameof(AudioQueueBufferLayout.AudioData)).ToInt32();
    internal static readonly int OffsetAudioDataByteSize =
        Marshal.OffsetOf<AudioQueueBufferLayout>(nameof(AudioQueueBufferLayout.AudioDataByteSize)).ToInt32();

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioBufferList
    {
        public uint NumberBuffers;
        public AudioBuffer Buffer0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioQueueBufferLayout
    {
        public uint AudioDataBytesCapacity;
        public IntPtr AudioData;
        public uint AudioDataByteSize;
        public IntPtr UserData;
        public uint PacketDescriptionCapacity;
        public IntPtr PacketDescriptions;
        public uint PacketDescriptionCount;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void AudioQueueOutputCallbackProc(
        IntPtr inUserData,
        IntPtr inAQ,
        IntPtr inBuffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void AudioQueueInputCallbackProc(
        IntPtr inUserData,
        IntPtr inAQ,
        IntPtr inBuffer,
        IntPtr inStartTime,
        uint inNumberPacketDescriptions,
        IntPtr inPacketDescs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void AudioQueuePropertyListenerProc(
        IntPtr inUserData,
        IntPtr inAQ,
        uint inID);

    internal static AudioStreamBasicDescription BuildCanonical16BitPcmAsbd(double sampleRate, int channels)
    {
        uint ch = (uint)channels;
        uint bytesPerFrame = ch * 2u;
        return new AudioStreamBasicDescription
        {
            SampleRate = sampleRate,
            FormatId = FormatLinearPcm,
            FormatFlags = FormatFlagIsSignedInteger | FormatFlagIsPacked,
            BytesPerPacket = bytesPerFrame,
            FramesPerPacket = 1,
            BytesPerFrame = bytesPerFrame,
            ChannelsPerFrame = ch,
            BitsPerChannel = 16,
            Reserved = 0,
        };
    }

    internal static AudioStreamBasicDescription BuildPcmAsbd(WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (format.SampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(format), "Sample rate must be positive.");
        if (format.Channels is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(format), "Channel count must be between 1 and 16.");

        var encoding = format.Encoding;
        if (encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == WaveSubformatPcm)
                encoding = WaveFormatEncoding.Pcm;
            else if (ext.SubFormat == WaveSubformatIeeeFloat)
                encoding = WaveFormatEncoding.IeeeFloat;
        }

        uint formatFlags;
        switch (encoding)
        {
            case WaveFormatEncoding.Pcm:
                formatFlags = format.BitsPerSample switch
                {
                    8 => FormatFlagIsPacked,
                    16 or 24 or 32 => FormatFlagIsSignedInteger | FormatFlagIsPacked,
                    _ => throw new NotSupportedException($"Unsupported PCM bit depth {format.BitsPerSample}."),
                };
                break;

            case WaveFormatEncoding.IeeeFloat:
                formatFlags = format.BitsPerSample switch
                {
                    32 or 64 => FormatFlagIsFloat | FormatFlagIsPacked,
                    _ => throw new NotSupportedException($"Unsupported IEEE float bit depth {format.BitsPerSample}."),
                };
                break;

            default:
                throw new NotSupportedException($"Unsupported audio encoding {format.Encoding}.");
        }

        uint channels = (uint)format.Channels;
        uint bitsPerChannel = (uint)format.BitsPerSample;
        uint bytesPerFrame = channels * (bitsPerChannel / 8u);
        if (bytesPerFrame == 0 || format.BlockAlign != bytesPerFrame)
            bytesPerFrame = (uint)Math.Max(1, format.BlockAlign);

        return new AudioStreamBasicDescription
        {
            SampleRate = format.SampleRate,
            FormatId = FormatLinearPcm,
            FormatFlags = formatFlags,
            BytesPerPacket = bytesPerFrame,
            FramesPerPacket = 1,
            BytesPerFrame = bytesPerFrame,
            ChannelsPerFrame = channels,
            BitsPerChannel = bitsPerChannel,
            Reserved = 0,
        };
    }

    internal static IntPtr CreateFileUrl(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var utf8 = Encoding.UTF8.GetBytes(fullPath);
        return CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, utf8, utf8.Length, 0);
    }

    [DllImport(CoreFoundationPath)]
    internal static extern IntPtr CFURLCreateFromFileSystemRepresentation(
        IntPtr allocator,
        byte[] buffer,
        nint bufLen,
        byte isDirectory);

    [DllImport(CoreFoundationPath)]
    internal static extern void CFRelease(IntPtr cf);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileOpenURL(IntPtr inFileRef, out IntPtr outExtAudioFile);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileDispose(IntPtr inExtAudioFile);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileGetProperty(
        IntPtr inExtAudioFile,
        uint inPropertyID,
        ref uint ioPropertyDataSize,
        out AudioStreamBasicDescription outPropertyData);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileGetProperty(
        IntPtr inExtAudioFile,
        uint inPropertyID,
        ref uint ioPropertyDataSize,
        out long outPropertyData);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileSetProperty(
        IntPtr inExtAudioFile,
        uint inPropertyID,
        uint inPropertyDataSize,
        ref AudioStreamBasicDescription inPropertyData);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileRead(
        IntPtr inExtAudioFile,
        ref uint ioNumberFrames,
        ref AudioBufferList ioData);

    [DllImport(AudioToolboxPath)]
    internal static extern int ExtAudioFileSeek(IntPtr inExtAudioFile, long inFrameOffset);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueNewOutput(
        ref AudioStreamBasicDescription inFormat,
        IntPtr inCallbackProc,
        IntPtr inUserData,
        IntPtr inCallbackRunLoop,
        IntPtr inCallbackRunLoopMode,
        uint inFlags,
        out IntPtr outAQ);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueNewInput(
        ref AudioStreamBasicDescription inFormat,
        IntPtr inCallbackProc,
        IntPtr inUserData,
        IntPtr inCallbackRunLoop,
        IntPtr inCallbackRunLoopMode,
        uint inFlags,
        out IntPtr outAQ);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueAllocateBuffer(
        IntPtr inAQ,
        uint inBufferByteSize,
        out IntPtr outBuffer);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueEnqueueBuffer(
        IntPtr inAQ,
        IntPtr inBuffer,
        uint inNumPacketDescs,
        IntPtr inPacketDescs);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueStart(IntPtr inAQ, IntPtr inStartTime);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueuePause(IntPtr inAQ);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueStop(IntPtr inAQ, byte inImmediate);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueDispose(IntPtr inAQ, byte inImmediate);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueSetParameter(IntPtr inAQ, uint inParamID, float inValue);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueAddPropertyListener(
        IntPtr inAQ,
        uint inID,
        IntPtr inProc,
        IntPtr inUserData);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueRemovePropertyListener(
        IntPtr inAQ,
        uint inID,
        IntPtr inProc,
        IntPtr inUserData);

    [DllImport(AudioToolboxPath)]
    internal static extern int AudioQueueGetProperty(
        IntPtr inAQ,
        uint inID,
        out uint outData,
        ref uint ioDataSize);
}

/// <summary>
/// Decodes audio files on macOS to canonical 16-bit interleaved PCM using Apple's
/// <c>AudioToolbox.framework</c> Extended Audio File Services.
/// </summary>
internal sealed class MacOsExtAudioWaveStream : WaveStream
{
    readonly WaveFormat waveFormat;
    readonly long totalFrames;
    readonly long lengthBytes;
    IntPtr extAudioFile;
    long positionBytes;
    int disposed;

    public MacOsExtAudioWaveStream(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(Loc.T("Services_Speech_PlaybackUnsupportedPlatform"));
        if (!File.Exists(path))
            throw new FileNotFoundException("Audio file not found.", path);

        IntPtr cfUrl = MacOsAudioToolbox.CreateFileUrl(path);
        if (cfUrl == IntPtr.Zero)
            throw new IOException("Could not create CoreFoundation file URL for audio file.");

        IntPtr handle = IntPtr.Zero;
        try
        {
            int openStatus = MacOsAudioToolbox.ExtAudioFileOpenURL(cfUrl, out handle);
            if (openStatus != 0 || handle == IntPtr.Zero)
                throw new InvalidDataException($"ExtAudioFileOpenURL failed with OSStatus {openStatus}.");
        }
        finally
        {
            MacOsAudioToolbox.CFRelease(cfUrl);
        }

        try
        {
            uint asbdSize = (uint)Marshal.SizeOf<MacOsAudioToolbox.AudioStreamBasicDescription>();
            int fmtStatus = MacOsAudioToolbox.ExtAudioFileGetProperty(
                handle,
                MacOsAudioToolbox.ExtAudioPropFileDataFormat,
                ref asbdSize,
                out MacOsAudioToolbox.AudioStreamBasicDescription fileFormat);
            if (fmtStatus != 0)
                throw new InvalidDataException($"ExtAudioFileGetProperty(FileDataFormat) failed with OSStatus {fmtStatus}.");

            if (!double.IsFinite(fileFormat.SampleRate) || fileFormat.SampleRate <= 0 ||
                fileFormat.ChannelsPerFrame is < 1 or > 16)
            {
                throw new InvalidDataException("Audio file has invalid sample rate or channel count.");
            }

            int sampleRate = (int)Math.Clamp(Math.Round(fileFormat.SampleRate), 1, 384000);
            int channels = (int)fileFormat.ChannelsPerFrame;

            var clientFormat = MacOsAudioToolbox.BuildCanonical16BitPcmAsbd(sampleRate, channels);
            int setStatus = MacOsAudioToolbox.ExtAudioFileSetProperty(
                handle,
                MacOsAudioToolbox.ExtAudioPropClientDataFormat,
                (uint)Marshal.SizeOf<MacOsAudioToolbox.AudioStreamBasicDescription>(),
                ref clientFormat);
            if (setStatus != 0)
                throw new InvalidDataException($"ExtAudioFileSetProperty(ClientDataFormat) failed with OSStatus {setStatus}.");

            uint framesSize = sizeof(long);
            int lenStatus = MacOsAudioToolbox.ExtAudioFileGetProperty(
                handle,
                MacOsAudioToolbox.ExtAudioPropFileLengthFrames,
                ref framesSize,
                out long frames);
            if (lenStatus != 0 || frames < 0)
                frames = 0;

            waveFormat = new WaveFormat(sampleRate, 16, channels);
            totalFrames = frames;
            try
            {
                lengthBytes = checked(frames * waveFormat.BlockAlign);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("Audio file frame count overflows byte length.", ex);
            }
            extAudioFile = handle;
            handle = IntPtr.Zero;
        }
        finally
        {
            if (handle != IntPtr.Zero)
                MacOsAudioToolbox.ExtAudioFileDispose(handle);
        }
    }

    ~MacOsExtAudioWaveStream() => Dispose(false);

    public override WaveFormat WaveFormat => waveFormat;

    public override long Length => lengthBytes;

    public override long Position
    {
        get => positionBytes;
        set
        {
            ObjectDisposedException.ThrowIf(System.Threading.Volatile.Read(ref disposed) != 0, this);
            long clampedBytes = Math.Clamp(value, 0, lengthBytes);
            long frameOffset = clampedBytes / waveFormat.BlockAlign;
            int status = MacOsAudioToolbox.ExtAudioFileSeek(extAudioFile, frameOffset);
            if (status != 0)
                throw new IOException($"ExtAudioFileSeek failed with OSStatus {status}.");
            positionBytes = frameOffset * waveFormat.BlockAlign;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset + count > buffer.Length)
            throw new ArgumentException("Offset and count exceed buffer length.");
        ObjectDisposedException.ThrowIf(System.Threading.Volatile.Read(ref disposed) != 0, this);

        int blockAlign = waveFormat.BlockAlign;
        int framesRequested = count / blockAlign;
        if (framesRequested <= 0)
            return 0;

        int framesReadTotal = 0;
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            IntPtr basePtr = pin.AddrOfPinnedObject();
            while (framesReadTotal < framesRequested)
            {
                uint framesThisRead = (uint)(framesRequested - framesReadTotal);
                var bufferList = new MacOsAudioToolbox.AudioBufferList
                {
                    NumberBuffers = 1,
                    Buffer0 = new MacOsAudioToolbox.AudioBuffer
                    {
                        NumberChannels = (uint)waveFormat.Channels,
                        DataByteSize = framesThisRead * (uint)blockAlign,
                        Data = basePtr + offset + (framesReadTotal * blockAlign),
                    },
                };

                int status = MacOsAudioToolbox.ExtAudioFileRead(extAudioFile, ref framesThisRead, ref bufferList);
                if (status != 0)
                    throw new IOException($"ExtAudioFileRead failed with OSStatus {status}.");

                if (framesThisRead == 0)
                    break;

                framesReadTotal += (int)framesThisRead;
            }
        }
        finally
        {
            pin.Free();
        }

        int bytesRead = framesReadTotal * blockAlign;
        positionBytes += bytesRead;
        return bytesRead;
    }

    protected override void Dispose(bool disposing)
    {
        if (System.Threading.Interlocked.Exchange(ref disposed, 1) == 0)
        {
            IntPtr handle = System.Threading.Interlocked.Exchange(ref extAudioFile, IntPtr.Zero);
            if (handle != IntPtr.Zero && OperatingSystem.IsMacOS())
                MacOsAudioToolbox.ExtAudioFileDispose(handle);
        }

        base.Dispose(disposing);
    }
}
