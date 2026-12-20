using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Hakata.Views;

/// <summary>
/// A <see cref="Panel"/> that reserves vertical height from its children during measure while
/// reporting zero desired width, preventing long trimmed titlebar text from inflating
/// <c>SizeToContent</c> windows under <c>TopLevelHost</c>, and arranges children to the full
/// allocated width so <see cref="TextBlock.TextTrimming"/> trims immediately on resize.
/// </summary>
public sealed class ZeroDesiredWidthPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var maxHeight = 0.0;
        foreach (var child in Children)
        {
            child.Measure(availableSize);
            if (child.DesiredSize.Height > maxHeight)
                maxHeight = child.DesiredSize.Height;
        }
        return new Size(0, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            child.Arrange(new Rect(finalSize));
        return finalSize;
    }
}

/// <summary>
/// Clips the bottom corners of client-side-decorated <see cref="Window"/> instances so opaque
/// footers do not protrude past the rounded <c>WindowDrawnDecorations</c> frame.
/// Leaves SSD, maximized, fullscreen, and <see cref="WindowDecorations.None"/> windows unclipped.
/// </summary>
internal static class WindowChromeHelper
{
    private const double CornerRadiusDip = 9.0;
    private const double MinParentInsetDip = 0.5;
    private const double MinClipRadiusDip = 0.01;

    private static int s_registered;
    private static readonly ConditionalWeakTable<Window, ClipState> s_states = new();

    private sealed class ClipState
    {
        public double Width;
        public double Height;
        public double BottomRadius;
        public bool IsClipped;
        public Geometry? Geometry;
    }

    public static void Register()
    {
        if (Interlocked.Exchange(ref s_registered, 1) != 0)
            return;

        Control.LoadedEvent.AddClassHandler<Window>(static (window, _) => UpdateClip(window));
        Control.UnloadedEvent.AddClassHandler<Window>(static (window, _) => ClearClipState(window));
        Visual.BoundsProperty.Changed.AddClassHandler<Window>(static (window, _) => UpdateClip(window));
        Window.WindowStateProperty.Changed.AddClassHandler<Window>(static (window, _) => UpdateClip(window));
        Window.WindowDecorationsProperty.Changed.AddClassHandler<Window>(static (window, _) => UpdateClip(window));
        Window.IsExtendedIntoWindowDecorationsProperty.Changed.AddClassHandler<Window>(static (window, _) => UpdateClip(window));
    }

    internal static void UpdateClip(Window window)
    {
        var bounds = window.Bounds;
        var width = bounds.Width;
        var height = bounds.Height;

        var shouldClip =
            width > 0 &&
            height > 0 &&
            window.WindowState == WindowState.Normal &&
            window.WindowDecorations != WindowDecorations.None &&
            !window.IsExtendedIntoWindowDecorations &&
            window.GetVisualParent() is not null &&
            bounds.X > MinParentInsetDip;

        if (!shouldClip)
        {
            ClearClip(window);
            return;
        }

        var radius = Math.Min(CornerRadiusDip, Math.Min(width / 2.0, height));
        if (radius <= MinClipRadiusDip)
        {
            ClearClip(window);
            return;
        }

        var state = s_states.GetOrCreateValue(window);
        if (state.IsClipped &&
            state.Width == width &&
            state.Height == height &&
            state.BottomRadius == radius &&
            ReferenceEquals(window.Clip, state.Geometry))
        {
            return;
        }

        var geometry = BuildBottomRoundedClip(width, height, radius);
        state.Width = width;
        state.Height = height;
        state.BottomRadius = radius;
        state.IsClipped = true;
        state.Geometry = geometry;
        window.Clip = geometry;
    }

    private static void ClearClip(Window window)
    {
        if (window.Clip is not null)
            window.Clip = null;

        if (s_states.TryGetValue(window, out var state))
        {
            state.IsClipped = false;
            state.Geometry = null;
            state.Width = 0;
            state.Height = 0;
            state.BottomRadius = 0;
        }
    }

    private static void ClearClipState(Window window)
    {
        if (window.Clip is not null)
            window.Clip = null;
        s_states.Remove(window);
    }

    private static StreamGeometry BuildBottomRoundedClip(double width, double height, double radius)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(new Point(0, 0), isFilled: true);
        ctx.LineTo(new Point(width, 0));
        ctx.LineTo(new Point(width, height - radius));
        ctx.ArcTo(
            new Point(width - radius, height),
            new Size(radius, radius),
            rotationAngle: 0,
            isLargeArc: false,
            sweepDirection: SweepDirection.Clockwise);
        ctx.LineTo(new Point(radius, height));
        ctx.ArcTo(
            new Point(0, height - radius),
            new Size(radius, radius),
            rotationAngle: 0,
            isLargeArc: false,
            sweepDirection: SweepDirection.Clockwise);
        ctx.EndFigure(isClosed: true);
        return geometry;
    }
}
