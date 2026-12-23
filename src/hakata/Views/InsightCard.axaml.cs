using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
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
using Hakata.ViewModels;

namespace Hakata.Views;

/// <summary>A text box whose words the card can be opened for, with what scrolls and underlines it.</summary>
internal sealed record InsightCardPane(TextBox Box, ScrollViewer Scroll, InsightUnderlineLayer Underlines);

/// <summary>The popover with the variants of one word, together with the underlines, hover and preview that belong to it.
/// The main window and Quick Translate show the same one.</summary>
public partial class InsightCard : UserControl
{
    Control host = null!;
    InsightCardPane output = null!;
    InsightCardPane? input;
    TextBox outputPreview = null!;
    IInsightCardModel? model;
    readonly List<WordInsight> subscribedInsights = [];
    bool restoreFocusOnClose;
    /// <summary>The text box the user worked in before the card took the focus.</summary>
    TextBox? focusBeforeCard;
    bool isOpeningPhrase;
    /// <summary>Tells after a request whether the card is still the one that asked.</summary>
    int openCount;
    int popoverKbIndex = -1;
    MenuFlyout? openMenu;

    /// <summary>Extra conditions of the window for opening the card by hover.</summary>
    internal Func<bool>? CanHover { get; set; }

    /// <summary>Gets the focus when the card closes and the user did not come from a text box; the translation by default.</summary>
    internal InputElement? DefaultFocus { get; set; }

    /// <summary>For a window that is too low to have room for the card.</summary>
    internal bool CanBeDraggedBelowWindow { get; set; }

    /// <summary>Repeats the request that the card shows the failure of.</summary>
    internal Func<Task>? Retry { get; set; }

    internal event Action? OverviewRequested;
    internal event Action? RefreshRequested;
    internal event Action? OpenChanged;
    internal event Action? PointerLeft;

    /// <summary>Raised before a card opened on purpose is placed, so that the window can change its layout first.</summary>
    internal event Action? PinnedOpening;

    internal bool IsOpen => WordInsightPopup.IsOpen;

    /// <summary>False while the card is closed or only opened by hover.</summary>
    internal bool IsPinned => IsOpen && !isHoverCard;
    internal bool IsMenuOpen => openMenu is not null;
    IInputElement? FocusedElement => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
    internal bool HasKeyboardFocus => WordInsightPopoverRoot.IsKeyboardFocusWithin;

    public InsightCard()
    {
        InitializeComponent();
        InitializeHover();
        DataContextChanged += (_, _) => SyncModelSubscription();
        AttachedToVisualTree += (_, _) => SyncModelSubscription();
        DetachedFromVisualTree += (_, _) => Detach();
        WordInsightPopup.Opened += OnPopupOpened;
        WordInsightPopup.Closed += OnPopupClosed;
        WordInsightPopoverRoot.PropertyChanged += (_, e) =>
        {
            // The user has gone to work elsewhere, where a preview would hide the real text.
            if (e.Property == IsKeyboardFocusWithinProperty && !HasKeyboardFocus)
                ClearPopoverKeyboardSelection();
        };
    }
    internal void Attach(Control host, InsightCardPane output, TextBox outputPreview, InsightCardPane? input)
    {
        this.host = host;
        this.output = output;
        this.outputPreview = outputPreview;
        this.input = input;
        AttachToText();
        host.SizeChanged += (_, _) =>
        {
            UpdatePopoverMaxWidth();
            RepositionWordInsightPopup();
            ScheduleInsightUnderlinesRefresh();
        };
    }

    internal void Detach()
    {
        openTimer.Stop();
        Close();
        DetachModelSubscription();
    }

    void SyncModelSubscription()
    {
        var next = DataContext as IInsightCardModel;
        if (ReferenceEquals(model, next)) return;
        DetachModelSubscription();
        model = next;
        if (model is not null)
            model.PropertyChanged += OnModelPropertyChanged;
        SyncInsightItemSubscriptions();
        ScheduleInsightUnderlinesRefresh();
    }

    void DetachModelSubscription()
    {
        if (model is null) return;
        model.IsPopoverOpen = false;
        model.PropertyChanged -= OnModelPropertyChanged;
        model = null;
        ClearInsightItemSubscriptions();
        HoveredOverviewInsight = null;
        ClearPointedMark();
        ScheduleInsightUnderlinesRefresh();
    }

    void SyncInsightItemSubscriptions()
    {
        ClearInsightItemSubscriptions();
        if (model is null) return;
        foreach (var item in model.Insights)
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

    void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (model is null) return;
        if (e.PropertyName == nameof(IInsightCardModel.Insights))
        {
            SyncInsightItemSubscriptions();
            HoveredOverviewInsight = null;
            ClearPointedMark();
        }
        else if (e.PropertyName == nameof(IInsightCardModel.InsightPick))
        {
            if (model.InsightPick is { } pick) ShowInsightPick(pick);
            UpdateOutputUnderlineCursor();
        }

        if (IsOpen)
        {
            if (!model.CanShowInsights)
            {
                Close();
            }
            else if (e.PropertyName == nameof(IInsightCardModel.PopoverInsight))
            {
                ClearPopoverKeyboardSelection();
                RepositionWordInsightPopup();
            }
            else if (e.PropertyName is nameof(IInsightCardModel.HasPopoverInsight)
                     or nameof(IInsightCardModel.PopoverBusy)
                     or nameof(IInsightCardModel.HasPopoverStatus) && HasNothingToShow())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsOpen && HasNothingToShow())
                        Close();
                }, DispatcherPriority.Background);
            }
            UpdateCloseTimer();
            UpdatePreview();
        }
        ScheduleInsightUnderlinesRefresh();
    }

    bool HasNothingToShow() => model is { HasPopoverInsight: false, PopoverBusy: false, HasPopoverStatus: false };

    // ---- opening and closing ----------------------------------------------

    /// <summary>Opens the card for a loaded word under its place in the translation (or the source), at 0 extra tokens.
    /// <paramref name="outputStart"/> is the word the user pointed at, if any.</summary>
    internal void InspectInsightInPopover(WordInsight insight, int? outputStart = null)
    {
        if (model is not { CanShowInsights: true }) return;
        Close();
        if (outputStart is not null) insight.OutputStart = outputStart;
        model.SelectPopoverInsight(insight);
        var (fromOutput, start, end) = FindAnchor(insight);
        Show(fromOutput, start, end, byHover: false);
    }

    /// <summary>Opens the card for what the model shows now. Nothing happens when the card is already open.</summary>
    internal void OpenForModel()
    {
        if (IsOpen || isOpeningPhrase || model is null) return;
        var (fromOutput, start, end) = FindAnchor(model.PopoverInsight);
        Show(fromOutput, start, end, byHover: false);
    }

    /// <summary>Opens the card under a phrase that has to be looked up first.</summary>
    internal async Task OpenForPhraseAsync(bool fromOutput, int start, int end, Func<Task> lookup)
    {
        Retry = () => OpenForPhraseAsync(fromOutput, start, end, lookup);
        Close();

        // Start lookup first so synchronous cache hit / busy state / rejection settles BEFORE opening,
        // eliminating a 1-frame flash of a previous word and preventing empty popovers on secret blocks.
        isOpeningPhrase = true; // the window may ask to open the card as soon as the lookup starts
        var lookupTask = lookup();
        isOpeningPhrase = false;
        if (model is not null && !HasNothingToShow())
            Show(fromOutput, start, end, byHover: false);
        await lookupTask;
    }

    internal bool TryCloseWordInsightPopover()
    {
        if (!IsOpen) return false;
        if (openMenu is not null)
            openMenu.Hide(); // Escape closes the menu before the card
        else
            Close(restoreFocus: HasKeyboardFocus);
        return true;
    }

    internal void Close(bool restoreFocus = false)
    {
        if (IsOpen)
        {
            restoreFocusOnClose = restoreFocus;
            WordInsightPopup.IsOpen = false;
        }
    }

    void OnCloseClick(object? sender, RoutedEventArgs e) => Close(restoreFocus: HasKeyboardFocus);

    void OnPopupOpened(object? sender, EventArgs e)
    {
        openCount++;
        if (model is not null) model.IsPopoverOpen = true;
        isCtrlPressed = false;
        UpdateOutputUnderlineCursor();
        openTimer.Stop();
        ClearPopoverKeyboardSelection();
        ScheduleInsightUnderlinesRefresh();
        OpenChanged?.Invoke();
        if (isHoverCard) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsOpen)
                WordInsightPopoverRoot.Focus();
        }, DispatcherPriority.Input);
    }

    void OnPopupClosed(object? sender, EventArgs e)
    {
        var shouldRestoreFocus = restoreFocusOnClose;
        restoreFocusOnClose = false;
        isHoverCard = false;
        closeTimer.Stop();
        openMenu?.Hide();
        openMenu = null;
        isPointerOverCard = false;
        isPositionHeld = false;
        EndPopoverDrag(null);
        popoverDraggedPosition = null;
        ClearPopoverKeyboardSelection();
        if (model is not null)
        {
            model.IsPopoverOpen = false;
            // The word was pointed at for this popover only; a later click in the overview card means no particular word.
            if (model.PopoverInsight is { CanRevertWord: false } untouched)
                untouched.OutputStart = null;
            if (model.PopoverBusy)
                model.CancelPopoverInsights();
        }
        ScheduleInsightUnderlinesRefresh();
        OpenChanged?.Invoke();
        if (shouldRestoreFocus)
        {
            var target = focusBeforeCard ?? DefaultFocus ?? AnchorPane.Box;
            var focusAfterClosing = FocusedElement;            Dispatcher.UIThread.Post(() =>
            {
                // The click that closed the card may have put the focus elsewhere already.
                if (!IsOpen && FocusedElement == focusAfterClosing && TopLevel.GetTopLevel(this) is Window { IsActive: true })
                    target.Focus();
            }, DispatcherPriority.Input);
        }
    }

    // ---- keyboard ----------------------------------------------------------

    internal bool HandlePopoverKeyDown(Key key, KeyModifiers modifiers, bool fromPopoverFocus, object? source = null)
    {
        if (!IsOpen) return false;
        if (key == Key.Escape)
            return TryCloseWordInsightPopover();
        if (openMenu is not null) return false; // the other keys move around the menu

        var hasAlt = modifiers.HasFlag(KeyModifiers.Alt);
        var hasCtrl = modifiers.HasFlag(KeyModifiers.Control);
        var hasPrimary = ShortcutPlatform.HasPrimaryModifier(modifiers);
        var hasShift = modifiers.HasFlag(KeyModifiers.Shift);

        // Never hijack non-primary OS modifier combos or European AltGr (Ctrl+Alt).
        if (ShortcutPlatform.HasDisallowedExtraModifiers(modifiers) || (hasCtrl && hasAlt))
            return false;

        if (key == Key.I && hasPrimary && !hasShift && !hasAlt)
        {
            if (isHoverCard)
            {
                Close(); // the window then does what it does without a card
                return false;
            }
            if (OverviewRequested is not null && model is { Insights.Count: > 1 })
            {
                Close();
                OverviewRequested();
            }
            else
            {
                Close(restoreFocus: fromPopoverFocus);
            }
            return true;
        }

        if (model is not { PopoverInsight: { } insight })
            return false;

        if (!fromPopoverFocus && !hasAlt)
            return false;

        if (key is Key.Left or Key.Right && !hasPrimary)
            return StepPopoverInsightBy(key == Key.Right ? 1 : -1);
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
        if (key == Key.Enter && !hasPrimary && model.CanApplyInsight)
        {
            // Never hijack Enter when the user tabbed to another popover control (more, menu, close, revert).
            if (IsNonVariantPopoverButtonFocused(source))
                return false;
            var focusedVariant = FindFocusedVariantAlternative(source);
            var idx = popoverKbIndex >= 0 && popoverKbIndex < insight.Alternatives.Count ? popoverKbIndex : 0;
            var chosen = focusedVariant
                ?? (idx < insight.Alternatives.Count ? insight.Alternatives[idx] : null);
            if (chosen is { Text.Length: > 0 })
            {
                _ = SafeUi.Guard(() => ApplyVariantAsync(insight, chosen));
                return true;
            }
        }
        if (key == Key.Back && !hasPrimary && !hasShift && insight.CanRevertWord && model.CanApplyInsight)
        {
            _ = SafeUi.Guard(() => RevertWordAsync(insight));
            return true;
        }

        var digit = key switch
        {
            >= Key.D1 and <= Key.D9 => key - Key.D1,
            >= Key.NumPad1 and <= Key.NumPad9 => key - Key.NumPad1,
            _ => -1,
        };
        if (digit >= 0 && !hasPrimary && digit < insight.Alternatives.Count && model.CanApplyInsight &&
            insight.Alternatives[digit] is { Text.Length: > 0 } quickAlt)
        {
            SetPopoverKeyboardSelection(digit);
            _ = SafeUi.Guard(() => ApplyVariantAsync(insight, quickAlt));
            return true;
        }

        return false;
    }

    /// <summary>Shows the previous or next loaded word.</summary>
    internal bool StepPopoverInsightBy(int delta)
    {
        if (model is not { PopoverInsight: { } shown, PopoverBusy: false } || model.Insights.Count <= 1) return false;
        var index = model.Insights.IndexOf(shown);
        if (index < 0) return false;

        Pin();
        isPositionHeld = false;
        ArmSuppressScrollClose(); // the next word may be outside the visible text
        var next = model.Insights[(index + delta + model.Insights.Count) % model.Insights.Count];
        model.SelectPopoverInsight(next);
        (popoverAnchorFromOutput, popoverAnchorStart, popoverAnchorEnd) = FindAnchor(next);
        ScrollSpanIntoView(AnchorPane.Box, AnchorPane.Scroll, popoverAnchorStart, popoverAnchorEnd - popoverAnchorStart);
        RepositionWordInsightPopup();
        return true;
    }

    Visual? FocusedVisual(object? source) =>
        source as Visual ?? TopLevel.GetTopLevel(WordInsightPopoverRoot)?.FocusManager?.GetFocusedElement() as Visual;

    bool IsNonVariantPopoverButtonFocused(object? source)
    {
        var focused = FocusedVisual(source);
        if (focused is null) return false;
        if (focused.FindAncestorOfType<ToggleButton>(includeSelf: true) is not null)
            return true;
        if (focused.FindAncestorOfType<Button>(includeSelf: true) is { } btn)
            return !btn.Classes.Contains("insightVariantApply");
        return false;
    }

    Alternative? FindFocusedVariantAlternative(object? source)
    {
        if (FocusedVisual(source)?.FindAncestorOfType<Button>(includeSelf: true) is { } btn &&
            btn.Classes.Contains("insightVariantApply") &&
            btn.DataContext is Alternative { Text.Length: > 0 } alt)
            return alt;
        return null;
    }

    /// <param name="keepFocus">False when the focus stays where it is: a card opened by hover did not take it.</param>
    void EnsurePopoverKeyboardFocus(bool keepFocus = true)
    {
        if (!IsOpen || !keepFocus) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Not when the user has gone on in a text box during a request.
            if (IsOpen && !HasKeyboardFocus && FocusedElement is not TextBox)
                WordInsightPopoverRoot.Focus();
        }, DispatcherPriority.Input);
    }

    // ---- the highlighted variant ------------------------------------------

    int IndexOfVariant(object? variant)
    {
        if (model?.PopoverInsight is not { } insight) return -1;
        for (var i = 0; i < insight.Alternatives.Count; i++)
        {
            if (ReferenceEquals(insight.Alternatives[i], variant))
                return i;
        }
        return -1;
    }

    void OnVariantGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Button button && IndexOfVariant(button.DataContext) is var index and >= 0)
            SetPopoverKeyboardSelection(index, scrollIntoView: false);
    }

    // PointerEntered also fires when the rows move under a mouse that stays still.
    void OnVariantPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is Control row && IndexOfVariant(row.DataContext) is var index and >= 0 && index != popoverKbIndex)
            SetPopoverKeyboardSelection(index, scrollIntoView: false);
    }

    void OnVariantsPointerExited(object? sender, PointerEventArgs e) => ClearPopoverKeyboardSelection();

    void ClearPopoverKeyboardSelection()
    {
        popoverKbIndex = -1;
        if (model?.PopoverInsight is { } active)
            foreach (var a in active.Alternatives)
                if (a is not null) a.IsKeyboardSelected = false;
        if (model is not null)
            foreach (var item in model.Insights)
                if (item is not null)
                    foreach (var a in item.Alternatives)
                        if (a is not null) a.IsKeyboardSelected = false;
        UpdatePreview();
    }

    void MovePopoverKeyboardSelection(int delta)
    {
        if (model?.PopoverInsight is not { Alternatives.Count: > 0 } insight) return;
        var count = insight.Alternatives.Count;
        var next = popoverKbIndex < 0
            ? (delta > 0 ? 0 : count - 1)
            : ((popoverKbIndex + delta) % count + count) % count;
        SetPopoverKeyboardSelection(next);
        // If focus was sitting on another popover control (e.g. More or the menu), return focus
        // to the popover root so pressing Enter applies the highlighted variant instead of re-clicking that button.
        if (IsNonVariantPopoverButtonFocused(null))
            WordInsightPopoverRoot.Focus();
    }

    void SetPopoverKeyboardSelection(int index, bool scrollIntoView = true)
    {
        if (model?.PopoverInsight is not { Alternatives.Count: > 0 } insight) return;
        popoverKbIndex = Math.Clamp(index, 0, insight.Alternatives.Count - 1);
        for (var i = 0; i < insight.Alternatives.Count; i++)
        {
            if (insight.Alternatives[i] is { } alt)
                alt.IsKeyboardSelected = i == popoverKbIndex;
        }
        if (scrollIntoView)
            ScrollPopoverSelectedVariantIntoView(popoverKbIndex);
        UpdatePreview();
    }

    void ScrollPopoverSelectedVariantIntoView(int index)
    {
        if (index < 0 || !IsOpen) return;
        var list = WordInsightPopoverRoot.FindDescendantOfType<ItemsControl>();
        if (list?.ContainerFromIndex(index) is Control container)
            container.BringIntoView();
    }

    // ---- actions ------------------------------------------------------------

    /// <summary>The selection of the translation says which of identical words is meant, unless the word is already
    /// known.</summary>
    (int Start, int End) SelectionFor(WordInsight insight) =>
        insight.OutputStart is null ? (output.Box.SelectionStart, output.Box.SelectionEnd) : (0, 0);

    async void OnVariantClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        if (model?.PopoverInsight is not { } insight) return;
        await SafeUi.Guard(() => ApplyVariantAsync(insight, alt));
    }

    async Task ApplyVariantAsync(WordInsight insight, Alternative alt)
    {
        if (model is null) return;
        var keepFocus = !isHoverCard || HasKeyboardFocus;
        var (selectionStart, selectionEnd) = SelectionFor(insight);
        isPositionHeld = isPointerOverCard; // it must not jump away from under the mouse
        EnsurePopoverKeyboardFocus(keepFocus);
        var applied = await model.ApplyInsightVariantAsync(
            insight, alt.Text, useAi: false, fromPopover: true, selectionStart, selectionEnd);
        if (applied && insight.OutputStart is { } start)
        {
            var caret = start + insight.Current.Trim().Length;
            if (popoverAnchorFromOutput)
                (popoverAnchorStart, popoverAnchorEnd) = (start, caret);
            SetCaret(output.Box, caret);
        }
        RepositionWordInsightPopup();
        EnsurePopoverKeyboardFocus(keepFocus);
    }

    async void OnRevertClick(object? sender, RoutedEventArgs e)
    {
        if (model?.PopoverInsight is not { } insight) return;
        await SafeUi.Guard(() => RevertWordAsync(insight));
    }

    async Task RevertWordAsync(WordInsight insight)
    {
        if (model is null) return;
        var keepFocus = !isHoverCard || HasKeyboardFocus;
        var (selectionStart, selectionEnd) = SelectionFor(insight);
        isPositionHeld = isPointerOverCard;
        EnsurePopoverKeyboardFocus(keepFocus);
        if (await model.RevertInsightWordAsync(insight, fromPopover: true, selectionStart, selectionEnd))
        {
            UpdatePopoverAnchorAfterRevert(insight);
            ClearPopoverKeyboardSelection();
        }
        RepositionWordInsightPopup();
        EnsurePopoverKeyboardFocus(keepFocus);
    }

    async void OnMoreClick(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(() => AskMoreVariantsAsync(InsightSteering.None));

    async Task AskMoreVariantsAsync(InsightSteering steering)
    {
        if (model?.PopoverInsight is not { } insight) return;
        Pin();
        EnsurePopoverKeyboardFocus();
        var asking = openCount;
        var added = await model.MoreInsightVariantsAsync(insight, steering, fromPopover: true);
        if (asking != openCount) return;
        EnsurePopoverKeyboardFocus();
        if (added > 0 && IsOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsOpen && WordInsightPopoverRoot.FindDescendantOfType<ScrollViewer>() is { } scroll)
                    scroll.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        }
    }

    async Task AdjustPhraseAsync(WordInsight insight)
    {
        if (model is null) return;
        Pin();
        EnsurePopoverKeyboardFocus();
        await model.AdjustPhraseAsync(insight, fromPopover: true);
        RepositionWordInsightPopup();
        EnsurePopoverKeyboardFocus();
    }

    async void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        if (Retry is not { } retry) return;
        var retrying = SafeUi.Guard(retry);
        var asking = openCount; // only now: the retry itself opens the card again
        await retrying;
        if (asking == openCount) EnsurePopoverKeyboardFocus();
    }

    // ---- the «⋯» menu -------------------------------------------------------

    void OnMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || model?.PopoverInsight is not { } insight) return;
        openMenu = menu;
        UpdateCloseTimer();

        var glossary = new MenuItem { Header = Loc.T("Workspace_SaveToGlossaryName") };
        var copy = new MenuItem { Header = Loc.T("Workspace_ContextCopy") };
        foreach (var alt in insight.Alternatives)
        {
            if (alt is not { Text.Length: > 0 }) continue;
            // A TextBlock, because an underscore in a plain string header marks an access key.
            var save = MenuAction(new TextBlock { Text = alt.Text }, () => model?.SaveInsightToGlossary(insight, alt));
            save.ToggleType = MenuItemToggleType.CheckBox;
            save.IsChecked = alt.IsInGlossary;
            glossary.Items.Add(save);
            copy.Items.Add(MenuAction(new TextBlock { Text = alt.Text },
                () => _ = SafeUi.Guard(() => model?.CopyTextAsync(alt.Text) ?? Task.CompletedTask)));
        }
        var keep = MenuAction(Loc.T("Workspace_KeepUntranslatedName"), () => model?.SaveInsightDoNotTranslate(insight));
        keep.ToggleType = MenuItemToggleType.CheckBox;
        keep.IsChecked = insight.IsDoNotTranslate;
        var adjust = MenuAction(Loc.T("Workspace_AdjustPhrase"), () => _ = SafeUi.Guard(() => AdjustPhraseAsync(insight)));
        adjust.IsEnabled = insight is { CanRevertWord: true, IsMissing: false } && model is { CanApplyInsight: true, HasProvider: true };

        menu.Items.Clear();
        menu.Items.Add(glossary);
        menu.Items.Add(copy);
        menu.Items.Add(keep);
        menu.Items.Add(new Separator());
        menu.Items.Add(SteeringAction("Workspace_SteeringFormal", InsightSteering.Formal));
        menu.Items.Add(SteeringAction("Workspace_SteeringCasual", InsightSteering.Casual));
        menu.Items.Add(SteeringAction("Workspace_SteeringShorter", InsightSteering.Shorter));
        menu.Items.Add(adjust);

        if (OverviewRequested is not null && model.Insights.Count > 1)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuAction(Loc.T("Workspace_AllNuancesCount", model.Insights.Count), () =>
            {
                Close();
                OverviewRequested?.Invoke();
            }));
        }
        else if (RefreshRequested is not null)
        {
            menu.Items.Add(new Separator());
            var refresh = MenuAction(Loc.T("Workspace_RefreshInsightsName"), () => RefreshRequested?.Invoke());
            refresh.IsEnabled = model.CanAskMoreVariants;
            menu.Items.Add(refresh);
        }
    }

    MenuItem MenuAction(object header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) =>
        {
            action();
            EnsurePopoverKeyboardFocus();
        };
        return item;
    }

    MenuItem SteeringAction(string headerKey, InsightSteering steering)
    {
        var item = MenuAction(Loc.T(headerKey), () => _ = SafeUi.Guard(() => AskMoreVariantsAsync(steering)));
        item.IsEnabled = model is { CanAskMoreVariants: true };
        return item;
    }

    void OnMenuClosed(object? sender, EventArgs e)
    {
        openMenu = null;
        UpdateCloseTimer();
    }
}
