using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.Views;

public partial class InsightCard
{
    bool suppressScrollClose;
    bool isPositionHeld;
    bool popoverAnchorFromOutput = true;
    int popoverAnchorStart;
    int popoverAnchorEnd;
    Point? popoverDraggedPosition;
    bool isDraggingPopover;
    PixelPoint popoverDragStartScreen;
    Point popoverDragInitialPos;
    double popoverDragScale = 1.0;

    internal Rect? LastPopoverAnchorRect { get; private set; }

    InsightCardPane AnchorPane => popoverAnchorFromOutput ? output : input ?? output;

    /// <summary>Where the word of <paramref name="insight"/> stands. An empty span means the whole translation box.</summary>
    (bool FromOutput, int Start, int End) FindAnchor(WordInsight? insight)
    {
        if (InsightMatcher.TryFindSpan(output.Box.Text ?? "", insight, out var outStart, out var outLen))
            return (true, outStart, outStart + outLen);
        if (input is not null && InsightMatcher.TryFindSourceSpan(input.Box.Text ?? "", insight, out var srcStart, out var srcLen))
            return (false, srcStart, srcStart + srcLen);
        return (true, 0, 0);
    }

    void Show(bool fromOutput, int spanStart, int spanEnd, bool byHover)
    {
        if (!fromOutput && input is null)
            (fromOutput, spanStart, spanEnd) = (true, 0, 0);

        if (!HasKeyboardFocus)
            focusBeforeCard = FocusedElement as TextBox;
        isHoverCard = byHover;
        if (!byHover)
            PinnedOpening?.Invoke();
        model?.CancelInsightPick();
        popoverAnchorFromOutput = fromOutput;
        popoverAnchorStart = Math.Min(spanStart, spanEnd);
        popoverAnchorEnd = Math.Max(spanStart, spanEnd);
        popoverDraggedPosition = null;
        UpdatePopoverMaxWidth();

        // A card opened by hover must not scroll the text under the mouse.
        if (!byHover && popoverAnchorEnd > popoverAnchorStart)
            ScrollSpanIntoView(AnchorPane.Box, AnchorPane.Scroll, popoverAnchorStart, popoverAnchorEnd - popoverAnchorStart);

        // Keep PlacementTarget on the host (never inside TextBox/TextPresenter) so TextBox's
        // inherited Ibeam cursor can never bleed into the popup.
        WordInsightPopup.PlacementTarget = host;
        WordInsightPopup.Placement = PlacementMode.Custom;
        WordInsightPopup.CustomPopupPlacementCallback = p =>
        {
            if (popoverDraggedPosition is { } dragged)
            {
                var draggedRect = new Rect(dragged.X, dragged.Y, 1, 1);
                LastPopoverAnchorRect = draggedRect;
                p.AnchorRectangle = draggedRect;
                p.Anchor = PopupAnchor.TopLeft;
                p.Gravity = PopupGravity.BottomRight;
                p.Offset = default;
                p.ConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY;
                return;
            }
            var held = isPositionHeld || IsPreviewing ? LastPopoverAnchorRect : null;
            var anchorRect = held ?? ComputePopoverAnchorRect() ?? p.AnchorRectangle;
            LastPopoverAnchorRect = anchorRect;
            // Inflate vertically by 2px instead of positive Y offset so FlipY keeps symmetric breathing room above the word
            // too. More would leave a dead zone for the mouse on its way from the word to the card.
            p.AnchorRectangle = new Rect(anchorRect.X, Math.Max(0, anchorRect.Y - 2), anchorRect.Width, anchorRect.Height + 4);
            p.Anchor = PopupAnchor.BottomLeft;
            p.Gravity = PopupGravity.BottomRight;
            p.Offset = default;
            p.ConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideX;
        };
        if (!byHover)
            ArmSuppressScrollClose();
        WordInsightPopup.PlacementRect = ComputePopoverAnchorRect();
        WordInsightPopup.IsOpen = true;
    }

    void UpdatePopoverMaxWidth()
    {
        var avail = host.Bounds.Width > 0 ? host.Bounds.Width - 24 : 396;
        WordInsightPopoverRoot.MaxWidth = Math.Clamp(avail, 280, 396);
    }

    void ArmSuppressScrollClose()
    {
        suppressScrollClose = true;
        Dispatcher.UIThread.Post(() =>
        {
            suppressScrollClose = false;
            if (IsOpen && popoverDraggedPosition is null && ComputePopoverAnchorRect() is { } rect)
                WordInsightPopup.PlacementRect = rect;
        }, DispatcherPriority.Loaded);
    }

    internal void HandleHostWindowPositionChanged()
    {
        if (!IsOpen) return;
        RepositionWordInsightPopup();
        // Force Avalonia's native popup host to recompute screen coordinates when the host window moved
        // even if the window-relative PlacementRect stayed identical (e.g. parked/dragged popover).
        WordInsightPopup.HorizontalOffset = WordInsightPopup.HorizontalOffset == 0 ? 0.01 : 0;
    }

    internal Point? PopoverDraggedPosition => popoverDraggedPosition;

    Point ClampDraggedPopoverPosition(Point windowPos)
    {
        var maxW = 0d;
        var maxH = 0d;
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            maxW = top.Bounds.Width > 0 ? top.Bounds.Width : top.ClientSize.Width;
            maxH = top.Bounds.Height > 0 ? top.Bounds.Height : top.ClientSize.Height;
            if (!double.IsNaN(top.Width) && top.Width > 0 && (maxW <= 0 || top.Width < maxW))
                maxW = top.Width;
            if (!double.IsNaN(top.Height) && top.Height > 0 && (maxH <= 0 || top.Height < maxH))
                maxH = top.Height;
        }
        if (maxW <= 0 || maxH <= 0)
        {
            maxW = host.Bounds.Width;
            maxH = host.Bounds.Height;
        }
        if (maxW > 0 && maxH > 0)
        {
            return new Point(
                Math.Clamp(windowPos.X, 0, Math.Max(0, maxW - 120)),
                Math.Clamp(windowPos.Y, 0, CanBeDraggedBelowWindow ? maxH : Math.Max(0, maxH - 80)));
        }
        return windowPos;
    }

    internal void SetPopoverDraggedPosition(Point windowPos)
    {
        var clamped = ClampDraggedPopoverPosition(windowPos);
        popoverDraggedPosition = clamped;
        if (IsOpen)
            WordInsightPopup.PlacementRect = new Rect(clamped.X, clamped.Y, 1, 1);
    }

    internal void ResetPopoverPosition()
    {
        popoverDraggedPosition = null;
        if (!IsOpen) return;
        var pane = AnchorPane;
        ResolveEffectivePopoverSpan(pane.Box.Text ?? "", out var start, out var end);
        if (end > start)
            ScrollSpanIntoView(pane.Box, pane.Scroll, start, end - start);
        ArmSuppressScrollClose();
        if (ComputePopoverAnchorRect() is { } rect)
            WordInsightPopup.PlacementRect = rect;
    }

    void OnPopoverDragPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsOpen) return;
        if (!e.GetCurrentPoint(WordInsightPopoverBorder).Properties.IsLeftButtonPressed) return;
        if (IsInteractivePopoverControl(e.Source as Visual)) return;

        if (e.ClickCount >= 2)
        {
            ResetPopoverPosition();
            e.Handled = true;
            return;
        }

        if (TopLevel.GetTopLevel(this) is not { } mainTop) return;
        var scale = mainTop.RenderScaling;
        if (scale <= 0) scale = 1.0;

        var popupScreenOrigin = WordInsightPopoverBorder.PointToScreen(default);
        var mainScreenOrigin = mainTop.PointToScreen(default);
        popoverDragInitialPos = popoverDraggedPosition ?? new Point(
            (popupScreenOrigin.X - mainScreenOrigin.X) / scale,
            (popupScreenOrigin.Y - mainScreenOrigin.Y) / scale);
        popoverDragStartScreen = WordInsightPopoverBorder.PointToScreen(e.GetPosition(WordInsightPopoverBorder));
        popoverDragScale = scale;
        isDraggingPopover = true;
        WordInsightPopoverBorder.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Pointer.Capture(WordInsightPopoverBorder);
        e.Handled = true;
    }

    void OnPopoverDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!isDraggingPopover || !IsOpen) return;
        var curScreen = WordInsightPopoverBorder.PointToScreen(e.GetPosition(WordInsightPopoverBorder));
        var dx = (curScreen.X - popoverDragStartScreen.X) / popoverDragScale;
        var dy = (curScreen.Y - popoverDragStartScreen.Y) / popoverDragScale;
        Pin();
        SetPopoverDraggedPosition(new Point(popoverDragInitialPos.X + dx, popoverDragInitialPos.Y + dy));
        e.Handled = true;
    }

    void OnPopoverDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!isDraggingPopover) return;
        EndPopoverDrag(e.Pointer);
        e.Handled = true;
    }

    void OnPopoverDragCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndPopoverDrag(null);

    void EndPopoverDrag(IPointer? pointer)
    {
        if (!isDraggingPopover) return;
        isDraggingPopover = false;
        WordInsightPopoverBorder.Cursor = new Cursor(StandardCursorType.Arrow);
        if (pointer?.Captured == WordInsightPopoverBorder)
            pointer.Capture(null);
        UpdateCloseTimer();
    }

    static bool IsInteractivePopoverControl(Visual? visual)
    {
        for (var cur = visual; cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is Button or ToggleButton or TextBox or ScrollBar or Thumb)
                return true;
            if (cur is Border { Name: "WordInsightPopoverBorder" })
                return false;
        }
        return false;
    }

    static bool AnchorSpanMatchesInsight(string text, int start, int end, WordInsight? insight, bool fromOutput)
    {
        if (insight is null || end <= start || start < 0 || end > text.Length) return false;
        return string.Equals(
            InsightMatcher.NormalizePhraseEdgePunctuation(text[start..end]),
            InsightMatcher.NormalizePhraseEdgePunctuation(fromOutput ? insight.Current : insight.Word),
            StringComparison.OrdinalIgnoreCase);
    }

    void ResolveEffectivePopoverSpan(string text, out int start, out int end)
    {
        start = popoverAnchorStart;
        end = popoverAnchorEnd;
        if (popoverAnchorFromOutput && model is { PopoverInsight: { OutputStart: { } known } inspected })
        {
            start = known;
            end = known + inspected.Current.Trim().Length;
            return;
        }
        // Preserve the exact occurrence the user selected (important when the same word appears twice)
        // and only fall back to searching the whole text if the span no longer matches after an edit.
        if (model is { PopoverInsight: { } activeInsight } &&
            !AnchorSpanMatchesInsight(text, start, end, activeInsight, popoverAnchorFromOutput))
        {
            if (popoverAnchorFromOutput && InsightMatcher.TryFindSpan(text, activeInsight, out var outStart, out var outLen))
            {
                start = outStart;
                end = outStart + outLen;
            }
            else if (!popoverAnchorFromOutput && InsightMatcher.TryFindSourceSpan(text, activeInsight, out var srcStart, out var srcLen))
            {
                start = srcStart;
                end = srcStart + srcLen;
            }
        }
    }

    void UpdatePopoverAnchorAfterRevert(WordInsight insight)
    {
        if (!popoverAnchorFromOutput) return;
        var text = output.Box.Text ?? "";
        var cur = insight.Current.Trim();
        if (cur.Length == 0 || popoverAnchorStart < 0 || popoverAnchorStart > text.Length) return;
        var pos = popoverAnchorStart;
        while (pos < text.Length && InsightMatcher.IsTrimPunctuation(text[pos]))
            pos++;
        if (pos + cur.Length <= text.Length &&
            string.Equals(text.Substring(pos, cur.Length), cur, StringComparison.OrdinalIgnoreCase))
        {
            popoverAnchorStart = pos;
            popoverAnchorEnd = pos + cur.Length;
        }
    }

    Rect? ComputePopoverAnchorRect()
    {
        var box = AnchorPane.Box;
        ResolveEffectivePopoverSpan(box.Text ?? "", out var start, out var end);

        if (end > start && TryGetSelectionRect(box, start, end, out var presenter, out var selRect) &&
            TopLevel.GetTopLevel(presenter) is { } top &&
            presenter.TranslatePoint(default, top) is { } presenterOrigin)
        {
            return new Rect(
                presenterOrigin.X + selRect.X,
                presenterOrigin.Y + selRect.Y,
                selRect.Width,
                selRect.Height);
        }

        if (TopLevel.GetTopLevel(box) is { } boxTop &&
            box.TranslatePoint(default, boxTop) is { } boxOrigin)
        {
            return new Rect(
                boxOrigin.X,
                boxOrigin.Y,
                Math.Max(1, box.Bounds.Width),
                Math.Max(1, box.Bounds.Height));
        }

        return null;
    }

    void RepositionWordInsightPopup()
    {
        if (!IsOpen || isPositionHeld || IsPreviewing) return;
        // When the user manually dragged the popover aside, keep it parked (clamped inside resized windows).
        if (popoverDraggedPosition is { } dragged)
        {
            dragged = ClampDraggedPopoverPosition(dragged);
            popoverDraggedPosition = dragged;
            WordInsightPopup.PlacementRect = new Rect(dragged.X, dragged.Y, 1, 1);
            return;
        }
        var pane = AnchorPane;
        ResolveEffectivePopoverSpan(pane.Box.Text ?? "", out var start, out var end);

        if (!suppressScrollClose &&
            end > start && TryGetSelectionRect(pane.Box, start, end, out var presenter, out var selRect) &&
            pane.Scroll.Bounds.Height > 0 &&
            presenter.TranslatePoint(selRect.TopLeft, pane.Scroll) is { } topLeft &&
            presenter.TranslatePoint(selRect.BottomLeft, pane.Scroll) is { } bottomLeft)
        {
            if (bottomLeft.Y < 0 || topLeft.Y > pane.Scroll.Bounds.Height)
            {
                Close();
                return;
            }
        }

        if (ComputePopoverAnchorRect() is { } nextRect)
            WordInsightPopup.PlacementRect = nextRect;
    }

    internal static bool TryGetSelectionRect(TextBox box, int selStart, int selEnd, out TextPresenter presenter, out Rect rect)
    {
        presenter = null!;
        rect = default;
        var found = box.FindDescendantOfType<TextPresenter>();
        if (found?.TextLayout is not { } layout) return false;
        var text = box.Text ?? "";
        var start = Math.Clamp(Math.Min(selStart, selEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(selStart, selEnd), 0, text.Length);
        if (end <= start) return false;

        var hasAny = false;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var r in layout.HitTestTextRange(start, end - start))
        {
            if (r.Width <= 0 && r.Height <= 0) continue;
            if (!hasAny)
            {
                minX = r.X; minY = r.Y; maxX = r.Right; maxY = r.Bottom;
                hasAny = true;
            }
            else
            {
                minX = Math.Min(minX, r.X);
                minY = Math.Min(minY, r.Y);
                maxX = Math.Max(maxX, r.Right);
                maxY = Math.Max(maxY, r.Bottom);
            }
        }
        if (!hasAny) return false;
        presenter = found;
        rect = new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
        return true;
    }

    internal static void ScrollSpanIntoView(TextBox box, ScrollViewer scroll, int start, int length)
    {
        if (length <= 0 || scroll.Viewport.Height <= 0) return;
        if (!TryGetSelectionRect(box, start, start + length, out var presenter, out var selRect)) return;
        if (presenter.TranslatePoint(selRect.TopLeft, scroll) is not { } topLeft ||
            presenter.TranslatePoint(selRect.BottomLeft, scroll) is not { } bottomLeft)
            return;

        const double pad = 20;
        var viewportH = scroll.Viewport.Height;
        double delta = 0;
        if (topLeft.Y < pad)
            delta = topLeft.Y - pad;
        else if (bottomLeft.Y > viewportH - pad)
            delta = bottomLeft.Y - (viewportH - pad);
        else
            return;

        var maxOffset = Math.Max(0, scroll.Extent.Height - viewportH);
        var nextY = Math.Clamp(scroll.Offset.Y + delta, 0, maxOffset);
        if (Math.Abs(nextY - scroll.Offset.Y) > 0.5)
        {
            scroll.Offset = new Vector(scroll.Offset.X, nextY);
            scroll.UpdateLayout();
        }
    }
}
