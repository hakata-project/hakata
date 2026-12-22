using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hakata.Models;

namespace Hakata.Controls;

/// <summary>Visual priority and style for an inline word-insight underline inside a text pane.</summary>
public enum InsightMarkKind
{
    /// <summary>Nuance variants are available for this phrase (unmodified).</summary>
    Available,
    /// <summary>The user replaced this phrase with an alternative (<see cref="WordInsight.CanRevertWord"/>).</summary>
    Applied,
    /// <summary>The phrase is currently inspected in the inline popover or hovered in the overview card.</summary>
    Active,
}

/// <summary>One resolved phrase span (possibly split across multiple wrapped lines) to render in <see cref="InsightUnderlineLayer"/>.
/// <paramref name="Start"/> is its position in the text, which tells identical words apart.</summary>
public sealed record InsightMark(IReadOnlyList<Rect> LineRects, InsightMarkKind Kind, WordInsight Insight, int Start = 0);

/// <summary>
/// Lightweight, hit-test-transparent adorner rendered directly behind an editable <see cref="TextBox"/>
/// to display Kagi-style inline underlines for available nuances, applied alternatives, and active pairings.
/// </summary>
public sealed class InsightUnderlineLayer : Control
{
    static readonly IBrush FallbackAccent = new SolidColorBrush(Color.Parse("#F5C518"));
    static readonly IBrush FallbackAccentFg = new SolidColorBrush(Color.Parse("#F5C518"));
    static readonly IBrush FallbackAccentSoft = new SolidColorBrush(Color.FromArgb(0x28, 0xF5, 0xC5, 0x18));
    static readonly IBrush FallbackAppliedFg = new SolidColorBrush(Color.Parse("#22C55E"));
    static readonly IBrush FallbackAppliedBg = new SolidColorBrush(Color.FromArgb(0x28, 0x22, 0xC5, 0x5E));

    static readonly DashStyle AvailableDash = new([2.2, 2.2], 0);

    IReadOnlyList<InsightMark> marks = [];

    public InsightUnderlineLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public IReadOnlyList<InsightMark> Marks => marks;

    public void SetMarks(IReadOnlyList<InsightMark>? next)
    {
        var list = next is { Count: > 0 } ? next : [];
        if (marks.Count == 0 && list.Count == 0) return;
        marks = list;
        InvalidateVisual();
    }

    /// <summary>Checks whether <paramref name="localPoint"/> lies over any underlined phrase span,
    /// preferring <see cref="InsightMarkKind.Active"/> then <see cref="InsightMarkKind.Applied"/>.</summary>
    public bool TryHitTest(Point localPoint, out WordInsight? insight)
    {
        insight = HitTestMark(localPoint)?.Insight;
        return insight is not null;
    }

    /// <summary>Same as <see cref="TryHitTest"/>, but also tells which of several identical words was hit.</summary>
    public InsightMark? HitTestMark(Point localPoint)
    {
        InsightMark? best = null;
        foreach (var mark in marks)
        {
            if (best is not null && mark.Kind < best.Kind) continue;
            foreach (var rect in mark.LineRects)
            {
                var hitRect = new Rect(rect.X - 1, rect.Y - 1, rect.Width + 2, rect.Height + 3);
                if (hitRect.Contains(localPoint))
                {
                    best = mark;
                    break;
                }
            }
        }

        return best;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        if (marks.Count == 0) return;

        var accent = ResolveBrush("Accent", FallbackAccent);
        var accentFg = ResolveBrush("AccentForeground", FallbackAccentFg);
        var accentSoft = ResolveBrush("AccentSoft", FallbackAccentSoft);
        var appliedFg = ResolveBrush("DiffAddedFg", FallbackAppliedFg);
        var appliedBg = ResolveBrush("DiffAddedBg", FallbackAppliedBg);

        var availablePen = new Pen(WithOpacity(accentFg, 0.62), 1.4, AvailableDash);
        var appliedFill = WithOpacity(appliedBg, 0.60);
        var appliedPen = new Pen(appliedFg, 1.8);
        var activePen = new Pen(accent, 2.0);

        DrawKind(context, InsightMarkKind.Available, fill: null, availablePen);
        DrawKind(context, InsightMarkKind.Applied, appliedFill, appliedPen);
        DrawKind(context, InsightMarkKind.Active, accentSoft, activePen);
    }

    void DrawKind(DrawingContext context, InsightMarkKind kind, IBrush? fill, IPen pen)
    {
        foreach (var mark in marks)
        {
            if (mark.Kind != kind) continue;
            foreach (var rect in mark.LineRects)
            {
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                if (fill is not null)
                    context.FillRectangle(fill, new Rect(rect.X - 1, rect.Y, rect.Width + 2, rect.Height), 3f);
                var y = Math.Round(rect.Bottom) - 0.5;
                context.DrawLine(pen, new Point(rect.Left, y), new Point(rect.Right, y));
            }
        }
    }

    IBrush ResolveBrush(string key, IBrush fallback) =>
        Application.Current is { } app &&
        app.TryFindResource(key, ActualThemeVariant, out var res) &&
        res is IBrush brush
            ? brush
            : fallback;

    static IBrush WithOpacity(IBrush brush, double factor) =>
        brush is ISolidColorBrush scb
            ? new SolidColorBrush(scb.Color, Math.Clamp(scb.Opacity * factor, 0d, 1d))
            : brush;

    /// <summary>Computes merged per-line bounding rectangles for the character span
    /// [<paramref name="start"/>, <paramref name="start"/> + <paramref name="length"/>) inside
    /// <paramref name="box"/>, translated into <paramref name="target"/> local coordinates.</summary>
    public static bool TryGetLineRects(TextBox box, int start, int length, Visual target, out List<Rect> rects)
    {
        rects = [];
        if (length <= 0) return false;
        var text = box.Text;
        if (string.IsNullOrEmpty(text)) return false;
        var presenter = box.FindDescendantOfType<TextPresenter>();
        if (presenter?.TextLayout is not { } layout) return false;

        var clampedStart = Math.Clamp(start, 0, text.Length);
        var clampedEnd = Math.Clamp(start + length, clampedStart, text.Length);
        if (clampedEnd <= clampedStart) return false;

        foreach (var raw in layout.HitTestTextRange(clampedStart, clampedEnd - clampedStart))
        {
            if (raw.Width <= 0 || raw.Height <= 0) continue;
            if (presenter.TranslatePoint(raw.TopLeft, target) is not { } topLeft) continue;
            var translated = new Rect(topLeft.X, topLeft.Y, raw.Width, raw.Height);

            if (rects.Count > 0)
            {
                var prev = rects[^1];
                if (Math.Abs(prev.Y - translated.Y) < 1.5 && translated.X <= prev.Right + 2.5)
                {
                    var left = Math.Min(prev.Left, translated.Left);
                    var top = Math.Min(prev.Top, translated.Top);
                    var right = Math.Max(prev.Right, translated.Right);
                    var bottom = Math.Max(prev.Bottom, translated.Bottom);
                    rects[^1] = new Rect(left, top, right - left, bottom - top);
                    continue;
                }
            }
            rects.Add(translated);
        }

        return rects.Count > 0;
    }
}
