using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

    readonly AutoScrollPin outputScrollPin;
    TranslateViewModel? attachedVm;
    bool isExportingSound;
    bool bringCardIntoViewOnOpen;
    bool isPointerSelecting;
    bool suppressSelectionPill;
    string activeSelectedPhrase = "";
    bool activeSelectionFromOutput;
    string? lastPopoverPhrase;

    internal TextBox InputTextBox => InputBox;

    public TranslationWorkspace()
    {
        InitializeComponent();
        var nuanceGesture = new KeyGesture(Key.I, ShortcutPlatform.PrimaryModifier);
        InputNuancesItem.InputGesture = nuanceGesture;
        OutputNuancesItem.InputGesture = nuanceGesture;
        SpeakButton.AddHandler(PointerPressedEvent, OnSpeakForcePressed, RoutingStrategies.Tunnel);
        // Before the handlers below, so that the card takes a Ctrl+Click on a word first.
        InsightCard.Attach(this,
            new InsightCardPane(OutputBox, OutputScroll, OutputInsightUnderlines),
            OutputPreviewBox,
            new InsightCardPane(InputBox, InputScroll, InputInsightUnderlines));
        InsightCard.CanHover = () => !InputSelectionNuancePill.IsVisible && !OutputSelectionNuancePill.IsVisible;
        InsightCard.PinnedOpening += OnInsightCardPinnedOpening;
        InsightCard.OverviewRequested += ShowInsightsOverview;
        InsightCard.OpenChanged += OnInsightCardOpenChanged;
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        outputScrollPin = new AutoScrollPin(OutputScroll, postToBackground: true);

        DataContextChanged += (_, _) => SyncVmSubscription();
        AttachedToVisualTree += (_, _) => SyncVmSubscription();
        DetachedFromVisualTree += (_, _) => DetachVmSubscription();

        InputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                if (!activeSelectionFromOutput) activeSelectedPhrase = "";
                UpdateSelectionNuancePill(fromOutput: false);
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
            }
            else if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
            {
                UpdateSelectionNuancePill(fromOutput: true);
            }
        };

        AttachSelectionPointerTracking(InputBox);
        AttachSelectionPointerTracking(OutputBox);

        InputBox.GotFocus += (_, _) => UpdateSelectionNuancePill(fromOutput: false);
        InputBox.LostFocus += (_, _) => RefreshSelectionPillVisibility();
        OutputBox.GotFocus += (_, _) => UpdateSelectionNuancePill(fromOutput: true);

        AlternativesButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        BackTranslateButton.Click += (_, _) => bringCardIntoViewOnOpen = true;
        VersionDiffButton.Click += (_, _) => bringCardIntoViewOnOpen = true;

        InputScroll.ScrollChanged += (_, _) => RepositionSelectionPills();
        OutputScroll.ScrollChanged += (_, _) => RepositionSelectionPills();
        SizeChanged += (_, _) => RepositionSelectionPills();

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
        RefreshSelectionPillVisibility();
    }

    void DetachVmSubscription()
    {
        if (attachedVm is null) return;
        attachedVm.PropertyChanged -= OnVmPropertyChanged;
        attachedVm.ReplaceOutputInBox = null;
        attachedVm = null;
    }

    void OnInsightCardPinnedOpening()
    {
        // Keep only one Word Insights surface open at a time (mutual exclusion with bottom card).
        if (DataContext is TranslateViewModel { InsightsVisible: true } vm)
        {
            vm.InsightsVisible = false;
            OutputScroll.UpdateLayout();
        }
    }

    void OnInsightCardOpenChanged()
    {
        if (InsightCard.IsOpen)
            HideSelectionPills();
        else
            RefreshSelectionPillVisibility();
    }

    void ShowInsightsOverview()
    {
        if (DataContext is not TranslateViewModel vm) return;
        bringCardIntoViewOnOpen = true;
        vm.InsightsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (InsightsPanel.IsVisible) InsightsPanel.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    void AttachSelectionPointerTracking(TextBox box)
    {
        box.AddHandler(PointerPressedEvent, (_, e) =>
        {
            suppressSelectionPill = false;
            if (e.GetCurrentPoint(box).Properties.IsLeftButtonPressed)
            {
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
            or nameof(TranslateViewModel.PopoverInsight)
            or nameof(TranslateViewModel.Insights)
            or nameof(TranslateViewModel.InsightPick))
            RefreshSelectionPillVisibility();
    }

    void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (InsightCard.HandlePopoverKeyDown(e.Key, e.KeyModifiers, InsightCard.HasKeyboardFocus, e.Source))
            e.Handled = true;
    }

    internal bool TryUndoOutput(KeyEventArgs e) => TextBoxUndo.TryHandleKey(OutputBox, e);

    internal bool TryCloseWordInsightPopover() => InsightCard.TryCloseWordInsightPopover();

    internal void InspectInsightInPopover(WordInsight insight, int? outputStart = null) =>
        InsightCard.InspectInsightInPopover(insight, outputStart);

    internal void HandleHostWindowPositionChanged() => InsightCard.HandleHostWindowPositionChanged();

    internal void HandleHostWindowDeactivated() => InsightCard.HandleHostWindowDeactivated();

    internal bool TryCancelInsightPick()
    {
        if (attachedVm?.InsightPick is null) return false;
        attachedVm.CancelInsightPick();
        return true;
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

        if (InsightCard.IsOpen &&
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
        if (!InsightCard.TryGetSelectionRect(box, box.SelectionStart, box.SelectionEnd, out var presenter, out var selRect))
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

    async Task OpenWordInsightPopoverAsync(string phrase, bool fromOutput)
    {
        if (DataContext is not TranslateViewModel vm) return;
        var box = fromOutput ? OutputBox : InputBox;
        var spanStart = SelectionStart(box);
        if (!vm.CanOpenPopoverForPhrase(phrase, fromOutput, spanStart)) return;
        var spanEnd = Math.Max(box.SelectionStart, box.SelectionEnd);
        lastPopoverPhrase = phrase;
        HideSelectionPills();
        await InsightCard.OpenForPhraseAsync(fromOutput, spanStart, spanEnd,
            () => vm.InsightsForPhraseAsync(phrase, fromOutput, openCard: false, outputStart: spanStart));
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

    void WatchResultCardVisibility(ResultCard card, bool alwaysBringIntoView)
    {
        card.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (ReferenceEquals(card, InsightsPanel))
            {
                if (card.IsVisible) InsightCard.Close();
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
        InsightCard.Close();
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
        if (DataContext is not TranslateViewModel vm || sender is not Control { DataContext: Alternative row }) return;
        var top = AlternativesPanel.TranslatePoint(default, OutputScroll)?.Y ?? 0;
        vm.ApplyAlternativeRow(row);
        // The new text has another height and scrolls to its caret: keep the rows under the pointer
        Dispatcher.UIThread.Post(() =>
        {
            var newTop = AlternativesPanel.TranslatePoint(default, OutputScroll)?.Y ?? top;
            OutputScroll.Offset += new Vector(0, newTop - top);
        }, DispatcherPriority.Loaded);
    }

    // ---- word insights actions (overview card) ---------------------------

    void OnLocateInsightInSource(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        var vm = DataContext as TranslateViewModel;
        var insight = FindInsightContext(control);
        if (insight is null) return;
        var text = InputBox.Text ?? "";
        if (!InsightMatcher.TryFindSourceSpan(text, insight, out var start, out var length))
        {
            if (vm is not null) vm.Status = Loc.T("VM_Translate_PhraseNotFoundInText", insight.Word);
            return;
        }
        InsightCard.Close();
        suppressSelectionPill = true;
        HideSelectionPills();
        InsightCard.ScrollSpanIntoView(InputBox, InputScroll, start, length);
        InputBox.Focus();
        InputBox.CaretIndex = start + length;
        InputBox.SelectionStart = start;
        InputBox.SelectionEnd = start + length;
    }

    void OnLocateInsightInOutput(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        var vm = DataContext as TranslateViewModel;
        var insight = FindInsightContext(control);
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
        InsightCard.Close();
        suppressSelectionPill = true;
        HideSelectionPills();
        InsightCard.ScrollSpanIntoView(OutputBox, OutputScroll, start, length);
        OutputBox.Focus();
        OutputBox.CaretIndex = start + length;
        // Selecting one of several identical words would make it the one to replace.
        OutputBox.SelectionStart = isKnown ? start : start + length;
        OutputBox.SelectionEnd = start + length;
    }

    async void OnApplyInsightVariant(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(() => ApplyVariantFromControlAsync(sender as Control));

    internal async Task ApplyVariantFromControlAsync(Control? control)
    {
        if (control is not { DataContext: Alternative { Text.Length: > 0 } alt }) return;
        if (DataContext is not TranslateViewModel vm || FindInsightContext(control) is not { } insight) return;
        var applied = await vm.ApplyInsightVariantAsync(insight, alt.Text, useAi: false, fromPopover: false,
            OutputBox.SelectionStart, OutputBox.SelectionEnd);
        if (!applied) return;
        if (insight.OutputStart is { } start)
            InsightCard.SetCaret(OutputBox, start + insight.Current.Trim().Length);
        OutputBox.Focus();
    }

    async void OnRevertInsightWord(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm) return;
        if (sender is not Control control || FindInsightContext(control) is not { } insight) return;
        await SafeUi.Guard(() => vm.RevertInsightWordAsync(
            insight, fromPopover: false, OutputBox.SelectionStart, OutputBox.SelectionEnd));
    }

    void OnInspectInsightInPopover(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control || FindInsightContext(control) is not { } insight) return;
        InspectInsightInPopover(insight);
    }

    void OnOverviewRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: WordInsight insight })
            InsightCard.HoveredOverviewInsight = insight;
    }

    void OnOverviewRowPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: WordInsight insight } && ReferenceEquals(InsightCard.HoveredOverviewInsight, insight))
            InsightCard.HoveredOverviewInsight = null;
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

    internal void RefreshInsightUnderlinesNow() => InsightCard.RefreshInsightUnderlinesNow();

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
