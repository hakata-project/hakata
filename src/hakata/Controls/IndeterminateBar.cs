using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Hakata.Controls;

/// <summary>
/// Lightweight, popup-safe indeterminate progress bar driven by a <see cref="DispatcherTimer"/>.
/// Unlike Avalonia's templated <see cref="ProgressBar"/> indeterminate animation, offsets are computed
/// directly from live <see cref="Visual.Bounds"/> on every frame so the bar never stalls inside a
/// <see cref="Avalonia.Controls.Primitives.Popup"/> or across layout/resize cycles.
/// </summary>
public sealed class IndeterminateBar : Control
{
    const double CycleSeconds = 1.35;
    static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    public static readonly StyledProperty<bool> IsRunningProperty =
        AvaloniaProperty.Register<IndeterminateBar, bool>(nameof(IsRunning));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<IndeterminateBar, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<IndeterminateBar, IBrush?>(nameof(Background));

    DispatcherTimer? timer;
    long lastTimestamp;
    double phase;
    bool isAttached;

    static IndeterminateBar()
    {
        AffectsRender<IndeterminateBar>(IsRunningProperty, ForegroundProperty, BackgroundProperty);
    }

    public IndeterminateBar()
    {
        ClipToBounds = true;
        MinHeight = 2;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsHitTestVisible = false;
    }

    public bool IsRunning
    {
        get => GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    internal bool IsTimerRunning => timer?.IsEnabled == true;
    internal double Phase => phase;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        isAttached = true;
        SyncTimer(resetPhase: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        isAttached = false;
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsRunningProperty || change.Property == IsVisibleProperty)
            SyncTimer(resetPhase: change.Property == IsRunningProperty && IsRunning);
    }

    void SyncTimer(bool resetPhase)
    {
        if (IsRunning && isAttached && IsVisible && IsEffectivelyVisible)
        {
            if (resetPhase) phase = 0;
            lastTimestamp = Stopwatch.GetTimestamp();
            if (timer is null)
            {
                timer = new DispatcherTimer(FrameInterval, DispatcherPriority.Render, OnTick);
                timer.Start();
            }
            else if (!timer.IsEnabled)
            {
                timer.Start();
            }
            InvalidateVisual();
        }
        else
        {
            StopTimer();
            if (!IsRunning)
            {
                phase = 0;
                InvalidateVisual();
            }
        }
    }

    void StopTimer()
    {
        if (timer is { IsEnabled: true })
            timer.Stop();
    }

    void OnTick(object? sender, EventArgs e)
    {
        if (!IsRunning || !isAttached || !IsVisible || !IsEffectivelyVisible)
        {
            StopTimer();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = lastTimestamp > 0
            ? Math.Clamp((now - lastTimestamp) / (double)Stopwatch.Frequency, 0d, 0.1d)
            : 0.016d;
        lastTimestamp = now;
        phase = (phase + dt / CycleSeconds) % 1.0d;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var radius = (float)(h * 0.5);
        if (Background is { } bg)
            context.FillRectangle(bg, new Rect(0, 0, w, h), radius);

        if (!IsRunning || Foreground is not { } fg) return;

        // If an ancestor became visible after IsRunning was set, start the animation timer cleanly.
        if (isAttached && IsVisible && IsEffectivelyVisible && !IsTimerRunning)
        {
            lastTimestamp = Stopwatch.GetTimestamp();
            if (timer is null)
                timer = new DispatcherTimer(FrameInterval, DispatcherPriority.Render, OnTick);
            timer.Start();
        }

        var head = EaseInOut(Math.Clamp(phase * 1.45, 0d, 1d));
        var tail = EaseInOut(Math.Clamp((phase - 0.28) * 1.45, 0d, 1d));
        var left = tail * w;
        var barWidth = (head - tail) * w;
        if (barWidth > 0.5)
            context.FillRectangle(fg, new Rect(left, 0, barWidth, h), radius);
    }

    static double EaseInOut(double t) =>
        t < 0.5 ? 2d * t * t : 1d - Math.Pow(-2d * t + 2d, 2d) / 2d;
}
