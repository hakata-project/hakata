using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Hakata.Infrastructure;

/// <summary>Detects two consecutive clipboard copies of the same non-empty text within a short interval
/// while keeping only a cryptographic digest in memory rather than plaintext clipboard contents.</summary>
public sealed class DoubleCopyDetector
{
    readonly Lock gate = new();
    readonly TimeSpan minInterval;
    readonly TimeSpan maxInterval;
    DateTimeOffset lastCopyAt = DateTimeOffset.MinValue;
    byte[]? lastTextHash;
    DateTimeOffset suppressUntil = DateTimeOffset.MinValue;

    public DoubleCopyDetector(TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
    {
        this.minInterval = minInterval ?? TimeSpan.FromMilliseconds(80);
        this.maxInterval = maxInterval ?? TimeSpan.FromMilliseconds(800);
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
    public bool OnClipboardText(string? text, DateTimeOffset now)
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
        }
    }

    public void Reset()
    {
        lock (gate) lastPressAt = DateTimeOffset.MinValue;
    }

    public bool OnPress(uint clipboardSequence, DateTimeOffset now, out uint sequenceBeforeFirstPress)
    {
        lock (gate)
        {
            sequenceBeforeFirstPress = 0;
            if (now <= suppressUntil) return false;

            var elapsed = now - lastPressAt;
            if (lastPressAt != DateTimeOffset.MinValue && elapsed < minInterval)
                return false;

            if (lastPressAt != DateTimeOffset.MinValue && elapsed <= maxInterval)
            {
                sequenceBeforeFirstPress = seqBeforeFirst;
                lastPressAt = DateTimeOffset.MinValue;
                return true;
            }

            lastPressAt = now;
            seqBeforeFirst = clipboardSequence;
            return false;
        }
    }
}
