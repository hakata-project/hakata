using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class TranslationWorkspace : UserControl
{
    const int MaxPillSelectionChars = TranslateViewModel.MaxFocusPhraseChars;
    static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    readonly AutoScrollPin outputScrollPin;
    readonly DispatcherTimer underlineTipTimer;
    TranslateViewModel? attachedVm;
    bool isExportingSound;
    bool bringCardIntoViewOnOpen;
    bool lastPointerShift;
    bool isPointerSelecting;
    bool suppressSelectionPill;
    bool suppressScrollClose;
    bool isCtrlPressed;
    bool restoreFocusOnPopoverClose;
    string activeSelectedPhrase = "";
    bool activeSelectionFromOutput;
    string? lastPopoverPhrase;
    bool lastPopoverFromOutput;
    int lastPopoverAnchorStart;
    int lastPopoverAnchorEnd;
    bool popoverAnchorFromOutput;
    int popoverAnchorStart;
    int popoverAnchorEnd;
    Point? popoverDraggedPosition;
    bool isDraggingPopover;
    PixelPoint popoverDragStartScreen;
    Point popoverDragInitialPos;
    double popoverDragScale = 1.0;
    readonly List<WordInsight> subscribedInsights = [];
    readonly Dictionary<IconButton, int> copyFlashGen = [];
    WordInsight? hoveredOverviewInsight;
    WordInsight? hoveredOutputUnderlineInsight;
    int popoverKbIndex = -1;
    InsightPick? pickAtPointerPress;
    bool underlineRefreshPending;

    internal TextBox InputTextBox => InputBox;
    internal Rect? LastPopoverAnchorRect { get; private set; }

    public TranslationWorkspace()
    {
        InitializeComponent();
        var nuanceGesture = new KeyGesture(Key.I, ShortcutPlatform.PrimaryModifier);
        InputNuancesItem.InputGesture = nuanceGesture;
        OutputNuancesItem.InputGesture = nuanceGesture;
        SpeakButton.AddHandler(PointerPressedEvent, OnSpeakForcePressed, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWorkspacePointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnInsightPickPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnInsightPickPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWorkspaceKeyUp, RoutingStrategies.Tunnel);
        WordInsightPopoverRoot.AddHandler(PointerPressedEvent, OnWorkspacePointerPressed, RoutingStrategies.Tunnel);
        WordInsightPopoverRoot.AddHandler(KeyDownEvent, OnPopoverKeyDown, RoutingStrategies.Tunnel);
        WordInsightPopoverRoot.AddHandler(KeyUpEvent, OnWorkspaceKeyUp, RoutingStrategies.Tunnel);
        outputScrollPin = new AutoScrollPin(OutputScroll, postToBackground: true);
        underlineTipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        underlineTipTimer.Tick += (_, _) =>
        {
            underlineTipTimer.Stop();
            if (hoveredOutputUnderlineInsight is not null &&
                !WordInsightPopup.IsOpen &&
                !isPointerSelecting &&
                OutputBox.ContextFlyout?.IsOpen != true &&
                TopLevel.GetTopLevel(this) is Window { IsActive: true })
            {
                ToolTip.SetIsOpen(OutputBox, true);
            }
        };

        DataContextChanged += (_, _) => SyncVmSubscription();
        AttachedToVisualTree += (_, _) => SyncVmSubscription();
        DetachedFromVisualTree += (_, _) =>
        {
            underlineTipTimer.Stop();
            CloseWordInsightPopover();
            DetachVmSubscription();
        };

        InputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                if (!activeSelectionFromOutput) activeSelectedPhrase = "";
                UpdateSelectionNuancePill(fromOutput: false);
                ScheduleInsightUnderlinesRefresh();
                if (WordInsightPopup.IsOpen && !popoverAnchorFromOutput)
                    RepositionWordInsightPopup();
            }
            else if (e.Property == TextBox.SelectionStartProperty ||
                     e.Property == TextBox.SelectionEndProperty)
            {
                UpdateSelectionNuancePill(fromOutput: false);
            }
        };

        OutputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                // The text was replaced from outside: the old selection would cover other words.
                if (!OutputBox.IsFocused) OutputBox.ClearSelection();
                if (activeSelectionFromOutput) activeSelectedPhrase = "";
                UpdateSelectionNuancePill(fromOutput: true);
                ScheduleInsightUnderlinesRefresh();
                if (WordInsightPopup.IsOpen && popoverAnchorFromOutput)
                    RepositionWordInsightPopup();
            }
            else if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
            {
                UpdateSelectionNuancePill(fromOutput: true);
            }
        };

        InputBox.SizeChanged += (_, _) => ScheduleInsightUnderlinesRefresh();
        OutputBox.SizeChanged += (_, _) => ScheduleInsightUnderlinesRefresh();
        OutputBox.PointerMoved += OnOutputBoxPointerMoved;
        OutputBox.PointerExited += (_, _) => ClearOutputUnderlineHover(resetCtrl: true);

        AttachSelectionPointerTracking(InputBox);
        AttachSelectionPointerTracking(OutputBox);

        InputBox.GotFocus += (_, _) => UpdateSelectionNuancePill(fromOutput: false);
        InputBox.LostFocus += (_, _) => RefreshSelectionPillVisibility();
        OutputBox.GotFocus += (_, _) => UpdateSelectionNuancePill(fromOutput: true);

        AlternativesButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        BackTranslateButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        VersionDiffButton.Click += (_, _) => bringCardIntoViewOnOpen = true;

        InputScroll.ScrollChanged += (_, _) => { RepositionSelectionPills(); RepositionWordInsightPopup(); };
        OutputScroll.ScrollChanged += (_, _) => { ClearOutputUnderlineHover(); RepositionSelectionPills(); RepositionWordInsightPopup(); };
        SizeChanged += (_, _) => { UpdatePopoverMaxWidth(); RepositionSelectionPills(); RepositionWordInsightPopup(); ScheduleInsightUnderlinesRefresh(); };

        WordInsightPopup.Opened += (_, _) =>
        {
            if (attachedVm is not null) attachedVm.IsPopoverOpen = true;
            SetCtrlPressed(false);
            underlineTipTimer.Stop();
            ToolTip.SetIsOpen(OutputBox, false);
            HideSelectionPills();
            ClearPopoverKeyboardSelection();
            ScheduleInsightUnderlinesRefresh();
            Dispatcher.UIThread.Post(() =>
            {
                if (WordInsightPopup.IsOpen)
                    WordInsightPopoverRoot.Focus();
            }, DispatcherPriority.Input);
        };
        WordInsightPopup.Closed += (_, _) =>
        {
            var shouldRestoreFocus = restoreFocusOnPopoverClose;
            restoreFocusOnPopoverClose = false;
            EndPopoverDrag(null);
            popoverDraggedPosition = null;
            ClearPopoverKeyboardSelection();
            if (attachedVm is not null)
            {
                attachedVm.IsPopoverOpen = false;
                // The word was pointed at for this popover only; a later click in the overview card means no particular word.
                if (attachedVm.PopoverInsight is { CanRevertWord: false } untouched)
                    untouched.OutputStart = null;
                if (attachedVm.PopoverBusy)
                    attachedVm.CancelPopoverInsights();
            }
            RefreshSelectionPillVisibility();
            ScheduleInsightUnderlinesRefresh();
            if (shouldRestoreFocus)
            {
                var targetBox = popoverAnchorFromOutput ? OutputBox : InputBox;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!WordInsightPopup.IsOpen && TopLevel.GetTopLevel(this) is Window { IsActive: true })
                        targetBox.Focus();
                }, DispatcherPriority.Input);
            }
        };

        WatchResultCardVisibility(VersionDiffPanel, alwaysBringIntoView: true);
        WatchResultCardVisibility(BackTranslationPanel, alwaysBringIntoView: true);
        WatchResultCardVisibility(AlternativesPanel, alwaysBringIntoView: false);
        WatchResultCardVisibility(InsightsPanel, alwaysBringIntoView: false);
    }

    void SyncVmSubscription()
    {
        var next = DataContext as TranslateViewModel;
        if (ReferenceEquals(attachedVm, next)) return;
        DetachVmSubscription();
        attachedVm = next;
        if (attachedVm is not null)
        {
            attachedVm.PropertyChanged += OnVmPropertyChanged;
            attachedVm.ReplaceOutputInBox = text => TextBoxUndo.ReplaceText(OutputBox, text);
        }
        SyncInsightItemSubscriptions();
        RefreshSelectionPillVisibility();
        ScheduleInsightUnderlinesRefresh();
    }

    void DetachVmSubscription()
    {
        if (attachedVm is null) return;
        attachedVm.IsPopoverOpen = false;
        attachedVm.PropertyChanged -= OnVmPropertyChanged;
        attachedVm.ReplaceOutputInBox = null;
        attachedVm = null;
        ClearInsightItemSubscriptions();
        hoveredOverviewInsight = null;
        ClearOutputUnderlineHover();
        OutputInsightUnderlines.SetMarks(null);
        InputInsightUnderlines.SetMarks(null);
    }

    void SyncInsightItemSubscriptions()
    {
        ClearInsightItemSubscriptions();
        if (attachedVm is null) return;
        foreach (var item in attachedVm.Insights)
        {
            if (item is null) continue;
            item.PropertyChanged += OnInsightItemPropertyChanged;
            subscribedInsights.Add(item);
        }
    }

    void ClearInsightItemSubscriptions()
    {
        foreach (var item in subscribedInsights)
            item.PropertyChanged -= OnInsightItemPropertyChanged;
        subscribedInsights.Clear();
    }

    void OnInsightItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WordInsight.Current) or nameof(WordInsight.Original) or nameof(WordInsight.CanRevertWord))
            ScheduleInsightUnderlinesRefresh();
    }

    void AttachSelectionPointerTracking(TextBox box)
    {
        box.AddHandler(PointerPressedEvent, (_, e) =>
        {
            suppressSelectionPill = false;
            if (ReferenceEquals(box, OutputBox) &&
                ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                e.GetCurrentPoint(box).Properties.IsLeftButtonPressed &&
                OutputInsightUnderlines.HitTestMark(e.GetPosition(OutputInsightUnderlines)) is { } hitMark)
            {
                e.Handled = true;
                OutputBox.ClearSelection(); // the clicked word is meant now, not the selected one
                InspectInsightInPopover(hitMark.Insight, hitMark.Start);
                return;
            }
            if (e.GetCurrentPoint(box).Properties.IsLeftButtonPressed)
            {
                if (ReferenceEquals(box, OutputBox))
                    ClearOutputUnderlineHover();
                isPointerSelecting = true;
                HideSelectionPills();
            }
        }, RoutingStrategies.Tunnel);
        box.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (!isPointerSelecting) return;
            isPointerSelecting = false;
            RefreshSelectionPillVisibility();
        }, RoutingStrategies.Tunnel);
        box.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            if (!isPointerSelecting) return;
            isPointerSelecting = false;
            RefreshSelectionPillVisibility();
        }, RoutingStrategies.Tunnel);
        box.AddHandler(KeyDownEvent, (_, _) => suppressSelectionPill = false, RoutingStrategies.Tunnel);
    }

    void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TranslateViewModel.ExtrasEnabled)
            or nameof(TranslateViewModel.IsStale)
            or nameof(TranslateViewModel.PopoverBusy)
            or nameof(TranslateViewModel.PopoverInsight))
            RefreshSelectionPillVisibility();

        if (e.PropertyName == nameof(TranslateViewModel.Insights))
        {
            SyncInsightItemSubscriptions();
            hoveredOverviewInsight = null;
            ClearOutputUnderlineHover();
            RefreshSelectionPillVisibility();
            ScheduleInsightUnderlinesRefresh();
        }
        else if (e.PropertyName is nameof(TranslateViewModel.PopoverInsight)
                 or nameof(TranslateViewModel.IsBusy)
                 or nameof(TranslateViewModel.IsStale))
        {
            ScheduleInsightUnderlinesRefresh();
        }
        else if (e.PropertyName == nameof(TranslateViewModel.InsightPick))
        {
            if (attachedVm?.InsightPick is { } pick) ShowInsightPick(pick);
            UpdateOutputUnderlineCursor();
            ScheduleInsightUnderlinesRefresh();
            RefreshSelectionPillVisibility();
        }

        if (WordInsightPopup.IsOpen && attachedVm is { } vm)
        {
            if (e.PropertyName is nameof(TranslateViewModel.IsBusy) or nameof(TranslateViewModel.IsStale) or nameof(TranslateViewModel.HasOutput) &&
                (vm.IsBusy || vm.IsStale || !vm.HasOutput))
            {
                CloseWordInsightPopover();
            }
            else if (e.PropertyName is nameof(TranslateViewModel.HasPopoverInsight)
                     or nameof(TranslateViewModel.PopoverBusy)
                     or nameof(TranslateViewModel.HasPopoverStatus) &&
                     !vm.HasPopoverInsight && !vm.PopoverBusy && !vm.HasPopoverStatus)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (WordInsightPopup.IsOpen && attachedVm is { } cur &&
                        !cur.HasPopoverInsight && !cur.PopoverBusy && !cur.HasPopoverStatus)
                        CloseWordInsightPopover();
                }, DispatcherPriority.Background);
            }
        }
    }

    static bool IsPrimaryModifierKey(Key key) =>
        OperatingSystem.IsMacOS()
            ? key is Key.LWin or Key.RWin
            : key is Key.LeftCtrl or Key.RightCtrl;

    void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        lastPointerShift = false;
        if (IsPrimaryModifierKey(e.Key))
            SetCtrlPressed(true);
        if (HandlePopoverKeyDown(e.Key, e.KeyModifiers, fromPopoverFocus: WordInsightPopoverRoot.IsKeyboardFocusWithin, e.Source))
            e.Handled = true;
    }

    void OnWorkspaceKeyUp(object? sender, KeyEventArgs e)
    {
        if (IsPrimaryModifierKey(e.Key))
            SetCtrlPressed(false);
    }

    void SetCtrlPressed(bool pressed)
    {
        if (isCtrlPressed == pressed) return;
        isCtrlPressed = pressed;
        UpdateOutputUnderlineCursor();
    }

    void OnPopoverKeyDown(object? sender, KeyEventArgs e)
    {
        lastPointerShift = false;
        if (HandlePopoverKeyDown(e.Key, e.KeyModifiers, fromPopoverFocus: true, e.Source) || TryUndoOutput(e))
            e.Handled = true;
    }

    internal bool TryUndoOutput(KeyEventArgs e) => TextBoxUndo.TryHandleKey(OutputBox, e);

    internal bool HandlePopoverKeyDown(Key key, KeyModifiers modifiers, bool fromPopoverFocus, object? source = null)
    {
        if (!WordInsightPopup.IsOpen) return false;
        if (key == Key.Escape)
            return TryCloseWordInsightPopover();

        var hasAlt = modifiers.HasFlag(KeyModifiers.Alt);
        var hasCtrl = modifiers.HasFlag(KeyModifiers.Control);
        var hasPrimary = ShortcutPlatform.HasPrimaryModifier(modifiers);
        var hasShift = modifiers.HasFlag(KeyModifiers.Shift);

        // Never hijack non-primary OS modifier combos or European AltGr (Ctrl+Alt).
        if (ShortcutPlatform.HasDisallowedExtraModifiers(modifiers) || (hasCtrl && hasAlt))
            return false;

        if (key == Key.I && hasPrimary && !hasShift && !hasAlt && DataContext is TranslateViewModel ctrlVm)
        {
            if (ctrlVm.HasMultipleInsights)
                OnShowPopoverInCard(null, new RoutedEventArgs());
            else
                CloseWordInsightPopover(restoreFocus: fromPopoverFocus);
            return true;
        }

        if (DataContext is not TranslateViewModel { PopoverInsight: { } insight } vm)
            return false;

        if ((key == Key.Left && (hasAlt || (fromPopoverFocus && !hasPrimary))) ||
            (key == Key.Right && (hasAlt || (fromPopoverFocus && !hasPrimary))))
        {
            return StepPopoverInsightBy(key == Key.Right ? 1 : -1);
        }

        if (!fromPopoverFocus && !hasAlt)
            return false;

        if (key == Key.Down && !hasPrimary)
        {
            MovePopoverKeyboardSelection(1);
            return true;
        }
        if (key == Key.Up && !hasPrimary)
        {
            MovePopoverKeyboardSelection(-1);
            return true;
        }
        if (key == Key.Enter && !hasPrimary && vm.CanApplyInsight)
        {
            // Never hijack Enter when the user tabbed to another popover control (steering chip, close, glossary, toggle, revert).
            if (IsNonVariantPopoverButtonFocused(source))
                return false;
            var focusedVariant = FindFocusedVariantAlternative(source);
            var idx = popoverKbIndex >= 0 && popoverKbIndex < insight.Alternatives.Count ? popoverKbIndex : 0;
            var chosen = focusedVariant
                ?? (idx < insight.Alternatives.Count ? insight.Alternatives[idx] : null);
            if (chosen is { Text.Length: > 0 })
            {
                _ = SafeUi.Guard(() => ApplyVariantDirectAsync(insight, chosen, fromPopover: true, shiftFlip: hasShift));
                return true;
            }
        }
        if (key == Key.Back && !hasPrimary && !hasShift && insight.CanRevertWord && vm.CanApplyInsight)
        {
            var useAi = vm.UseSmartInsightApply;
            _ = SafeUi.Guard(async () =>
            {
                EnsurePopoverKeyboardFocus();
                if (await vm.RevertInsightWordAsync(insight, useAi, fromPopover: true, OutputBox.SelectionStart, OutputBox.SelectionEnd))
                    UpdatePopoverAnchorAfterRevert(insight);
                RepositionWordInsightPopup();
                EnsurePopoverKeyboardFocus();
            });
            return true;
        }

        var digit = key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            Key.D5 or Key.NumPad5 => 4,
            _ => -1,
        };
        if (digit >= 0 && !hasPrimary && digit < insight.Alternatives.Count && vm.CanApplyInsight &&
            insight.Alternatives[digit] is { Text.Length: > 0 } quickAlt)
        {
            SetPopoverKeyboardSelection(digit);
            _ = SafeUi.Guard(() => ApplyVariantDirectAsync(insight, quickAlt, fromPopover: true, shiftFlip: hasShift));
            return true;
        }

        return false;
    }

    bool IsNonVariantPopoverButtonFocused(object? source)
    {
        var focused = (source as Visual)
            ?? (TopLevel.GetTopLevel(WordInsightPopoverRoot)?.FocusManager?.GetFocusedElement() as Visual)
            ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        if (focused is null) return false;
        if (focused.FindAncestorOfType<ToggleButton>(includeSelf: true) is not null)
            return true;
        if (focused.FindAncestorOfType<Button>(includeSelf: true) is { } btn)
            return !btn.Classes.Contains("insightVariantApply");
        return false;
    }

    Alternative? FindFocusedVariantAlternative(object? source)
    {
        var focused = (source as Visual)
            ?? (TopLevel.GetTopLevel(WordInsightPopoverRoot)?.FocusManager?.GetFocusedElement() as Visual)
            ?? (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual);
        if (focused?.FindAncestorOfType<Button>(includeSelf: true) is { } btn &&
            btn.Classes.Contains("insightVariantApply") &&
            btn.DataContext is Alternative { Text.Length: > 0 } alt)
            return alt;
        return null;
    }

    void OnPopoverVariantGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is not Button { DataContext: Alternative alt } ||
            attachedVm?.PopoverInsight is not { Alternatives.Count: > 0 } insight)
            return;
        for (var i = 0; i < insight.Alternatives.Count; i++)
        {
            if (ReferenceEquals(insight.Alternatives[i], alt))
            {
                SetPopoverKeyboardSelection(i, scrollIntoView: false);
                return;
            }
        }
    }

    void EnsurePopoverKeyboardFocus()
    {
        if (!WordInsightPopup.IsOpen) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (WordInsightPopup.IsOpen && !WordInsightPopoverRoot.IsKeyboardFocusWithin)
                WordInsightPopoverRoot.Focus();
        }, DispatcherPriority.Input);
    }

    void ClearPopoverKeyboardSelection()
    {
        popoverKbIndex = -1;
        if (attachedVm?.PopoverInsight is { } active)
            foreach (var a in active.Alternatives)
                if (a is not null) a.IsKeyboardSelected = false;
        if (attachedVm is not null)
            foreach (var item in attachedVm.Insights)
                if (item is not null)
                    foreach (var a in item.Alternatives)
                        if (a is not null) a.IsKeyboardSelected = false;
    }

    void MovePopoverKeyboardSelection(int delta)
    {
        if (attachedVm?.PopoverInsight is not { Alternatives.Count: > 0 } insight) return;
        var count = insight.Alternatives.Count;
        var next = popoverKbIndex < 0
            ? (delta > 0 ? 0 : count - 1)
            : ((popoverKbIndex + delta) % count + count) % count;
        SetPopoverKeyboardSelection(next);
        // If focus was sitting on another popover control (e.g. Next, Smart/Local, Copy), return focus
        // to the popover root so pressing Enter applies the highlighted variant instead of re-clicking that button.
        if (IsNonVariantPopoverButtonFocused(null))
            WordInsightPopoverRoot.Focus();
    }

    void SetPopoverKeyboardSelection(int index, bool scrollIntoView = true)
    {
        if (attachedVm?.PopoverInsight is not { Alternatives.Count: > 0 } insight) return;
        popoverKbIndex = Math.Clamp(index, 0, insight.Alternatives.Count - 1);
        for (var i = 0; i < insight.Alternatives.Count; i++)
        {
            if (insight.Alternatives[i] is { } alt)
                alt.IsKeyboardSelected = i == popoverKbIndex;
        }
        if (scrollIntoView)
            ScrollPopoverSelectedVariantIntoView(popoverKbIndex);
    }

    void ScrollPopoverSelectedVariantIntoView(int index)
    {
        if (index < 0 || !WordInsightPopup.IsOpen) return;
        var list = WordInsightPopoverRoot.FindDescendantOfType<ItemsControl>();
        if (list?.ContainerFromIndex(index) is Control container)
            container.BringIntoView();
    }

    internal bool StepPopoverInsightBy(int delta)
    {
        if (DataContext is not TranslateViewModel vm) return false;
        ClearPopoverKeyboardSelection();
        var next = vm.StepPopoverInsight(delta);
        if (next is null) return false;

        if (InsightMatcher.TryFindSpan(OutputBox.Text ?? "", next, out var outStart, out var outLen))
        {
            popoverAnchorFromOutput = true;
            popoverAnchorStart = outStart;
            popoverAnchorEnd = outStart + outLen;
            ScrollSpanIntoView(OutputBox, OutputScroll, outStart, outLen);
        }
        else if (InsightMatcher.TryFindSourceSpan(InputBox.Text ?? "", next, out var srcStart, out var srcLen))
        {
            popoverAnchorFromOutput = false;
            popoverAnchorStart = srcStart;
            popoverAnchorEnd = srcStart + srcLen;
            ScrollSpanIntoView(InputBox, InputScroll, srcStart, srcLen);
        }

        ArmSuppressScrollClose();
        RepositionWordInsightPopup();
        ScheduleInsightUnderlinesRefresh();
        return true;
    }

    void OnPopoverPrevInsight(object? sender, RoutedEventArgs e) => StepPopoverInsightBy(-1);
    void OnPopoverNextInsight(object? sender, RoutedEventArgs e) => StepPopoverInsightBy(1);

    internal bool TryCloseWordInsightPopover()
    {
        if (!WordInsightPopup.IsOpen) return false;
        CloseWordInsightPopover(restoreFocus: WordInsightPopoverRoot.IsKeyboardFocusWithin);
        return true;
    }

    void CloseWordInsightPopover(bool restoreFocus = false)
    {
        if (WordInsightPopup.IsOpen)
        {
            restoreFocusOnPopoverClose = restoreFocus;
            WordInsightPopup.IsOpen = false;
        }
    }

    void OnCloseWordInsightPopover(object? sender, RoutedEventArgs e) =>
        CloseWordInsightPopover(restoreFocus: WordInsightPopoverRoot.IsKeyboardFocusWithin);

    void OnWorkspacePointerPressed(object? sender, PointerPressedEventArgs e) =>
        lastPointerShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

    // ---- choosing one of several identical words --------------------------

    void ShowInsightPick(InsightPick pick)
    {
        CloseWordInsightPopover(); // it would cover the words to choose from
        OutputBox.Focus();
        // After the layout, which the banner above the text changes.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(attachedVm?.InsightPick, pick)) return;
            var length = pick.Insight.Current.Trim().Length;
            foreach (var place in pick.Places)
                if (IsSpanVisible(place, length)) return;
            ScrollSpanIntoView(OutputBox, OutputScroll, pick.Places[0], length);
        }, DispatcherPriority.Loaded);
    }

    bool IsSpanVisible(int start, int length) =>
        TryGetSelectionRect(OutputBox, start, start + length, out var presenter, out var rect) &&
        presenter.TranslatePoint(rect.TopLeft, OutputScroll) is { } top &&
        presenter.TranslatePoint(rect.BottomLeft, OutputScroll) is { } bottom &&
        top.Y >= 0 && bottom.Y <= OutputScroll.Viewport.Height;

    async void OnInsightPickPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        pickAtPointerPress = null;
        if (attachedVm is not { InsightPick: { } pick } vm || e.Source is not Visual source) return;
        if (source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;

        var isOnText = source.FindAncestorOfType<TextBox>(includeSelf: true) == OutputBox;
        if (isOnText && e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed &&
            OutputInsightUnderlines.HitTestMark(e.GetPosition(OutputInsightUnderlines)) is { } mark)
        {
            e.Handled = true;
            await SafeUi.Guard(async () =>
            {
                if (await vm.PickInsightPlaceAsync(mark.Start) && pick.Insight.OutputStart is { } start)
                    SetOutputCaret(start + pick.Insight.Current.Trim().Length);
            });
            return;
        }
        pickAtPointerPress = pick;
    }

    /// <summary>A click anywhere else cancels the choice. Only on release, because hiding the banner moves the button
    /// under the pointer; and not when that click has started another choice.</summary>
    void OnInsightPickPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pickAtPointerPress is { } pick && ReferenceEquals(attachedVm?.InsightPick, pick))
            attachedVm?.CancelInsightPick();
        pickAtPointerPress = null;
    }

    internal bool TryCancelInsightPick()
    {
        if (attachedVm?.InsightPick is null) return false;
        attachedVm.CancelInsightPick();
        return true;
    }

    void SetOutputCaret(int caret)
    {
        OutputBox.SelectionStart = caret;
        OutputBox.SelectionEnd = caret;
        OutputBox.CaretIndex = caret;
    }

    static int SelectionStart(TextBox box) => Math.Min(box.SelectionStart, box.SelectionEnd);

    static string? GetValidSelection(TextBox box, int maxLen = MaxPillSelectionChars)
    {
        var text = box.Text;
        if (string.IsNullOrEmpty(text)) return null;
        var start = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        if (end <= start) return null;
        var selected = text[start..end].Trim();
        if (selected.Length == 0 || selected.Length > maxLen) return null;
        if (selected.Contains('\r') || selected.Contains('\n')) return null;
        return selected;
    }

    (string Phrase, bool FromOutput)? GetActiveSelectionForInsights()
    {
        if (OutputBox.IsFocused)
            return GetValidSelection(OutputBox, TranslateViewModel.MaxFocusPhraseChars) is { } outSel ? (outSel, true) : null;
        if (InputBox.IsFocused)
            return GetValidSelection(InputBox, TranslateViewModel.MaxFocusPhraseChars) is { } inSel ? (inSel, false) : null;
        return null;
    }

    void UpdateSelectionNuancePill(bool fromOutput)
    {
        var box = fromOutput ? OutputBox : InputBox;
        var selected = GetValidSelection(box);
        if (selected is not null)
        {
            if (box.IsFocused || activeSelectionFromOutput == fromOutput)
            {
                activeSelectedPhrase = selected;
                activeSelectionFromOutput = fromOutput;
            }
        }
        else if (box.IsFocused || activeSelectionFromOutput == fromOutput)
        {
            activeSelectedPhrase = "";
            activeSelectionFromOutput = fromOutput;
        }
        RefreshSelectionPillVisibility();
    }

    void RefreshSelectionPillVisibility()
    {
        if (isPointerSelecting || suppressSelectionPill || activeSelectedPhrase.Length == 0 ||
            attachedVm?.InsightPick is not null ||
            DataContext is not TranslateViewModel vm ||
            !vm.CanOpenPopoverForPhrase(activeSelectedPhrase, activeSelectionFromOutput, SelectionStart(OutputBox)))
        {
            HideSelectionPills();
            return;
        }

        if (WordInsightPopup.IsOpen &&
            (vm.PopoverBusy ||
             PhraseMatchesInsight(activeSelectedPhrase, vm.PopoverInsight, activeSelectionFromOutput) ||
             (!string.IsNullOrEmpty(lastPopoverPhrase) &&
              string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(lastPopoverPhrase),
                            InsightMatcher.NormalizePhraseEdgePunctuation(activeSelectedPhrase),
                            StringComparison.OrdinalIgnoreCase))))
        {
            HideSelectionPills();
            return;
        }

        var box = activeSelectionFromOutput ? OutputBox : InputBox;
        if (!box.IsFocused || box.ContextFlyout?.IsOpen == true)
        {
            HideSelectionPills();
            return;
        }
        var overlay = activeSelectionFromOutput ? OutputSelectionOverlay : InputSelectionOverlay;
        var pill = activeSelectionFromOutput ? OutputSelectionNuancePill : InputSelectionNuancePill;
        var pillLabel = activeSelectionFromOutput ? OutputSelectionNuanceLabel : InputSelectionNuanceLabel;
        var otherPill = activeSelectionFromOutput ? InputSelectionNuancePill : OutputSelectionNuancePill;

        var cached = vm.FindCachedInsightForPhrase(activeSelectedPhrase, activeSelectionFromOutput, SelectionStart(OutputBox));
        pillLabel.Text = cached is { Alternatives.Count: > 0 }
            ? Loc.T("Workspace_SelectionNuancePillCachedText", cached.Alternatives.Count)
            : Loc.T("Workspace_SelectionNuancePillText");

        otherPill.IsVisible = false;

        if (!TryPositionPillUnderSelection(box, overlay, pill))
        {
            pill.IsVisible = false;
            return;
        }
        pill.IsVisible = true;
    }

    void HideSelectionPills()
    {
        InputSelectionNuancePill.IsVisible = false;
        OutputSelectionNuancePill.IsVisible = false;
    }

    void RepositionSelectionPills()
    {
        if (activeSelectedPhrase.Length > 0 || InputSelectionNuancePill.IsVisible || OutputSelectionNuancePill.IsVisible)
            RefreshSelectionPillVisibility();
    }

    static bool TryPositionPillUnderSelection(TextBox box, Canvas overlay, Button pill)
    {
        if (!TryGetSelectionRect(box, box.SelectionStart, box.SelectionEnd, out var presenter, out var selRect))
            return false;
        if (overlay.Bounds.Width <= 0 || overlay.Bounds.Height <= 0)
            return false;
        var topLeft = presenter.TranslatePoint(selRect.TopLeft, overlay);
        var bottomLeft = presenter.TranslatePoint(selRect.BottomLeft, overlay);
        if (topLeft is null || bottomLeft is null)
            return false;

        // Hide when selection scrolled outside the visible viewport of the pane
        if (bottomLeft.Value.Y < 0 || topLeft.Value.Y > overlay.Bounds.Height)
            return false;

        // Avalonia returns DesiredSize=(0,0) when measuring an invisible control, so ensure visibility before measuring.
        var wasVisible = pill.IsVisible;
        if (!wasVisible) pill.IsVisible = true;
        pill.Measure(new Size(overlay.Bounds.Width, overlay.Bounds.Height));
        var pillWidth = pill.DesiredSize.Width > 0 ? pill.DesiredSize.Width : 120;
        var pillHeight = pill.DesiredSize.Height > 0 ? pill.DesiredSize.Height : 26;

        const double margin = 6;
        const double gap = 4;
        var x = Math.Clamp(bottomLeft.Value.X, margin, Math.Max(margin, overlay.Bounds.Width - pillWidth - margin));
        var y = bottomLeft.Value.Y + gap;
        if (y + pillHeight > overlay.Bounds.Height - margin)
        {
            var above = topLeft.Value.Y - pillHeight - gap;
            y = above >= margin ? above : Math.Max(margin, overlay.Bounds.Height - pillHeight - margin);
        }

        Canvas.SetLeft(pill, Math.Round(x));
        Canvas.SetTop(pill, Math.Round(y));
        return true;
    }

    static bool TryGetSelectionRect(TextBox box, int selStart, int selEnd, out TextPresenter presenter, out Rect rect)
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

    /// <summary>Handles Ctrl+I: opens the anchored nuance popover directly under the selected text
    /// when a short selection is active, or under the underlined insight containing the caret at 0 tokens,
    /// otherwise falls back to the general Key nuances overview card.</summary>
    internal async Task<bool> TriggerInsightsShortcutAsync()
    {
        if (DataContext is not TranslateViewModel vm || vm.IsBusy || vm.IsStale) return false;
        if (GetActiveSelectionForInsights() is { } sel)
        {
            if (!vm.CanOpenPopoverForPhrase(sel.Phrase, sel.FromOutput, SelectionStart(OutputBox))) return false;
            await OpenWordInsightPopoverAsync(sel.Phrase, sel.FromOutput);
            return true;
        }
        if (TryFindInsightAtCaret(vm, out var outputStart) is { } caretInsight)
        {
            InspectInsightInPopover(caretInsight, outputStart);
            return true;
        }
        if (vm.ExtrasEnabled && vm.InsightsCommand.CanExecute(null))
        {
            bringCardIntoViewOnOpen = true;
            await vm.InsightsCommand.ExecuteAsync(null);
            return true;
        }
        return false;
    }

    WordInsight? TryFindInsightAtCaret(TranslateViewModel vm, out int? outputStart)
    {
        outputStart = null;
        if (vm.IsStale || vm.Insights.Count == 0) return null;

        if (OutputBox.IsFocused)
        {
            var caret = OutputBox.CaretIndex;
            var text = OutputBox.Text ?? "";
            foreach (var insight in vm.Insights)
            {
                if (insight is null) continue;
                var length = insight.Current.Trim().Length;
                foreach (var place in InsightTracker.FindShownPlaces(text, insight))
                {
                    if (caret < place || caret > place + length) continue;
                    outputStart = place;
                    return insight;
                }
            }
        }
        else if (InputBox.IsFocused)
        {
            var caret = InputBox.CaretIndex;
            var text = InputBox.Text ?? "";
            foreach (var insight in vm.Insights)
            {
                if (insight is null) continue;
                if (InsightMatcher.TryFindSourceSpan(text, insight, out var start, out var len) &&
                    caret >= start && caret <= start + len)
                    return insight;
            }
        }
        return null;
    }

    async Task OpenWordInsightPopoverAsync(string phrase, bool fromOutput, (int Start, int End)? explicitSpan = null)
    {
        if (DataContext is not TranslateViewModel vm) return;
        var box = fromOutput ? OutputBox : InputBox;
        var spanStart = explicitSpan?.Start ?? SelectionStart(box);
        if (!vm.CanOpenPopoverForPhrase(phrase, fromOutput, spanStart)) return;
        var spanEnd = explicitSpan?.End ?? Math.Max(box.SelectionStart, box.SelectionEnd);
        lastPopoverPhrase = phrase;
        lastPopoverFromOutput = fromOutput;
        lastPopoverAnchorStart = spanStart;
        lastPopoverAnchorEnd = spanEnd;
        HideSelectionPills();
        CloseWordInsightPopover();

        // Start lookup first so synchronous cache hit / busy state / rejection settles BEFORE opening,
        // eliminating a 1-frame flash of a previous word and preventing empty popovers on secret blocks.
        var lookupTask = vm.InsightsForPhraseAsync(phrase, fromOutput, openCard: false, outputStart: spanStart);
        if (vm.HasPopoverInsight || vm.PopoverBusy || vm.HasPopoverStatus)
            ShowWordInsightPopoverForSpan(fromOutput, spanStart, spanEnd);
        await lookupTask;
    }

    async void OnRetryPopoverInsights(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(lastPopoverPhrase)) return;
        await SafeUi.Guard(() => OpenWordInsightPopoverAsync(
            lastPopoverPhrase,
            lastPopoverFromOutput,
            explicitSpan: (lastPopoverAnchorStart, lastPopoverAnchorEnd)));
    }

    static bool PhraseMatchesInsight(string phrase, WordInsight? insight, bool fromOutput)
    {
        if (insight is null || string.IsNullOrWhiteSpace(phrase)) return false;
        var trimmed = InsightMatcher.NormalizePhraseEdgePunctuation(phrase);
        if (trimmed.Length == 0) return false;
        if (!fromOutput)
            return string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.Word), trimmed, StringComparison.OrdinalIgnoreCase);
        return string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.Current), trimmed, StringComparison.OrdinalIgnoreCase);
    }

    void UpdatePopoverMaxWidth()
    {
        var avail = Bounds.Width > 0 ? Bounds.Width - 24 : 396;
        WordInsightPopoverRoot.MaxWidth = Math.Clamp(avail, 280, 396);
    }

    void ArmSuppressScrollClose()
    {
        suppressScrollClose = true;
        Dispatcher.UIThread.Post(() =>
        {
            suppressScrollClose = false;
            if (WordInsightPopup.IsOpen && popoverDraggedPosition is null && ComputePopoverAnchorRect() is { } rect)
                WordInsightPopup.PlacementRect = rect;
        }, DispatcherPriority.Loaded);
    }

    static void ScrollSpanIntoView(TextBox box, ScrollViewer scroll, int start, int length)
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

    void ShowWordInsightPopoverForSpan(bool fromOutput, int spanStart, int spanEnd)
    {
        // Keep only one Word Insights surface open at a time (mutual exclusion with bottom card).
        if (DataContext is TranslateViewModel { InsightsVisible: true } vm)
        {
            vm.InsightsVisible = false;
            OutputScroll.UpdateLayout();
        }

        attachedVm?.CancelInsightPick();
        popoverAnchorFromOutput = fromOutput;
        popoverAnchorStart = Math.Min(spanStart, spanEnd);
        popoverAnchorEnd = Math.Max(spanStart, spanEnd);
        popoverDraggedPosition = null;
        UpdatePopoverMaxWidth();

        if (popoverAnchorEnd > popoverAnchorStart)
        {
            var box = fromOutput ? OutputBox : InputBox;
            var scroll = fromOutput ? OutputScroll : InputScroll;
            ScrollSpanIntoView(box, scroll, popoverAnchorStart, popoverAnchorEnd - popoverAnchorStart);
        }

        // Keep PlacementTarget on WorkspaceRoot (never inside TextBox/TextPresenter) so TextBox's
        // inherited Ibeam cursor can never bleed into the popup.
        WordInsightPopup.PlacementTarget = this;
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
            var anchorRect = ComputePopoverAnchorRect() ?? p.AnchorRectangle;
            LastPopoverAnchorRect = anchorRect;
            // Inflate vertically by 6px instead of positive Y offset so FlipY keeps symmetric 6px breathing room above the word too.
            p.AnchorRectangle = new Rect(anchorRect.X, Math.Max(0, anchorRect.Y - 6), anchorRect.Width, anchorRect.Height + 12);
            p.Anchor = PopupAnchor.BottomLeft;
            p.Gravity = PopupGravity.BottomRight;
            p.Offset = default;
            p.ConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideX;
        };
        ArmSuppressScrollClose();
        WordInsightPopup.PlacementRect = ComputePopoverAnchorRect();
        WordInsightPopup.IsOpen = true;
    }

    internal void HandleHostWindowPositionChanged()
    {
        if (!WordInsightPopup.IsOpen) return;
        RepositionWordInsightPopup();
        // Force Avalonia's native popup host to recompute screen coordinates when the host window moved
        // even if the window-relative PlacementRect stayed identical (e.g. parked/dragged popover).
        WordInsightPopup.HorizontalOffset = WordInsightPopup.HorizontalOffset == 0 ? 0.01 : 0;
    }

    internal void HandleHostWindowDeactivated()
    {
        SetCtrlPressed(false);
        underlineTipTimer.Stop();
        ToolTip.SetIsOpen(OutputBox, false);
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
            maxW = Bounds.Width;
            maxH = Bounds.Height;
        }
        if (maxW > 0 && maxH > 0)
        {
            return new Point(
                Math.Clamp(windowPos.X, 0, Math.Max(0, maxW - 120)),
                Math.Clamp(windowPos.Y, 0, Math.Max(0, maxH - 80)));
        }
        return windowPos;
    }

    internal void SetPopoverDraggedPosition(Point windowPos)
    {
        var clamped = ClampDraggedPopoverPosition(windowPos);
        popoverDraggedPosition = clamped;
        if (WordInsightPopup.IsOpen)
            WordInsightPopup.PlacementRect = new Rect(clamped.X, clamped.Y, 1, 1);
    }

    internal void ResetPopoverPosition()
    {
        popoverDraggedPosition = null;
        if (!WordInsightPopup.IsOpen) return;
        var box = popoverAnchorFromOutput ? OutputBox : InputBox;
        var scroll = popoverAnchorFromOutput ? OutputScroll : InputScroll;
        ResolveEffectivePopoverSpan(box.Text ?? "", out var start, out var end);
        if (end > start)
            ScrollSpanIntoView(box, scroll, start, end - start);
        ArmSuppressScrollClose();
        if (ComputePopoverAnchorRect() is { } rect)
            WordInsightPopup.PlacementRect = rect;
    }

    void OnPopoverDragPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!WordInsightPopup.IsOpen) return;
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
        if (!isDraggingPopover || !WordInsightPopup.IsOpen) return;
        var curScreen = WordInsightPopoverBorder.PointToScreen(e.GetPosition(WordInsightPopoverBorder));
        var dx = (curScreen.X - popoverDragStartScreen.X) / popoverDragScale;
        var dy = (curScreen.Y - popoverDragStartScreen.Y) / popoverDragScale;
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

    /// <summary>Opens the rich inline popover for an overview row directly under its matching phrase
    /// in the translation (or source fallback) at 0 extra tokens. <paramref name="outputStart"/> is the word the user
    /// pointed at, if any.</summary>
    internal void InspectInsightInPopover(WordInsight insight, int? outputStart = null)
    {
        if (DataContext is not TranslateViewModel vm || vm.IsBusy || vm.IsStale || !vm.HasOutput) return;
        HideSelectionPills();
        CloseWordInsightPopover();
        if (outputStart is not null) insight.OutputStart = outputStart;

        vm.PopoverInsight = insight;
        vm.PopoverBusy = false;
        vm.PopoverFailed = false;
        vm.PopoverStatus = "";
        vm.SyncInsightsGlossaryState();

        var fromOutput = true;
        int start = 0, end = 0;
        if (InsightMatcher.TryFindSpan(OutputBox.Text ?? "", insight, out var outStart, out var outLen))
        {
            fromOutput = true;
            start = outStart;
            end = outStart + outLen;
        }
        else if (InsightMatcher.TryFindSourceSpan(InputBox.Text ?? "", insight, out var srcStart, out var srcLen))
        {
            fromOutput = false;
            start = srcStart;
            end = srcStart + srcLen;
        }

        ShowWordInsightPopoverForSpan(fromOutput, start, end);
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
        if (popoverAnchorFromOutput && DataContext is TranslateViewModel { PopoverInsight: { OutputStart: { } known } inspected })
        {
            start = known;
            end = known + inspected.Current.Trim().Length;
            return;
        }
        // Preserve the exact occurrence the user selected (important when the same word appears twice)
        // and only fall back to searching the whole text if the span no longer matches after an edit.
        if (DataContext is TranslateViewModel { PopoverInsight: { } activeInsight } &&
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

    Rect? ComputePopoverAnchorRect()
    {
        var box = popoverAnchorFromOutput ? OutputBox : InputBox;
        var text = box.Text ?? "";
        ResolveEffectivePopoverSpan(text, out var start, out var end);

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
        if (!WordInsightPopup.IsOpen) return;
        // When the user manually dragged the popover aside, keep it parked (clamped inside resized windows).
        if (popoverDraggedPosition is { } dragged)
        {
            dragged = ClampDraggedPopoverPosition(dragged);
            popoverDraggedPosition = dragged;
            WordInsightPopup.PlacementRect = new Rect(dragged.X, dragged.Y, 1, 1);
            return;
        }
        var box = popoverAnchorFromOutput ? OutputBox : InputBox;
        var overlay = popoverAnchorFromOutput ? OutputSelectionOverlay : InputSelectionOverlay;
        var text = box.Text ?? "";
        ResolveEffectivePopoverSpan(text, out var start, out var end);

        if (!suppressScrollClose &&
            end > start && TryGetSelectionRect(box, start, end, out var presenter, out var selRect) &&
            overlay.Bounds.Height > 0 &&
            presenter.TranslatePoint(selRect.TopLeft, overlay) is { } topLeft &&
            presenter.TranslatePoint(selRect.BottomLeft, overlay) is { } bottomLeft)
        {
            if (bottomLeft.Y < 0 || topLeft.Y > overlay.Bounds.Height)
            {
                CloseWordInsightPopover();
                return;
            }
        }

        if (ComputePopoverAnchorRect() is { } nextRect)
            WordInsightPopup.PlacementRect = nextRect;
    }

    void WatchResultCardVisibility(ResultCard card, bool alwaysBringIntoView)
    {
        card.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (ReferenceEquals(card, InsightsPanel))
            {
                if (card.IsVisible) CloseWordInsightPopover();
            }
            if (!card.IsVisible) return;
            var vm = DataContext as TranslateViewModel;
            if (!alwaysBringIntoView && !bringCardIntoViewOnOpen && vm?.IsExtraBusy != true)
                return;
            bringCardIntoViewOnOpen = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (card.IsVisible) card.BringIntoView();
            }, DispatcherPriority.Loaded);
        };
    }

    public void FocusInput() => InputBox.Focus();

    public void ScrollOutputToEndIfPinned() => outputScrollPin.ScrollToEndIfPinned();

    public void ResetOutputScrollPin() => outputScrollPin.Reset();

    void OnInputAreaClick(object? sender, PointerPressedEventArgs e) => InputBox.Focus();

    void OnSpeakForcePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!SpeakButton.IsEnabled || DataContext is not TranslateViewModel { CanSpeak: true } vm) return;
        if (!ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers)) return;
        if (!e.GetCurrentPoint(SpeakButton).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        vm.Speak.ForceToggleCommand.Execute(null);
    }

    // ---- context menus on InputBox / OutputBox ---------------------------

    void OnInputContextFlyoutOpening(object? sender, EventArgs e)
    {
        HideSelectionPills();
        var hasSel = InputBox.SelectionStart != InputBox.SelectionEnd;
        InputCutItem.IsEnabled = hasSel;
        InputCopyItem.IsEnabled = hasSel;
        InputSelectAllItem.IsEnabled = !string.IsNullOrEmpty(InputBox.Text);
        var validPhrase = GetValidSelection(InputBox, TranslateViewModel.MaxFocusPhraseChars);
        InputNuancesItem.IsEnabled = validPhrase is not null &&
                                     DataContext is TranslateViewModel vm &&
                                     vm.CanOpenPopoverForPhrase(validPhrase, fromOutput: false);
    }

    void OnOutputContextFlyoutOpening(object? sender, EventArgs e)
    {
        ClearOutputUnderlineHover();
        HideSelectionPills();
        var hasSel = OutputBox.SelectionStart != OutputBox.SelectionEnd;
        OutputCutItem.IsEnabled = hasSel && !OutputBox.IsReadOnly;
        OutputCopyItem.IsEnabled = hasSel;
        OutputPasteItem.IsEnabled = !OutputBox.IsReadOnly;
        OutputSelectAllItem.IsEnabled = !string.IsNullOrEmpty(OutputBox.Text);
        var validPhrase = GetValidSelection(OutputBox, TranslateViewModel.MaxFocusPhraseChars);
        OutputNuancesItem.IsEnabled = validPhrase is not null &&
                                      DataContext is TranslateViewModel vm &&
                                      vm.CanOpenPopoverForPhrase(validPhrase, fromOutput: true, SelectionStart(OutputBox));
    }

    void OnContextFlyoutClosed(object? sender, EventArgs e) => RefreshSelectionPillVisibility();

    void OnInputCut(object? sender, RoutedEventArgs e) => InputBox.Cut();
    void OnInputCopy(object? sender, RoutedEventArgs e) => InputBox.Copy();
    void OnInputPaste(object? sender, RoutedEventArgs e) => InputBox.Paste();
    void OnInputSelectAll(object? sender, RoutedEventArgs e) => InputBox.SelectAll();

    void OnOutputCut(object? sender, RoutedEventArgs e) => OutputBox.Cut();
    void OnOutputCopy(object? sender, RoutedEventArgs e) => OutputBox.Copy();
    void OnOutputPaste(object? sender, RoutedEventArgs e) => OutputBox.Paste();
    void OnOutputSelectAll(object? sender, RoutedEventArgs e) => OutputBox.SelectAll();

    async void OnInputNuancesForSelection(object? sender, RoutedEventArgs e)
    {
        if (GetValidSelection(InputBox, TranslateViewModel.MaxFocusPhraseChars) is not { } phrase) return;
        await SafeUi.Guard(() => OpenWordInsightPopoverAsync(phrase, fromOutput: false));
    }

    async void OnOutputNuancesForSelection(object? sender, RoutedEventArgs e)
    {
        if (GetValidSelection(OutputBox, TranslateViewModel.MaxFocusPhraseChars) is not { } phrase) return;
        await SafeUi.Guard(() => OpenWordInsightPopoverAsync(phrase, fromOutput: true));
    }

    async void OnInputSelectionNuancePillClick(object? sender, RoutedEventArgs e)
    {
        var phrase = GetValidSelection(InputBox, TranslateViewModel.MaxFocusPhraseChars) ?? activeSelectedPhrase;
        if (phrase.Length == 0) return;
        await SafeUi.Guard(() => OpenWordInsightPopoverAsync(phrase, fromOutput: false));
    }

    async void OnOutputSelectionNuancePillClick(object? sender, RoutedEventArgs e)
    {
        var phrase = GetValidSelection(OutputBox, TranslateViewModel.MaxFocusPhraseChars) ?? activeSelectedPhrase;
        if (phrase.Length == 0) return;
        await SafeUi.Guard(() => OpenWordInsightPopoverAsync(phrase, fromOutput: true));
    }

    async void OnInsightsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        CloseWordInsightPopover();
        bringCardIntoViewOnOpen = !vm.InsightsVisible;
        if (vm.InsightsCommand.CanExecute(null))
            await SafeUi.Guard(() => vm.InsightsCommand.ExecuteAsync(null));
    }

    // ---- paste / copy / output edits -------------------------------------

    async void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            await SafeUi.Guard(vm.PasteAsync);
    }

    async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            await SafeUi.Guard(vm.CopyOutputAsync);
    }

    async void OnCopyAlternative(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        await SafeUi.Guard(() => vm.CopyTextAsync(alt.Text));
    }

    async void OnCopyPopoverAlternative(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        await SafeUi.Guard(() => vm.CopyTextAsync(alt.Text));
        if (sender is IconButton btn)
            _ = FlashCopyConfirmedAsync(btn);
    }

    async Task FlashCopyConfirmedAsync(IconButton btn)
    {
        var gen = copyFlashGen.TryGetValue(btn, out var cur) ? cur + 1 : 1;
        copyFlashGen[btn] = gen;
        btn.Icon = Material.Icons.MaterialIconKind.Check;
        btn.Classes.Add("insightSaved");
        btn.Classes.Remove("rowSubAction");
        await Task.Delay(1200);
        if (copyFlashGen.TryGetValue(btn, out var latest) && latest == gen)
        {
            btn.Icon = Material.Icons.MaterialIconKind.ContentCopy;
            btn.Classes.Remove("insightSaved");
            btn.Classes.Add("rowSubAction");
            copyFlashGen.Remove(btn);
        }
    }

    async void OnCopyBackTranslation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm || vm.BackTranslationText.Length == 0) return;
        await SafeUi.Guard(() => vm.CopyTextAsync(vm.BackTranslationText));
    }

    void OnOutputLostFocus(object? sender, RoutedEventArgs e)
    {
        RefreshSelectionPillVisibility();
        if (DataContext is TranslateViewModel vm)
            vm.CommitOutputEdit();
    }

    void OnApplyAlternative(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        if (vm.ApplyAlternative(alt.Text))
            OutputBox.CaretIndex = OutputBox.Text?.Length ?? 0;
    }

    // ---- word insights actions (card & inline popover) -------------------

    void OnLocateInsightInSource(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        var vm = DataContext as TranslateViewModel;
        var insight = FindInsightContext(control) ?? vm?.PopoverInsight;
        if (insight is null) return;
        var text = InputBox.Text ?? "";
        if (!InsightMatcher.TryFindSourceSpan(text, insight, out var start, out var length))
        {
            if (vm is not null) vm.Status = Loc.T("VM_Translate_PhraseNotFoundInText", insight.Word);
            return;
        }
        CloseWordInsightPopover();
        suppressSelectionPill = true;
        HideSelectionPills();
        ScrollSpanIntoView(InputBox, InputScroll, start, length);
        InputBox.Focus();
        InputBox.CaretIndex = start + length;
        InputBox.SelectionStart = start;
        InputBox.SelectionEnd = start + length;
    }

    void OnLocateInsightInOutput(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        var vm = DataContext as TranslateViewModel;
        var insight = FindInsightContext(control) ?? vm?.PopoverInsight;
        if (insight is null) return;
        var text = OutputBox.Text ?? "";
        var places = InsightTracker.FindPlaces(text, insight);
        if (places.Count == 0)
        {
            if (vm is not null) vm.Status = Loc.T("VM_Translate_PhraseNotFoundInText", insight.Current);
            return;
        }
        var length = insight.Current.Trim().Length;
        var isKnown = InsightTracker.TryFindTarget(text, insight, 0, 0, out var start);
        if (!isKnown) start = places[0];
        CloseWordInsightPopover();
        suppressSelectionPill = true;
        HideSelectionPills();
        ScrollSpanIntoView(OutputBox, OutputScroll, start, length);
        OutputBox.Focus();
        OutputBox.CaretIndex = start + length;
        // Selecting one of several identical words would make it the one to replace.
        OutputBox.SelectionStart = isKnown ? start : start + length;
        OutputBox.SelectionEnd = start + length;
    }

    async void OnApplyInsightVariant(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(() => ApplyVariantFromControlAsync(sender as Control, fromPopover: false));

    async void OnApplyPopoverVariant(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(() => ApplyVariantFromControlAsync(sender as Control, fromPopover: true));

    internal async Task ApplyVariantFromControlAsync(Control? control, bool fromPopover)
    {
        if (control is not { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        var insight = FindInsightContext(control) ?? (DataContext as TranslateViewModel)?.PopoverInsight;
        var shiftFlip = lastPointerShift;
        lastPointerShift = false;
        await ApplyVariantDirectAsync(insight, alt, fromPopover, shiftFlip);
    }

    async Task ApplyVariantDirectAsync(WordInsight? insight, Alternative alt, bool fromPopover, bool shiftFlip)
    {
        if (DataContext is not TranslateViewModel vm) return;
        var preferAi = shiftFlip ? !vm.UseSmartInsightApply : vm.UseSmartInsightApply;
        if (preferAi && vm.HasProvider)
        {
            if (fromPopover) EnsurePopoverKeyboardFocus();
            await vm.ApplyInsightVariantAsync(insight, alt.Text, useAiOverride: true, fromPopover: fromPopover,
                OutputBox.SelectionStart, OutputBox.SelectionEnd);
            if (fromPopover)
            {
                RepositionWordInsightPopup();
                EnsurePopoverKeyboardFocus();
            }
            return;
        }

        var caret = vm.ApplyInsightVariant(insight, alt.Text, OutputBox.SelectionStart, OutputBox.SelectionEnd, fromPopover);
        if (caret < 0) return;
        if (fromPopover && popoverAnchorFromOutput && insight?.OutputStart is { } start)
        {
            popoverAnchorStart = start;
            popoverAnchorEnd = caret;
        }
        SetOutputCaret(caret);
        if (fromPopover)
            RepositionWordInsightPopup();
        else
            OutputBox.Focus();
    }

    async void OnRevertInsightWord(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control control) return;
        var insight = FindInsightContext(control) ?? vm.PopoverInsight;
        if (insight is null) return;
        var shiftFlip = lastPointerShift;
        lastPointerShift = false;
        var useAi = shiftFlip ? !vm.UseSmartInsightApply : vm.UseSmartInsightApply;
        var fromPopover = WordInsightPopup.IsOpen;
        await SafeUi.Guard(async () =>
        {
            if (fromPopover) EnsurePopoverKeyboardFocus();
            var reverted = await vm.RevertInsightWordAsync(insight, useAi, fromPopover, OutputBox.SelectionStart, OutputBox.SelectionEnd);
            if (fromPopover)
            {
                if (reverted) UpdatePopoverAnchorAfterRevert(insight);
                RepositionWordInsightPopup();
                EnsurePopoverKeyboardFocus();
            }
        });
    }

    void UpdatePopoverAnchorAfterRevert(WordInsight insight)
    {
        if (!popoverAnchorFromOutput) return;
        var text = OutputBox.Text ?? "";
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

    void OnSaveInsightToGlossary(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative alt } control) return;
        var insight = FindInsightContext(control) ?? vm.PopoverInsight;
        vm.SaveInsightToGlossary(insight, alt);
        if (WordInsightPopup.IsOpen) EnsurePopoverKeyboardFocus();
    }

    void OnSaveInsightDoNotTranslate(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control control) return;
        var insight = FindInsightContext(control) ?? vm.PopoverInsight;
        vm.SaveInsightDoNotTranslate(insight);
        if (WordInsightPopup.IsOpen) EnsurePopoverKeyboardFocus();
    }

    void OnInspectInsightInPopover(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control || FindInsightContext(control) is not { } insight) return;
        InspectInsightInPopover(insight);
    }

    void OnOverviewRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: WordInsight insight } && !ReferenceEquals(hoveredOverviewInsight, insight))
        {
            hoveredOverviewInsight = insight;
            ScheduleInsightUnderlinesRefresh();
        }
    }

    void OnOverviewRowPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: WordInsight insight } && ReferenceEquals(hoveredOverviewInsight, insight))
        {
            hoveredOverviewInsight = null;
            ScheduleInsightUnderlinesRefresh();
        }
    }

    void OnOverviewRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: WordInsight insight }) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual v &&
            (v.FindAncestorOfType<Button>(includeSelf: true) is not null ||
             v.FindAncestorOfType<ToggleButton>(includeSelf: true) is not null))
            return;
        e.Handled = true;
        InspectInsightInPopover(insight);
    }

    void OnOutputBoxPointerMoved(object? sender, PointerEventArgs e)
    {
        isCtrlPressed = ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers);
        if (isPointerSelecting ||
            e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed ||
            OutputBox.ContextFlyout?.IsOpen == true)
        {
            ClearOutputUnderlineHover();
            return;
        }
        if (attachedVm?.InsightPick is not null)
        {
            OutputBox.Cursor = OutputInsightUnderlines.HitTestMark(e.GetPosition(OutputInsightUnderlines)) is not null ? HandCursor : null;
            return;
        }
        if (OutputInsightUnderlines.TryHitTest(e.GetPosition(OutputInsightUnderlines), out var hit) && hit is not null)
        {
            SetHoveredOutputUnderline(hit);
        }
        else
        {
            ClearOutputUnderlineHover();
        }
    }

    internal void SetHoveredOutputUnderline(WordInsight? hit)
    {
        if (ReferenceEquals(hoveredOutputUnderlineInsight, hit))
        {
            ToolTip.SetTip(OutputBox, hit is not null && !WordInsightPopup.IsOpen ? FormatUnderlineTip(hit) : null);
            UpdateOutputUnderlineCursor();
            return;
        }
        hoveredOutputUnderlineInsight = hit;
        underlineTipTimer.Stop();
        ToolTip.SetIsOpen(OutputBox, false);
        ToolTip.SetTip(OutputBox, hit is not null && !WordInsightPopup.IsOpen ? FormatUnderlineTip(hit) : null);
        if (hit is not null && !WordInsightPopup.IsOpen && !isPointerSelecting && OutputBox.ContextFlyout?.IsOpen != true)
            underlineTipTimer.Start();
        UpdateOutputUnderlineCursor();
        ScheduleInsightUnderlinesRefresh();
    }

    void ClearOutputUnderlineHover(bool resetCtrl = false)
    {
        underlineTipTimer.Stop();
        if (resetCtrl) isCtrlPressed = false;
        if (hoveredOutputUnderlineInsight is null)
        {
            UpdateOutputUnderlineCursor();
            return;
        }
        hoveredOutputUnderlineInsight = null;
        ToolTip.SetIsOpen(OutputBox, false);
        ToolTip.SetTip(OutputBox, null);
        UpdateOutputUnderlineCursor();
        ScheduleInsightUnderlinesRefresh();
    }

    void UpdateOutputUnderlineCursor()
    {
        OutputBox.Cursor = hoveredOutputUnderlineInsight is not null && isCtrlPressed ? HandCursor : null;
    }

    internal static string FormatUnderlineTip(WordInsight insight)
    {
        if (insight.CanRevertWord)
            return Loc.T("Workspace_UnderlineAppliedTip", insight.Original.Trim());

        var previews = new List<string>(3);
        foreach (var alt in insight.Alternatives)
        {
            if (alt is null || string.IsNullOrWhiteSpace(alt.Text)) continue;
            var t = alt.Text.Trim();
            if (t.Length > 28) t = t[..27] + "…";
            previews.Add(t);
            if (previews.Count == 3) break;
        }

        if (previews.Count > 0)
            return Loc.T("Workspace_UnderlineAvailablePreviewTip", insight.Word.Trim(), string.Join(" · ", previews));

        return Loc.T("Workspace_UnderlineAvailableTip", insight.Word.Trim());
    }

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
        if (attachedVm is not { } vm || vm.IsBusy || vm.IsStale || vm.Insights.Count == 0)
        {
            OutputInsightUnderlines.SetMarks(null);
            InputInsightUnderlines.SetMarks(null);
            ClearOutputUnderlineHover();
            return;
        }

        var pick = vm.InsightPick;
        var activeInsight = pick?.Insight
                            ?? (WordInsightPopup.IsOpen ? vm.PopoverInsight : null)
                            ?? hoveredOverviewInsight
                            ?? hoveredOutputUnderlineInsight;
        var outputText = OutputBox.Text ?? "";
        var outputMarks = new List<InsightMark>(vm.Insights.Count);
        var usedSpans = new List<(int Start, int End)>(vm.Insights.Count);

        void TryAddOutputMark(WordInsight insight, InsightMarkKind kind)
        {
            var length = insight.Current.Trim().Length;
            foreach (var start in pick?.Places ?? InsightTracker.FindShownPlaces(outputText, insight))
            {
                var end = start + length;
                if (usedSpans.Exists(span => start < span.End && end > span.Start)) continue;
                if (!InsightUnderlineLayer.TryGetLineRects(OutputBox, start, length, OutputInsightUnderlines, out var rects))
                    continue;
                usedSpans.Add((start, end));
                outputMarks.Add(new InsightMark(rects, kind, insight, start));
            }
        }

        // Priority order: Active > Applied > Available so overlapping phrases keep the strongest indicator.
        if (activeInsight is not null)
            TryAddOutputMark(activeInsight, InsightMarkKind.Active);

        // While the user chooses a word, only the words to choose from are marked.
        var others = pick is null ? vm.Insights : [];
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

        OutputInsightUnderlines.SetMarks(outputMarks);

        if (activeInsight is not null &&
            InsightMatcher.TryFindSourceSpan(InputBox.Text ?? "", activeInsight, out var srcStart, out var srcLen) &&
            InsightUnderlineLayer.TryGetLineRects(InputBox, srcStart, srcLen, InputInsightUnderlines, out var srcRects))
        {
            InputInsightUnderlines.SetMarks([new InsightMark(srcRects, InsightMarkKind.Active, activeInsight)]);
        }
        else
        {
            InputInsightUnderlines.SetMarks(null);
        }
    }

    async void OnPopoverSteeringClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm || vm.PopoverInsight is not { } insight) return;
        var steering = ParseSteering((sender as Control)?.Tag as string);
        await SafeUi.Guard(async () =>
        {
            EnsurePopoverKeyboardFocus();
            var added = await vm.MoreInsightVariantsAsync(insight, steering, fromPopover: true);
            if (WordInsightPopup.IsOpen)
                EnsurePopoverKeyboardFocus();
            if (added > 0 && WordInsightPopup.IsOpen)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (WordInsightPopup.IsOpen && WordInsightPopoverRoot.FindDescendantOfType<ScrollViewer>() is { } scroll)
                        scroll.ScrollToEnd();
                }, DispatcherPriority.Loaded);
            }
        });
    }

    void OnShowPopoverInCard(object? sender, RoutedEventArgs e)
    {
        CloseWordInsightPopover();
        if (DataContext is not TranslateViewModel vm) return;
        if (vm.Insights.Count > 0)
        {
            bringCardIntoViewOnOpen = true;
            vm.InsightsVisible = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (InsightsPanel.IsVisible) InsightsPanel.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    static InsightSteering ParseSteering(string? tag) => tag switch
    {
        "Formal" => InsightSteering.Formal,
        "Casual" => InsightSteering.Casual,
        "Shorter" => InsightSteering.Shorter,
        _ => InsightSteering.None,
    };

    static WordInsight? FindInsightContext(Control control)
    {
        if (control.DataContext is WordInsight self)
            return self;
        for (var cur = control.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is StyledElement { DataContext: WordInsight insight })
                return insight;
        }
        return null;
    }

    async void OnExportSound(object? sender, RoutedEventArgs e) => await SafeUi.Guard(ExportSoundAsync);

    async Task ExportSoundAsync()
    {
        if (isExportingSound) return;
        if (DataContext is not TranslateViewModel vm) return;
        if (TopLevel.GetTopLevel(this)?.StorageProvider is null) return;
        isExportingSound = true;
        try
        {
            var clip = await vm.Speak.ClipForExportAsync();
            if (clip is null) return;
            var (audio, mime) = clip.Value;
            var normalizedMime = (mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
            var ext = normalizedMime switch
            {
                "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
                "audio/aiff" or "audio/x-aiff" => ".aiff",
                "audio/ogg" or "audio/opus" => ".ogg",
                "audio/flac" => ".flac",
                "audio/webm" => ".webm",
                "audio/mp4" or "audio/m4a" or "audio/aac" => ".m4a",
                "audio/mpeg" or "audio/mp3" => ".mp3",
                _ => ".mp3",
            };
            if (TopLevel.GetTopLevel(this) is not { StorageProvider: { } storage })
                return;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Workspace_SaveAudioTitle"),
                SuggestedFileName = "translation" + ext,
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(Loc.T("Workspace_AudioFileType")) { Patterns = ["*" + ext] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(audio);
            vm.Status = Loc.T("Workspace_AudioSaved", file.Name);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            Log.Warn("saving the audio file failed", ex);
            if (TopLevel.GetTopLevel(this) is not null)
            {
                vm.Status = ex.Message;
                vm.IsError = true;
            }
        }
        finally
        {
            isExportingSound = false;
        }
    }
}
