using System;
using System.Runtime.InteropServices;
using System.Threading;
using Hakata.Infrastructure;
using NAudio.Wave;

namespace Hakata.Services;

/// <summary>
/// Native macOS microphone capture backed by Apple's <c>AudioToolbox.framework</c>
/// <c>AudioQueueNewInput</c>. Defaults to 16 kHz mono 16-bit PCM with three queued buffers.
/// </summary>
internal sealed class MacOsAudioQueueWaveIn : IWaveIn
{
    const int BufferCount = 3;

    static readonly MacOsAudioToolbox.AudioQueueInputCallbackProc InputCallbackDelegate = OnInputCallback;
    static readonly IntPtr InputCallbackPtr = Marshal.GetFunctionPointerForDelegate(InputCallbackDelegate);

    readonly Lock teardownLock = new();
    readonly IntPtr[] buffers = new IntPtr[BufferCount];

    byte[] callbackBuffer = [];
    IntPtr queueHandle;
    IntPtr selfHandlePtr;
    int recording;
    int tearingDown;
    int stopEmitted;
    int disposed;
    Exception? pendingException;

    public WaveFormat WaveFormat { get; set; } = new(MicrophoneRecorder.SampleRate, 16, 1);

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Volatile.Read(ref recording) != 0)
            return;
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(Loc.T("Services_Speech_MicUnsupportedPlatform"));

        var format = WaveFormat;
        var asbd = MacOsAudioToolbox.BuildPcmAsbd(format);
        int blockAlign = Math.Max(1, format.BlockAlign);
        int rawBytes = Math.Max(format.AverageBytesPerSecond / 10, blockAlign);
        int alignedBytes = ((rawBytes + blockAlign - 1) / blockAlign) * blockAlign;
        int bufferSize = Math.Clamp(alignedBytes, Math.Max(1024, blockAlign), 32768);
        bufferSize = Math.Max(blockAlign, (bufferSize / blockAlign) * blockAlign);

        lock (teardownLock)
        {
            if (Volatile.Read(ref recording) != 0)
                return;

            callbackBuffer = new byte[bufferSize];
            Volatile.Write(ref tearingDown, 0);
            Volatile.Write(ref stopEmitted, 0);
            Volatile.Write(ref pendingException, null);

            var gcHandle = GCHandle.Alloc(this);
            IntPtr handlePtr = GCHandle.ToIntPtr(gcHandle);
            Volatile.Write(ref selfHandlePtr, handlePtr);

            IntPtr queue = IntPtr.Zero;
            bool attached = false;
            try
            {
                int newStatus = MacOsAudioToolbox.AudioQueueNewInput(
                    ref asbd,
                    InputCallbackPtr,
                    handlePtr,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0,
                    out queue);
                if (newStatus != 0 || queue == IntPtr.Zero)
                    throw new InvalidOperationException($"AudioQueueNewInput failed with OSStatus {newStatus}.");

                Volatile.Write(ref queueHandle, queue);
                attached = true;

                for (int i = 0; i < BufferCount; i++)
                {
                    int allocStatus = MacOsAudioToolbox.AudioQueueAllocateBuffer(queue, (uint)bufferSize, out IntPtr buf);
                    if (allocStatus != 0 || buf == IntPtr.Zero)
                        throw new InvalidOperationException($"AudioQueueAllocateBuffer failed with OSStatus {allocStatus}.");
                    buffers[i] = buf;

                    int enqueueStatus = MacOsAudioToolbox.AudioQueueEnqueueBuffer(queue, buf, 0, IntPtr.Zero);
                    if (enqueueStatus != 0)
                        throw new InvalidOperationException($"AudioQueueEnqueueBuffer failed with OSStatus {enqueueStatus}.");
                }

                Volatile.Write(ref recording, 1);
                int startStatus = MacOsAudioToolbox.AudioQueueStart(queue, IntPtr.Zero);
                if (startStatus != 0)
                    throw new InvalidOperationException($"AudioQueueStart failed with OSStatus {startStatus}.");
            }
            catch
            {
                Volatile.Write(ref recording, 0);
                Volatile.Write(ref tearingDown, 1);
                if (attached)
                {
                    TeardownQueueCore();
                }
                else
                {
                    IntPtr h = Interlocked.Exchange(ref selfHandlePtr, IntPtr.Zero);
                    if (h != IntPtr.Zero)
                        GCHandle.FromIntPtr(h).Free();
                }
                throw;
            }
        }
    }

    public void StopRecording()
    {
        Interlocked.Exchange(ref recording, 0);
        Interlocked.Exchange(ref tearingDown, 1);

        bool hadQueue = TeardownQueue();
        if (hadQueue && Interlocked.Exchange(ref stopEmitted, 1) == 0)
            RecordingStopped?.Invoke(this, new StoppedEventArgs(Volatile.Read(ref pendingException)));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        StopRecording();
        GC.SuppressFinalize(this);
    }

    ~MacOsAudioQueueWaveIn()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Interlocked.Exchange(ref recording, 0);
            Interlocked.Exchange(ref tearingDown, 1);
            TeardownQueue();
        }
    }

    bool TeardownQueue()
    {
        lock (teardownLock)
        {
            return TeardownQueueCore();
        }
    }

    bool TeardownQueueCore()
    {
        IntPtr queue = Interlocked.Exchange(ref queueHandle, IntPtr.Zero);
        if (queue != IntPtr.Zero && OperatingSystem.IsMacOS())
        {
            MacOsAudioToolbox.AudioQueueStop(queue, 1);
            MacOsAudioToolbox.AudioQueueDispose(queue, 1);
        }

        Array.Clear(buffers);

        // Free GCHandle strictly after AudioQueueDispose returns so no callback can dereference it.
        IntPtr h = Interlocked.Exchange(ref selfHandlePtr, IntPtr.Zero);
        if (h != IntPtr.Zero)
            GCHandle.FromIntPtr(h).Free();

        return queue != IntPtr.Zero;
    }

    void SignalStopFromCallback()
    {
        Interlocked.Exchange(ref recording, 0);
        ThreadPool.QueueUserWorkItem(static state => ((MacOsAudioQueueWaveIn)state!).StopRecording(), this);
    }

    static void OnInputCallback(
        IntPtr inUserData,
        IntPtr inAQ,
        IntPtr inBuffer,
        IntPtr inStartTime,
        uint inNumberPacketDescriptions,
        IntPtr inPacketDescs)
    {
        if (inUserData == IntPtr.Zero || inBuffer == IntPtr.Zero)
            return;

        if (GCHandle.FromIntPtr(inUserData).Target is not MacOsAudioQueueWaveIn waveIn)
            return;

        if (Volatile.Read(ref waveIn.tearingDown) != 0 || Volatile.Read(ref waveIn.recording) == 0)
            return;

        int bytesRecorded = Marshal.ReadInt32(inBuffer, MacOsAudioToolbox.OffsetAudioDataByteSize);
        IntPtr dataPtr = Marshal.ReadIntPtr(inBuffer, MacOsAudioToolbox.OffsetAudioData);
        if (bytesRecorded > 0 && dataPtr != IntPtr.Zero)
        {
            if (waveIn.callbackBuffer.Length < bytesRecorded)
                waveIn.callbackBuffer = new byte[bytesRecorded];

            Marshal.Copy(dataPtr, waveIn.callbackBuffer, 0, bytesRecorded);
            try
            {
                waveIn.DataAvailable?.Invoke(waveIn, new WaveInEventArgs(waveIn.callbackBuffer, bytesRecorded));
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref waveIn.pendingException, ex, null);
                waveIn.SignalStopFromCallback();
                return;
            }
        }

        if (Volatile.Read(ref waveIn.tearingDown) != 0 || Volatile.Read(ref waveIn.recording) == 0)
            return;

        int enqueueStatus = MacOsAudioToolbox.AudioQueueEnqueueBuffer(inAQ, inBuffer, 0, IntPtr.Zero);
        if (enqueueStatus != 0 &&
            Volatile.Read(ref waveIn.tearingDown) == 0 &&
            Volatile.Read(ref waveIn.recording) != 0)
        {
            Interlocked.CompareExchange(
                ref waveIn.pendingException,
                new InvalidOperationException($"AudioQueueEnqueueBuffer failed with OSStatus {enqueueStatus}."),
                null);
            waveIn.SignalStopFromCallback();
        }
    }
}
