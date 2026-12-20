using System;
using System.Runtime.InteropServices;
using System.Threading;
using Hakata.Infrastructure;
using NAudio.Wave;

namespace Hakata.Services;

/// <summary>
/// Native macOS audio output player backed by Apple's <c>AudioToolbox.framework</c> Audio Queue Services.
/// Supports both integer PCM and IEEE float formats, drains buffered audio cleanly at EOF, and observes
/// <c>kAudioQueueProperty_IsRunning</c> for playback completion.
/// </summary>
internal sealed class MacOsAudioPlayer : IWavePlayer
{
    const int BufferCount = 3;

    static readonly MacOsAudioToolbox.AudioQueueOutputCallbackProc OutputCallbackDelegate = OnOutputCallback;
    static readonly IntPtr OutputCallbackPtr = Marshal.GetFunctionPointerForDelegate(OutputCallbackDelegate);

    static readonly MacOsAudioToolbox.AudioQueuePropertyListenerProc PropertyListenerDelegate = OnPropertyChanged;
    static readonly IntPtr PropertyListenerPtr = Marshal.GetFunctionPointerForDelegate(PropertyListenerDelegate);

    readonly Lock teardownLock = new();
    readonly IntPtr[] buffers = new IntPtr[BufferCount];

    IWaveProvider? waveProvider;
    MacOsAudioToolbox.AudioStreamBasicDescription activeAsbd;
    int activeBufferSize;
    byte[] scratchBuffer = [];

    IntPtr queueHandle;
    IntPtr selfHandlePtr;
    float volume = 1.0f;
    int playbackState = (int)PlaybackState.Stopped;
    int eofReached;
    int stopRequested;
    int stopNotified;
    int tearingDown;
    int disposed;
    Exception? pendingException;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public PlaybackState PlaybackState => (PlaybackState)Volatile.Read(ref playbackState);

    public float Volume
    {
        get => Volatile.Read(ref volume);
        set
        {
            float clamped = Math.Clamp(value, 0.0f, 1.0f);
            Volatile.Write(ref volume, clamped);
            lock (teardownLock)
            {
                IntPtr queue = Volatile.Read(ref queueHandle);
                if (queue != IntPtr.Zero && OperatingSystem.IsMacOS())
                    MacOsAudioToolbox.AudioQueueSetParameter(queue, MacOsAudioToolbox.AudioQueueParamVolume, clamped);
            }
        }
    }

    public WaveFormat OutputWaveFormat => waveProvider?.WaveFormat
        ?? throw new InvalidOperationException("Init must be called before querying OutputWaveFormat.");

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(Loc.T("Services_Speech_PlaybackUnsupportedPlatform"));

        Stop();

        var format = waveProvider.WaveFormat;
        var asbd = MacOsAudioToolbox.BuildPcmAsbd(format);
        int blockAlign = Math.Max(1, format.BlockAlign);
        int rawBytes = Math.Max(format.AverageBytesPerSecond / 10, blockAlign);
        int alignedBytes = ((rawBytes + blockAlign - 1) / blockAlign) * blockAlign;
        int bufferSize = Math.Clamp(alignedBytes, Math.Max(1024, blockAlign), 65536);
        bufferSize = Math.Max(blockAlign, (bufferSize / blockAlign) * blockAlign);

        lock (teardownLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            this.waveProvider = waveProvider;
            activeAsbd = asbd;
            activeBufferSize = bufferSize;
            scratchBuffer = new byte[bufferSize];

            CreateQueueCore();
        }
    }

    public void Play()
    {
        bool notifyEmpty = false;
        Exception? emptyException = null;

        lock (teardownLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (waveProvider is null)
                throw new InvalidOperationException("Init must be called before Play.");

            var current = (PlaybackState)Volatile.Read(ref playbackState);
            if (current == PlaybackState.Playing)
                return;

            if (current == PlaybackState.Paused)
            {
                IntPtr pausedQueue = Volatile.Read(ref queueHandle);
                if (pausedQueue != IntPtr.Zero)
                {
                    int resumeStatus = MacOsAudioToolbox.AudioQueueStart(pausedQueue, IntPtr.Zero);
                    if (resumeStatus != 0)
                    {
                        Volatile.Write(ref playbackState, (int)PlaybackState.Stopped);
                        TeardownQueueCore();
                        throw new InvalidOperationException($"AudioQueueStart failed with OSStatus {resumeStatus}.");
                    }

                    Volatile.Write(ref playbackState, (int)PlaybackState.Playing);
                    return;
                }
            }

            if (Volatile.Read(ref queueHandle) == IntPtr.Zero)
                CreateQueueCore();

            Volatile.Write(ref eofReached, 0);
            Volatile.Write(ref stopRequested, 0);
            Volatile.Write(ref stopNotified, 0);
            Volatile.Write(ref tearingDown, 0);
            Volatile.Write(ref pendingException, null);

            IntPtr queue = Volatile.Read(ref queueHandle);
            int enqueuedCount = 0;
            for (int i = 0; i < BufferCount; i++)
            {
                int bytesRead = ReadFromProvider(buffers[i]);
                if (bytesRead <= 0)
                {
                    Interlocked.Exchange(ref eofReached, 1);
                    break;
                }

                int enqueueStatus = MacOsAudioToolbox.AudioQueueEnqueueBuffer(queue, buffers[i], 0, IntPtr.Zero);
                if (enqueueStatus != 0)
                {
                    Volatile.Write(ref playbackState, (int)PlaybackState.Stopped);
                    TeardownQueueCore();
                    throw new InvalidOperationException($"AudioQueueEnqueueBuffer failed with OSStatus {enqueueStatus}.");
                }

                enqueuedCount++;
            }

            if (enqueuedCount == 0)
            {
                Volatile.Write(ref playbackState, (int)PlaybackState.Stopped);
                if (Interlocked.Exchange(ref stopNotified, 1) == 0)
                {
                    notifyEmpty = true;
                    emptyException = Volatile.Read(ref pendingException);
                }
            }
            else
            {
                Volatile.Write(ref playbackState, (int)PlaybackState.Playing);
                int startStatus = MacOsAudioToolbox.AudioQueueStart(queue, IntPtr.Zero);
                if (startStatus != 0)
                {
                    Volatile.Write(ref playbackState, (int)PlaybackState.Stopped);
                    TeardownQueueCore();
                    throw new InvalidOperationException($"AudioQueueStart failed with OSStatus {startStatus}.");
                }

                // If the entire clip fit into the prefill buffers, drain queued buffers and stop asynchronously.
                if (Volatile.Read(ref eofReached) != 0)
                    MacOsAudioToolbox.AudioQueueStop(queue, 0);
                return;
            }
        }

        if (notifyEmpty)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { PlaybackStopped?.Invoke(this, new StoppedEventArgs(emptyException)); }
                catch (Exception) { }
            });
        }
    }

    public void Pause()
    {
        lock (teardownLock)
        {
            if ((PlaybackState)Volatile.Read(ref playbackState) != PlaybackState.Playing)
                return;

            IntPtr queue = Volatile.Read(ref queueHandle);
            if (queue == IntPtr.Zero)
                return;

            int status = MacOsAudioToolbox.AudioQueuePause(queue);
            if (status == 0)
                Volatile.Write(ref playbackState, (int)PlaybackState.Paused);
        }
    }

    public void Stop()
    {
        Interlocked.Exchange(ref stopRequested, 1);
        Interlocked.Exchange(ref tearingDown, 1);
        Volatile.Write(ref playbackState, (int)PlaybackState.Stopped);

        bool hadQueue = TeardownQueue();
        if (hadQueue && Interlocked.Exchange(ref stopNotified, 1) == 0)
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(Volatile.Read(ref pendingException)));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        Stop();
        GC.SuppressFinalize(this);
    }

    ~MacOsAudioPlayer()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Interlocked.Exchange(ref stopRequested, 1);
            Interlocked.Exchange(ref tearingDown, 1);
            TeardownQueue();
        }
    }

    void CreateQueueCore()
    {
        var asbd = activeAsbd;
        var gcHandle = GCHandle.Alloc(this);
        IntPtr handlePtr = GCHandle.ToIntPtr(gcHandle);
        Volatile.Write(ref selfHandlePtr, handlePtr);

        IntPtr queue = IntPtr.Zero;
        bool attached = false;
        try
        {
            int newStatus = MacOsAudioToolbox.AudioQueueNewOutput(
                ref asbd,
                OutputCallbackPtr,
                handlePtr,
                IntPtr.Zero,
                IntPtr.Zero,
                0,
                out queue);
            if (newStatus != 0 || queue == IntPtr.Zero)
                throw new InvalidOperationException($"AudioQueueNewOutput failed with OSStatus {newStatus}.");

            Volatile.Write(ref queueHandle, queue);
            attached = true;

            int listenerStatus = MacOsAudioToolbox.AudioQueueAddPropertyListener(
                queue,
                MacOsAudioToolbox.AudioQueuePropIsRunning,
                PropertyListenerPtr,
                handlePtr);
            if (listenerStatus != 0)
                throw new InvalidOperationException($"AudioQueueAddPropertyListener failed with OSStatus {listenerStatus}.");

            for (int i = 0; i < BufferCount; i++)
            {
                int allocStatus = MacOsAudioToolbox.AudioQueueAllocateBuffer(queue, (uint)activeBufferSize, out IntPtr buf);
                if (allocStatus != 0 || buf == IntPtr.Zero)
                    throw new InvalidOperationException($"AudioQueueAllocateBuffer failed with OSStatus {allocStatus}.");
                buffers[i] = buf;
            }

            MacOsAudioToolbox.AudioQueueSetParameter(queue, MacOsAudioToolbox.AudioQueueParamVolume, Volatile.Read(ref volume));
            Volatile.Write(ref tearingDown, 0);
        }
        catch
        {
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
            IntPtr listenerUserData = Volatile.Read(ref selfHandlePtr);
            MacOsAudioToolbox.AudioQueueRemovePropertyListener(
                queue,
                MacOsAudioToolbox.AudioQueuePropIsRunning,
                PropertyListenerPtr,
                listenerUserData);
            MacOsAudioToolbox.AudioQueueDispose(queue, 1);
        }

        Array.Clear(buffers);

        // Free GCHandle strictly after AudioQueueDispose returns so no callback can ever dereference a freed handle.
        IntPtr h = Interlocked.Exchange(ref selfHandlePtr, IntPtr.Zero);
        if (h != IntPtr.Zero)
            GCHandle.FromIntPtr(h).Free();

        return queue != IntPtr.Zero;
    }

    int ReadFromProvider(IntPtr bufferPtr)
    {
        IWaveProvider? provider = waveProvider;
        if (provider is null || bufferPtr == IntPtr.Zero)
            return 0;

        int capacity = Marshal.ReadInt32(bufferPtr, MacOsAudioToolbox.OffsetAudioDataBytesCapacity);
        IntPtr audioDataPtr = Marshal.ReadIntPtr(bufferPtr, MacOsAudioToolbox.OffsetAudioData);
        if (capacity <= 0 || audioDataPtr == IntPtr.Zero)
            return 0;

        if (scratchBuffer.Length < capacity)
            scratchBuffer = new byte[capacity];

        int bytesRead;
        try
        {
            bytesRead = provider.Read(scratchBuffer.AsSpan(0, capacity));
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref pendingException, ex, null);
            return 0;
        }

        if (bytesRead <= 0)
            return 0;

        int toCopy = Math.Min(bytesRead, capacity);
        Marshal.Copy(scratchBuffer, 0, audioDataPtr, toCopy);
        Marshal.WriteInt32(bufferPtr, MacOsAudioToolbox.OffsetAudioDataByteSize, toCopy);
        return toCopy;
    }

    static void OnOutputCallback(IntPtr inUserData, IntPtr inAQ, IntPtr inBuffer)
    {
        if (inUserData == IntPtr.Zero)
            return;

        if (GCHandle.FromIntPtr(inUserData).Target is not MacOsAudioPlayer player)
            return;

        if (Volatile.Read(ref player.tearingDown) != 0 ||
            Volatile.Read(ref player.stopRequested) != 0 ||
            Volatile.Read(ref player.eofReached) != 0)
        {
            return;
        }

        int bytesRead = player.ReadFromProvider(inBuffer);
        if (bytesRead > 0)
        {
            if (Volatile.Read(ref player.tearingDown) != 0 || Volatile.Read(ref player.stopRequested) != 0)
                return;

            int enqueueStatus = MacOsAudioToolbox.AudioQueueEnqueueBuffer(inAQ, inBuffer, 0, IntPtr.Zero);
            if (enqueueStatus != 0 &&
                Volatile.Read(ref player.tearingDown) == 0 &&
                Volatile.Read(ref player.stopRequested) == 0)
            {
                Interlocked.CompareExchange(
                    ref player.pendingException,
                    new InvalidOperationException($"AudioQueueEnqueueBuffer failed with OSStatus {enqueueStatus}."),
                    null);
                if (Interlocked.Exchange(ref player.eofReached, 1) == 0)
                    MacOsAudioToolbox.AudioQueueStop(inAQ, 0);
            }
            return;
        }

        if (Interlocked.Exchange(ref player.eofReached, 1) == 0)
            MacOsAudioToolbox.AudioQueueStop(inAQ, 0);
    }

    static void OnPropertyChanged(IntPtr inUserData, IntPtr inAQ, uint inID)
    {
        if (inID != MacOsAudioToolbox.AudioQueuePropIsRunning || inUserData == IntPtr.Zero)
            return;

        if (GCHandle.FromIntPtr(inUserData).Target is not MacOsAudioPlayer player)
            return;

        uint isRunning = 0;
        uint size = sizeof(uint);
        if (MacOsAudioToolbox.AudioQueueGetProperty(inAQ, MacOsAudioToolbox.AudioQueuePropIsRunning, out isRunning, ref size) != 0)
            return;

        if (isRunning != 0 || Volatile.Read(ref player.tearingDown) != 0)
            return;

        Volatile.Write(ref player.playbackState, (int)PlaybackState.Stopped);
        if (Interlocked.Exchange(ref player.stopNotified, 1) == 0)
        {
            try
            {
                player.PlaybackStopped?.Invoke(player, new StoppedEventArgs(Volatile.Read(ref player.pendingException)));
            }
            catch (Exception)
            {
                // Never allow managed exceptions to unwind across a native AudioToolbox callback frame.
            }
        }
    }
}
