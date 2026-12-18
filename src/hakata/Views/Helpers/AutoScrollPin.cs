using System;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Hakata.Views;

/// <summary>
/// Tracks whether a streaming <see cref="ScrollViewer"/> is pinned near the bottom and scrolls it
/// to the end on content updates until the user scrolls away.
/// </summary>
internal sealed class AutoScrollPin
{
    readonly ScrollViewer scrollViewer;
    readonly double threshold;
    readonly bool postToBackground;
    readonly Func<bool>? canScroll;
    bool isPinned = true;
    double lastOffset;

    public AutoScrollPin(
        ScrollViewer scrollViewer,
        double threshold = 24,
        bool postToBackground = false,
        Func<bool>? canScroll = null)
    {
        this.scrollViewer = scrollViewer;
        this.threshold = threshold;
        this.postToBackground = postToBackground;
        this.canScroll = canScroll;
        scrollViewer.ScrollChanged += OnScrollChanged;
    }

    void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var offset = scrollViewer.Offset.Y;
        if (Math.Abs(offset - lastOffset) < 0.5) return;
        lastOffset = offset;
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        isPinned = maxOffset - offset <= threshold;
    }

    public void ScrollToEndIfPinned()
    {
        if (!isPinned) return;
        if (canScroll is not null && !canScroll()) return;

        if (!postToBackground)
        {
            scrollViewer.ScrollToEnd();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (isPinned && (canScroll is null || canScroll()))
                scrollViewer.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    public void Reset()
    {
        isPinned = true;
        lastOffset = scrollViewer.Offset.Y;
    }

    public void Detach() => scrollViewer.ScrollChanged -= OnScrollChanged;
}
