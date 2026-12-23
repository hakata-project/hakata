using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.Views;

/// <summary>What the card does with the text: underlines, hover, choosing one of identical words and the preview.</summary>
public partial class InsightCard
{
    static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    readonly DispatcherTimer openTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    readonly DispatcherTimer closeTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    (WordInsight Insight, int Start)? pointedMark;
    (WordInsight Insight, int Start)? hoverCardMark;
    bool isHoverCard;
    bool isPointerOverCard;
    Point lastPointerPosition;
    bool isCtrlPressed;
    InsightPick? pickAtPointerPress;
    bool underlineRefreshPending;
    /// <summary>The place of the previewed word, its new length and how far the text behind it moves. Null while no preview
    /// is shown.</summary>
    (int Start, int Length, int Shift)? previewedWord;
    WordInsight? hoveredOverviewInsight;

    internal bool IsPointerOverCard => isPointerOverCard;
    internal bool IsPreviewing => previewedWord is not null;

    /// <summary>The word of the overview row under the mouse, marked as active.</summary>
    internal WordInsight? HoveredOverviewInsight
    {
        get => hoveredOverviewInsight;
        set
        {
            if (ReferenceEquals(hoveredOverviewInsight, value)) return;
            hoveredOverviewInsight = value;
            ScheduleInsightUnderlinesRefresh();
        }
    }

    void InitializeHover()
    {
        openTimer.Tick += (_, _) =>
        {
            openTimer.Stop();
            OpenByHover();
        };
        closeTimer.Tick += (_, _) =>
        {
            closeTimer.Stop();
            Close(restoreFocus: HasKeyboardFocus);
        };
    }

    void AttachToText()
    {
        host.AddHandler(PointerPressedEvent, OnInsightPickPointerPressed, RoutingStrategies.Tunnel);
        host.AddHandler(PointerReleasedEvent, OnInsightPickPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        host.AddHandler(KeyDownEvent, OnHostKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(KeyUpEvent, OnHostKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);

        output.Box.AddHandler(PointerPressedEvent, OnOutputPointerPressed, RoutingStrategies.Tunnel);
        output.Box.PointerMoved += OnOutputPointerMoved;
        output.Box.PointerExited += (_, _) =>
        {
            isCtrlPressed = false;
            SetPointedMark(null);
        };
        output.Box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                ClearPopoverKeyboardSelection();
                ScheduleInsightUnderlinesRefresh();
                if (popoverAnchorFromOutput)
                    RepositionWordInsightPopup();
            }
            else if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
            {
                UpdatePreview();
            }
        };
        output.Box.SizeChanged += (_, _) => ScheduleInsightUnderlinesRefresh();
        output.Scroll.ScrollChanged += OnPaneScrollChanged;

        if (input is null) return;
        input.Box.AddHandler(PointerPressedEvent, (_, _) => CancelHover(), RoutingStrategies.Tunnel);
        input.Box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            ScheduleInsightUnderlinesRefresh();
            if (!popoverAnchorFromOutput)
                RepositionWordInsightPopup();
        };
        input.Box.SizeChanged += (_, _) => ScheduleInsightUnderlinesRefresh();
        input.Scroll.ScrollChanged += OnPaneScrollChanged;
    }

    // ---- hover -----------------------------------------------------------

    void OnOutputPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
            e.GetCurrentPoint(output.Box).Properties.IsLeftButtonPressed &&
            output.Underlines.HitTestMark(e.GetPosition(output.Underlines)) is { } hit)
        {
            e.Handled = true;
            openTimer.Stop();
            output.Box.ClearSelection(); // the clicked word is meant now, not the selected one
            InspectInsightInPopover(hit.Insight, hit.Start);
            return;
        }
        CancelHover();
    }

    void OnOutputPointerMoved(object? sender, PointerEventArgs e)
    {
        isCtrlPressed = ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers);
        var position = e.GetPosition(host);
        var hasMoved = position != lastPointerPosition; // a window that changes its size reports a move of a mouse at rest
        lastPointerPosition = position;
        if (IsPreviewing && hasMoved)
            ClearPopoverKeyboardSelection(); // a click has to land in the text the user sees
        var mark = output.Underlines.HitTestMark(e.GetPosition(output.Underlines));
        if (model?.InsightPick is not null)
        {
            output.Box.Cursor = mark is not null ? HandCursor : null;
            return;
        }
        // The pointed word is still noted while a button is down: releasing it there must not open the card.
        var isPressed = e.GetCurrentPoint(output.Box).Properties.IsLeftButtonPressed;
        SetPointedMark(mark is null ? null : (mark.Insight, mark.Start), canOpen: !isPressed);
        if (isPressed)
            openTimer.Stop();
    }

    void SetPointedMark((WordInsight Insight, int Start)? mark, bool canOpen = true)
    {
        // The timer starts only when the pointed word changes: after a cancel the card waits for the mouse to come back.
        if (pointedMark != mark)
        {
            pointedMark = mark;
            openTimer.Stop();
            if (mark is not null && canOpen && !(IsOpen && isHoverCard && hoverCardMark == mark))
                openTimer.Start();
            UpdateCloseTimer();
            ScheduleInsightUnderlinesRefresh();
        }
        UpdateOutputUnderlineCursor();
    }

    void ClearPointedMark() => SetPointedMark(null);

    void OpenByHover()
    {
        if (pointedMark is not { } mark ||
            model is not { CanShowInsights: true, InsightPick: null } ||
            (IsOpen && !isHoverCard) ||
            output.Box.ContextFlyout?.IsOpen == true ||
            input?.Box.ContextFlyout?.IsOpen == true ||
            TopLevel.GetTopLevel(host) is not Window { IsActive: true } ||
            CanHover?.Invoke() == false)
            return;

        Close(restoreFocus: HasKeyboardFocus);
        mark.Insight.OutputStart = mark.Start;
        model.SelectPopoverInsight(mark.Insight);
        hoverCardMark = mark;
        Show(fromOutput: true, mark.Start, mark.Start + mark.Insight.Current.Trim().Length, byHover: true);
    }

    /// <summary>The user does something with the text, so hover gets out of the way.</summary>
    void CancelHover()
    {
        openTimer.Stop();
        if (isHoverCard)
            Close(restoreFocus: HasKeyboardFocus);
    }

    /// <summary>A card the user has started to work with stays like one opened on purpose.</summary>
    void Pin()
    {
        isHoverCard = false;
        closeTimer.Stop();
    }

    /// <summary>A card opened by hover closes when the mouse is neither over its word nor over it.</summary>
    void UpdateCloseTimer()
    {
        var stays = !IsOpen || !isHoverCard || isPointerOverCard || openMenu is not null || isDraggingPopover ||
                    model is { PopoverBusy: true } || pointedMark == hoverCardMark;
        if (stays)
            closeTimer.Stop();
        else if (!closeTimer.IsEnabled)
            closeTimer.Start();
    }

    void OnCardPointerEntered(object? sender, PointerEventArgs e)
    {
        isPointerOverCard = true;
        openTimer.Stop();
        UpdateCloseTimer();
    }

    void OnCardPointerExited(object? sender, PointerEventArgs e)
    {
        isPointerOverCard = false;
        isPositionHeld = false;
        UpdateCloseTimer();
        PointerLeft?.Invoke();
    }

    void OnPaneScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta != default)
            CancelHover();
        RepositionWordInsightPopup();
    }

    void OnHostKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsPrimaryModifierKey(e.Key))
        {
            isCtrlPressed = true;
            UpdateOutputUnderlineCursor();
        }
        // Escape and Alt combinations are not typing; any other key typed in a text box dismisses hover.
        else if (!IsModifierKey(e.Key) && e.Key != Key.Escape && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
                 (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
        {
            CancelHover();
        }
    }

    void OnHostKeyUp(object? sender, KeyEventArgs e)
    {
        if (!IsPrimaryModifierKey(e.Key)) return;
        isCtrlPressed = false;
        UpdateOutputUnderlineCursor();
    }

    static bool IsPrimaryModifierKey(Key key) =>
        OperatingSystem.IsMacOS()
            ? key is Key.LWin or Key.RWin
            : key is Key.LeftCtrl or Key.RightCtrl;

    static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    internal void HandleHostWindowDeactivated()
    {
        isCtrlPressed = false;
        UpdateOutputUnderlineCursor();
        openTimer.Stop();
        if (!isPointerOverCard && openMenu is null)
            CancelHover();
    }

    void UpdateOutputUnderlineCursor()
    {
        output.Box.Cursor = pointedMark is not null && isCtrlPressed ? HandCursor : null;
    }

    // ---- choosing one of several identical words --------------------------

    void ShowInsightPick(InsightPick pick)
    {
        openTimer.Stop();
        Close(); // it would cover the words to choose from
        output.Box.Focus();
        // After the layout, which the banner above the text changes.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(model?.InsightPick, pick)) return;
            var length = pick.Insight.Current.Trim().Length;
            foreach (var place in pick.Places)
                if (IsSpanVisible(place, length)) return;
            ScrollSpanIntoView(output.Box, output.Scroll, pick.Places[0], length);
        }, DispatcherPriority.Loaded);
    }

    bool IsSpanVisible(int start, int length) =>
        TryGetSelectionRect(output.Box, start, start + length, out var presenter, out var rect) &&
        presenter.TranslatePoint(rect.TopLeft, output.Scroll) is { } top &&
        presenter.TranslatePoint(rect.BottomLeft, output.Scroll) is { } bottom &&
        top.Y >= 0 && bottom.Y <= output.Scroll.Viewport.Height;

    async void OnInsightPickPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        pickAtPointerPress = null;
        if (model is not { InsightPick: { } pick } vm || e.Source is not Visual source) return;
        if (source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;

        var isOnText = source.FindAncestorOfType<TextBox>(includeSelf: true) == output.Box;
        if (isOnText && e.GetCurrentPoint(output.Box).Properties.IsLeftButtonPressed &&
            output.Underlines.HitTestMark(e.GetPosition(output.Underlines)) is { } mark)
        {
            e.Handled = true;
            await SafeUi.Guard(async () =>
            {
                if (await vm.PickInsightPlaceAsync(mark.Start) && pick.Insight.OutputStart is { } start)
                    SetCaret(output.Box, start + pick.Insight.Current.Trim().Length);
            });
            return;
        }
        pickAtPointerPress = pick;
    }

    /// <summary>A click anywhere else cancels the choice. Only on release, because hiding the banner moves the button
    /// under the pointer; and not when that click has started another choice.</summary>
    void OnInsightPickPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pickAtPointerPress is { } pick && ReferenceEquals(model?.InsightPick, pick))
            model?.CancelInsightPick();
        pickAtPointerPress = null;
    }

    internal static void SetCaret(TextBox box, int caret)
    {
        box.SelectionStart = caret;
        box.SelectionEnd = caret;
        box.CaretIndex = caret;
    }

    // ---- preview -----------------------------------------------------------

    /// <summary>Shows the highlighted variant in a second box over the translation. The translation itself stays as it
    /// is, so its undo history and the known places of the words survive.</summary>
    void UpdatePreview()
    {
        if (output is null) return;
        var insight = model?.PopoverInsight;
        ReplacementResult result = default;
        var show = false;
        if (IsOpen && model is { CanApplyInsight: true } && insight is { IsMissing: false } &&
            popoverKbIndex >= 0 && popoverKbIndex < insight.Alternatives.Count &&
            insight.Alternatives[popoverKbIndex] is { IsActive: false } alt)
        {
            var (selectionStart, selectionEnd) = SelectionFor(insight);
            show = InsightMatcher.TryPreviewVariant(
                output.Box.Text ?? "", insight, alt.Text, selectionStart, selectionEnd, out result);
        }

        if (!show)
        {
            if (!IsPreviewing) return;
            previewedWord = null;
            outputPreview.IsVisible = false;
            output.Box.ClearValue(OpacityProperty);
        }
        else
        {
            var shift = result.UpdatedText.Length - (output.Box.Text ?? "").Length;
            var length = result.AppliedText.Length;
            previewedWord = (result.NewCaret - length, length, shift);
            outputPreview.Text = result.UpdatedText;
            outputPreview.IsVisible = true;
            output.Box.Opacity = 0;
        }
        ScheduleInsightUnderlinesRefresh();
    }

    // ---- underlines ----------------------------------------------------------

    void ScheduleInsightUnderlinesRefresh()
    {
        if (underlineRefreshPending) return;
        underlineRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            underlineRefreshPending = false;
            RefreshInsightUnderlinesNow();
        }, DispatcherPriority.Render);
    }

    internal void RefreshInsightUnderlinesNow()
    {
        if (output is null) return;
        if (model is null || !model.CanShowInsights || model.Insights.Count == 0)
        {
            output.Underlines.SetMarks(null);
            input?.Underlines.SetMarks(null);
            openTimer.Stop();
            return;
        }

        var pick = model.InsightPick;
        var cardInsight = IsOpen ? model.PopoverInsight : null;
        var activeInsight = pick?.Insight
                            ?? cardInsight
                            ?? HoveredOverviewInsight
                            ?? pointedMark?.Insight;
        var outputText = output.Box.Text ?? "";
        var shownBox = output.Box;
        if (IsPreviewing)
        {
            shownBox = outputPreview;
            outputPreview.UpdateLayout();
        }
        var outputMarks = new List<InsightMark>(model.Insights.Count);
        var usedSpans = new List<(int Start, int End)>(model.Insights.Count);

        void AddOutputMark(WordInsight insight, InsightMarkKind kind, int start, int shownStart, int length)
        {
            var end = shownStart + length;
            if (usedSpans.Exists(span => shownStart < span.End && end > span.Start)) return;
            if (!InsightUnderlineLayer.TryGetLineRects(shownBox, shownStart, length, output.Underlines, out var rects))
                return;
            usedSpans.Add((shownStart, end));
            outputMarks.Add(new InsightMark(rects, kind, insight, start));
        }

        void TryAddOutputMark(WordInsight insight, InsightMarkKind kind)
        {
            var length = insight.Current.Trim().Length;
            foreach (var start in pick?.Places ?? InsightTracker.FindShownPlaces(outputText, insight))
            {
                var shownStart = previewedWord is { } word && start > word.Start ? start + word.Shift : start;
                AddOutputMark(insight, kind, start, shownStart, length);
            }
        }

        // Priority order: Active > Applied > Available so overlapping phrases keep the strongest indicator.
        if (previewedWord is { } previewed && cardInsight is not null)
            AddOutputMark(cardInsight, InsightMarkKind.Active, previewed.Start, previewed.Start, previewed.Length);
        if (activeInsight is not null)
        {
            var isAppliedCardWord = ReferenceEquals(activeInsight, cardInsight) && activeInsight.CanRevertWord;
            TryAddOutputMark(activeInsight, isAppliedCardWord ? InsightMarkKind.Applied : InsightMarkKind.Active);
        }

        // While the user chooses a word, only the words to choose from are marked.
        var others = pick is null ? model.Insights : [];
        foreach (var insight in others)
        {
            if (insight is null || ReferenceEquals(insight, activeInsight)) continue;
            if (insight.CanRevertWord)
                TryAddOutputMark(insight, InsightMarkKind.Applied);
        }

        foreach (var insight in others)
        {
            if (insight is null || ReferenceEquals(insight, activeInsight) || insight.CanRevertWord) continue;
            TryAddOutputMark(insight, InsightMarkKind.Available);
        }

        output.Underlines.SetMarks(outputMarks);

        if (input is null) return;
        if (activeInsight is not null &&
            InsightMatcher.TryFindSourceSpan(input.Box.Text ?? "", activeInsight, out var srcStart, out var srcLen) &&
            InsightUnderlineLayer.TryGetLineRects(input.Box, srcStart, srcLen, input.Underlines, out var srcRects))
        {
            input.Underlines.SetMarks([new InsightMark(srcRects, InsightMarkKind.Active, activeInsight)]);
        }
        else
        {
            input.Underlines.SetMarks(null);
        }
    }
}
