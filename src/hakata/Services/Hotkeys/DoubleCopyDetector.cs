using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Hakata.Infrastructure;

/// <summary>Detects two consecutive clipboard copies of the same non-empty text within a short interval
/// while keeping only a cryptographic digest in memory rather than plaintext clipboard contents.</summary>
public sealed class DoubleCopyDetector
{
    internal static readonly TimeSpan DefaultMaxInterval = TimeSpan.FromMilliseconds(800);

    readonly Lock gate = new();
    readonly TimeSpan minInterval;
    readonly TimeSpan maxInterval;
    DateTimeOffset lastCopyAt = DateTimeOffset.MinValue;
    byte[]? lastTextHash;
    DateTimeOffset suppressUntil = DateTimeOffset.MinValue;

    public DoubleCopyDetector(TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
    {
        this.minInterval = minInterval ?? TimeSpan.FromMilliseconds(80);
        this.maxInterval = maxInterval ?? DefaultMaxInterval;
    }

    /// <summary>Ignores clipboard updates caused by the app's own copy/paste operations.</summary>
    public void SuppressFor(TimeSpan duration, DateTimeOffset now)
    {
        lock (gate)
        {
            var until = now + duration;
            if (until > suppressUntil) suppressUntil = until;
            ResetCore();
        }
    }

    public void Reset()
    {
        lock (gate) ResetCore();
    }

    /// <summary>Copies the digest of the most recent clipboard copy if it falls within <see cref="maxInterval"/>.</summary>
    public bool TryCopyLastHash(DateTimeOffset now, out byte[]? hashCopy)
    {
        lock (gate)
        {
            if (lastTextHash is not null && now - lastCopyAt <= maxInterval)
            {
                hashCopy = (byte[])lastTextHash.Clone();
                return true;
            }
            hashCopy = null;
            return false;
        }
    }

    /// <summary>Records <paramref name="text"/> as the baseline first copy (clearing any active suppression)
    /// when a second Ctrl+C copied different text than the first.</summary>
    public void SeedCopy(string? text, DateTimeOffset now)
    {
        lock (gate)
        {
            suppressUntil = DateTimeOffset.MinValue;
            ResetCore();
            if (string.IsNullOrWhiteSpace(text)) return;
            lastCopyAt = now;
            lastTextHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        }
    }

    void ResetCore()
    {
        lastCopyAt = DateTimeOffset.MinValue;
        if (lastTextHash is not null)
        {
            CryptographicOperations.ZeroMemory(lastTextHash);
            lastTextHash = null;
        }
    }

    /// <summary>Records a clipboard text update and returns true when it forms a double-copy.</summary>
    /// <param name="copyKeyPressedAt">Last press of the copy key, null when the platform cannot tell.</param>
    public bool OnClipboardText(string? text, DateTimeOffset now, DateTimeOffset? copyKeyPressedAt = null)
    {
        lock (gate)
        {
            if (now <= suppressUntil) return false;

            // Some apps invoke EmptyClipboard() before SetClipboardData(), which emits a transient
            // null/empty notification; keep the previous copy intact within maxInterval.
            if (string.IsNullOrWhiteSpace(text))
            {
                if (now - lastCopyAt > maxInterval)
                    ResetCore();
                return false;
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            var elapsed = now - lastCopyAt;
            if (lastTextHash is not null &&
                elapsed >= minInterval &&
                elapsed <= maxInterval &&
                CryptographicOperations.FixedTimeEquals(lastTextHash, hash))
            {
                CryptographicOperations.ZeroMemory(hash);
                if (copyKeyPressedAt <= lastCopyAt) // no new press since the first copy: the app wrote the text twice
                    return false;
                ResetCore();
                return true;
            }

            // Duplicate clipboard notifications fired within minInterval (e.g., multi-format writes)
            // belong to the same copy action and must not advance the window or trigger.
            if (lastTextHash is not null && elapsed < minInterval &&
                CryptographicOperations.FixedTimeEquals(lastTextHash, hash))
            {
                CryptographicOperations.ZeroMemory(hash);
                return false;
            }

            ResetCore();
            lastCopyAt = now;
            lastTextHash = hash;
            return false;
        }
    }
}

/// <summary>
/// Tracks two consecutive Ctrl+C key presses within a short window while recording the
/// clipboard sequence number before the first press so empty-selection double presses are ignored.
/// </summary>
public sealed class DoubleCtrlCTracker
{
    readonly Lock gate = new();
    readonly TimeSpan minInterval;
    readonly TimeSpan maxInterval;
    DateTimeOffset lastPressAt = DateTimeOffset.MinValue;
    uint seqBeforeFirst;
    IntPtr firstForeground;
    (ushort Key, bool Shift) shortcut;
    DateTimeOffset suppressUntil = DateTimeOffset.MinValue;

    public DoubleCtrlCTracker(TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
    {
        this.minInterval = minInterval ?? TimeSpan.FromMilliseconds(40);
        this.maxInterval = maxInterval ?? TimeSpan.FromMilliseconds(800);
    }

    public void SuppressFor(TimeSpan duration, DateTimeOffset now)
    {
        lock (gate)
        {
            var until = now + duration;
            if (until > suppressUntil) suppressUntil = until;
            lastPressAt = DateTimeOffset.MinValue;
            firstForeground = IntPtr.Zero;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            lastPressAt = DateTimeOffset.MinValue;
            firstForeground = IntPtr.Zero;
        }
    }

    /// <summary>Call it before <see cref="OnPress(uint, IntPtr, DateTimeOffset, out uint, out uint)"/>. Two different
    /// shortcuts are not a double press: in a terminal Ctrl+Shift+C copies and Ctrl+C right after it stops the program.</summary>
    public void SetShortcut(ushort key, bool shift)
    {
        lock (gate)
        {
            if (shortcut == (key, shift)) return;
            shortcut = (key, shift);
            lastPressAt = DateTimeOffset.MinValue;
            firstForeground = IntPtr.Zero;
        }
    }

    public bool OnPress(uint clipboardSequence, DateTimeOffset now, out uint sequenceBeforeFirstPress) =>
        OnPress(clipboardSequence, IntPtr.Zero, now, out sequenceBeforeFirstPress, out _);

    public bool OnPress(
        uint clipboardSequence,
        IntPtr foreground,
        DateTimeOffset now,
        out uint sequenceBeforeFirstPress,
        out uint sequenceAtSecondPress)
    {
        lock (gate)
        {
            sequenceBeforeFirstPress = 0;
            sequenceAtSecondPress = 0;
            if (now <= suppressUntil) return false;

            var sameWindow = foreground == IntPtr.Zero || firstForeground == IntPtr.Zero || foreground == firstForeground;
            var elapsed = now - lastPressAt;
            if (lastPressAt != DateTimeOffset.MinValue && sameWindow && elapsed < minInterval)
                return false;

            if (lastPressAt != DateTimeOffset.MinValue && sameWindow && elapsed <= maxInterval)
            {
                sequenceBeforeFirstPress = seqBeforeFirst;
                sequenceAtSecondPress = clipboardSequence;
                lastPressAt = DateTimeOffset.MinValue;
                firstForeground = IntPtr.Zero;
                return true;
            }

            lastPressAt = now;
            seqBeforeFirst = clipboardSequence;
            firstForeground = foreground;
            return false;
        }
    }
}

/// <summary>
/// Tracks observed <c>NSPasteboard.changeCount</c> values across UI-thread polling ticks
/// so Hakata's own clipboard writes and unchanged snapshots never re-trigger double-copy.
/// </summary>
public sealed class PasteboardPollTracker
{
    readonly Lock sync = new();
    long lastObservedChangeCount;
    bool hasObservedChangeCount;

    public bool HasObservedChangeCount
    {
        get { lock (sync) return hasObservedChangeCount; }
    }

    public long LastObservedChangeCount
    {
        get { lock (sync) return lastObservedChangeCount; }
    }

    public bool ShouldProcessChange(long currentChangeCount)
    {
        lock (sync)
            return !hasObservedChangeCount || currentChangeCount != lastObservedChangeCount;
    }

    public void AdvanceObservedChangeCount(long currentChangeCount)
    {
        lock (sync)
        {
            lastObservedChangeCount = currentChangeCount;
            hasObservedChangeCount = true;
        }
    }

    public void Reset()
    {
        lock (sync)
        {
            lastObservedChangeCount = 0;
            hasObservedChangeCount = false;
        }
    }
}
