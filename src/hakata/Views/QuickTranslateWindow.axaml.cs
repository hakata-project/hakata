using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class QuickTranslateWindow : Window
{
    static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    readonly AutoScrollPin outputScrollPin;
    readonly DispatcherTimer quickUnderlineTipTimer;
    bool hasBeenActivated;
    bool isClosed;
    bool userInteractedWithSource;
    bool userResized;
    PixelPoint? anchorCursor;
    bool placedAboveCursor;
    int deactivationGen;
    bool lastPointerShift;
    bool isCtrlPressed;
    readonly List<WordInsight> subscribedQuickInsights = [];
    WordInsight? hoveredQuickUnderlineInsight;
    InsightPick? pickAtPointerPress;
    bool quickUnderlinesPending;
    readonly ShellPinSynchronizer shellPin;
    bool shellPlacementPending;

    /// <summary>Optional GNOME Shell bridge; replaceable for tests.</summary>
    internal IHakataShellBridge ShellBridge { get; set; } = HakataShellBridge.Default;

    public QuickTranslateWindow() : this(null!) { }

    public QuickTranslateWindow(QuickTranslateViewModel viewModel)
    {
        InitializeComponent();
        shellPin = new ShellPinSynchronizer(() => ShellBridge, () => Title ?? "");
        var nuanceGesture = new KeyGesture(Key.I, ShortcutPlatform.PrimaryModifier);
        QuickSourceNuancesItem.InputGesture = nuanceGesture;
        QuickOutputNuancesItem.InputGesture = nuanceGesture;
        outputScrollPin = new AutoScrollPin(OutputScroll, threshold: 36, postToBackground: true, canScroll: () => !isClosed);
        quickUnderlineTipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        quickUnderlineTipTimer.Tick += (_, _) =>
        {
            quickUnderlineTipTimer.Stop();
            if (!isClosed && hoveredQuickUnderlineInsight is not null && IsActive && !IsAnyDropDownOpen)
                ToolTip.SetIsOpen(OutputBox, true);
        };
        if (viewModel is null) return;

        DataContext = viewModel;
        ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
        UpdateStatusLayout();

        void OnCloseRequested(object? sender, EventArgs e) => Close();
        void OnActivateRequested(object? sender, EventArgs e)
        {
            if (isClosed) return;
            deactivationGen++;
            if (!IsVisible) Show();
            Activate();
        }
        void OnTriggerLoaded(object? sender, EventArgs e)
        {
            userInteractedWithSource = false;
            outputScrollPin.Reset();
            ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            UpdateStatusLayout();
            Dispatcher.UIThread.Post(() =>
            {
                if (!isClosed) UpdatePresetBarLayout();
            }, DispatcherPriority.Loaded);
            ScheduleInitialFocus();
        }
        void OnSourceFocusRequested(object? sender, EventArgs e)
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
            SourceBox.Focus();
        }
        void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (isClosed) return;
            if (e.PropertyName == nameof(QuickTranslateViewModel.IsSourceCollapsed))
            {
                ApplySourceCollapsedHeight(viewModel.IsSourceCollapsed);
            }
            else if (e.PropertyName is nameof(QuickTranslateViewModel.IsError) or
                     nameof(QuickTranslateViewModel.Status) or
                     nameof(QuickTranslateViewModel.HasStatusSettingsTab))
            {
                UpdateStatusLayout();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsInserting))
            {
                deactivationGen++;
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsPinned))
            {
                _ = shellPin.OnPinChangedAsync(viewModel.IsPinned);
            }
            else if (e.PropertyName is nameof(QuickTranslateViewModel.ModelLabel) or
                     nameof(QuickTranslateViewModel.HasQuickModelOverride) or
                     nameof(QuickTranslateViewModel.SelectedPreset))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!isClosed) UpdatePresetBarLayout();
                }, DispatcherPriority.Loaded);
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsBusy))
            {
                if (viewModel.IsBusy) outputScrollPin.Reset();
                ScheduleQuickUnderlinesRefresh();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.InsightPick))
            {
                if (viewModel.InsightPick is { } pick) ShowQuickInsightPick(pick);
                UpdateQuickUnderlineCursor();
                ScheduleQuickUnderlinesRefresh();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.OutputText))
            {
                // The text was replaced from outside: the old selection would cover other words.
                if (!OutputBox.IsFocused) OutputBox.ClearSelection();
                if (viewModel.IsBusy) outputScrollPin.ScrollToEndIfPinned();
                ScheduleQuickUnderlinesRefresh();
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.Insights))
            {
                ClearQuickUnderlineHover();
                SyncQuickInsightItemSubscriptions(viewModel);
                ScheduleQuickUnderlinesRefresh();
                if (viewModel.InsightsVisible && viewModel.Insights.Count > 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!isClosed && QuickInsightsStrip.IsVisible)
                            QuickInsightsStrip.BringIntoView();
                    }, DispatcherPriority.Loaded);
                }
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.InsightsVisible))
            {
                if (viewModel.InsightsVisible)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!isClosed && QuickInsightsStrip.IsVisible)
                            QuickInsightsStrip.BringIntoView();
                    }, DispatcherPriority.Loaded);
                }
            }
            else if (e.PropertyName == nameof(QuickTranslateViewModel.IsOutputStale))
            {
                ScheduleQuickUnderlinesRefresh();
            }
        }

        var trackedFlyouts = new List<FlyoutBase>();
        void TrackFlyout(FlyoutBase? flyout)
        {
            if (flyout is null || trackedFlyouts.Contains(flyout)) return;
            trackedFlyouts.Add(flyout);
            flyout.Closed += OnFlyoutClosed;
        }
        void OnControlFlyoutChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ContextFlyoutProperty)
                TrackFlyout(e.NewValue as FlyoutBase);
        }

        TrackFlyout(ModelButton.Flyout);
        TrackFlyout(SourceBox.ContextFlyout);
        TrackFlyout(OutputBox.ContextFlyout);
        TrackFlyout(OutputTranslit.ContextFlyout);
        TrackFlyout(StatusText.ContextFlyout);
        SourceBox.PropertyChanged += OnControlFlyoutChanged;
        OutputBox.PropertyChanged += OnControlFlyoutChanged;
        OutputTranslit.PropertyChanged += OnControlFlyoutChanged;
        StatusText.PropertyChanged += OnControlFlyoutChanged;

        viewModel.CloseRequested += OnCloseRequested;
        viewModel.ActivateRequested += OnActivateRequested;
        viewModel.TriggerLoaded += OnTriggerLoaded;
        viewModel.SourceFocusRequested += OnSourceFocusRequested;
        viewModel.PropertyChanged += OnVmPropertyChanged;
        Closing += (_, _) => _ = shellPin.OnClosingAsync(viewModel.IsPinned);
        Closed += (_, _) =>
        {
            isClosed = true;
            quickUnderlineTipTimer.Stop();
            SpeakButton.RemoveHandler(PointerPressedEvent, OnSpeakForcePressed);
            ClearQuickInsightItemSubscriptions();
            ClearQuickUnderlineHover();
            QuickOutputUnderlines.SetMarks(null);
            outputScrollPin.Detach();
            SourceLangCombo.DropDownClosed -= OnComboDropDownClosed;
            TargetLangCombo.DropDownClosed -= OnComboDropDownClosed;
            PresetCombo.DropDownClosed -= OnComboDropDownClosed;
            SourceBox.PropertyChanged -= OnControlFlyoutChanged;
            OutputBox.PropertyChanged -= OnControlFlyoutChanged;
            OutputTranslit.PropertyChanged -= OnControlFlyoutChanged;
            StatusText.PropertyChanged -= OnControlFlyoutChanged;
            foreach (var flyout in trackedFlyouts)
                flyout.Closed -= OnFlyoutClosed;
            trackedFlyouts.Clear();
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.ActivateRequested -= OnActivateRequested;
            viewModel.TriggerLoaded -= OnTriggerLoaded;
            viewModel.SourceFocusRequested -= OnSourceFocusRequested;
            viewModel.PropertyChanged -= OnVmPropertyChanged;
            viewModel.ReplaceOutputInBox = null;
            viewModel.Dispose();
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (IsPrimaryModifierKey(e.Key))
            {
                isCtrlPressed = false;
                UpdateQuickUnderlineCursor();
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, e) => lastPointerShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift), RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnInsightPickPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnInsightPickPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        SourceBox.AddHandler(PointerPressedEvent, (_, _) =>
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
        }, RoutingStrategies.Tunnel);
        SourceBox.AddHandler(KeyDownEvent, (_, _) =>
        {
            userInteractedWithSource = true;
            viewModel.ExpandSource();
        }, RoutingStrategies.Tunnel);
        SpeakButton.AddHandler(PointerPressedEvent, OnSpeakForcePressed, RoutingStrategies.Tunnel);
        StatusText.AddHandler(PointerReleasedEvent, OnStatusReleased, RoutingStrategies.Bubble, handledEventsToo: true);

        SourceLangCombo.DropDownClosed += OnComboDropDownClosed;
        TargetLangCombo.DropDownClosed += OnComboDropDownClosed;
        PresetCombo.DropDownClosed += OnComboDropDownClosed;
        SizeChanged += OnWindowSizeChanged;
        PresetBar.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetBarGrid.SizeChanged += (_, _) => UpdatePresetBarLayout();
        TierTrack.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetCombo.SizeChanged += (_, _) => UpdatePresetBarLayout();
        PresetLabelText.SizeChanged += (_, _) => UpdatePresetBarLayout();
        FooterRow1Grid.SizeChanged += (_, _) => UpdateStatusLayout();
        FooterButtonsPanel.SizeChanged += (_, _) => UpdateStatusLayout();
        OutputScroll.ScrollChanged += (_, _) => ClearQuickUnderlineHover();
        OutputBox.SizeChanged += (_, _) => ScheduleQuickUnderlinesRefresh();
        OutputBox.PointerMoved += OnQuickOutputPointerMoved;
        OutputBox.PointerExited += (_, _) => ClearQuickUnderlineHover(resetCtrl: true);
        OutputBox.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed &&
                QuickOutputUnderlines.HitTestMark(e.GetPosition(QuickOutputUnderlines)) is { } hit &&
                DataContext is QuickTranslateViewModel qvm)
            {
                e.Handled = true;
                ClearQuickUnderlineHover();
                hit.Insight.OutputStart = hit.Start;
                OutputBox.ClearSelection(); // the clicked word is meant now, not the selected one
                qvm.PromoteInsightToTop(hit.Insight);
                qvm.InsightsVisible = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!isClosed && QuickInsightsStrip.IsVisible)
                        QuickInsightsStrip.BringIntoView();
                }, DispatcherPriority.Loaded);
                return;
            }
            if (e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed)
                ClearQuickUnderlineHover();
        }, RoutingStrategies.Tunnel);
        viewModel.ReplaceOutputInBox = text => TextBoxUndo.ReplaceText(OutputBox, text);
        SyncQuickInsightItemSubscriptions(viewModel);
        ScheduleQuickUnderlinesRefresh();

        Opened += (_, _) =>
        {
            if (OperatingSystem.IsMacOS())
                MacOsInput.ConfigureQuickTranslatePopupWindow(this);
            ScheduleInitialFocus();
            _ = shellPin.OnShownAsync(viewModel.IsPinned);
            if (shellPlacementPending)
            {
                shellPlacementPending = false;
                _ = PlaceNearPointerViaShellAsync();
            }
        };
        Activated += (_, _) =>
        {
            hasBeenActivated = true;
            deactivationGen++;
        };
        Deactivated += (_, _) =>
        {
            isCtrlPressed = false;
            quickUnderlineTipTimer.Stop();
            ToolTip.SetIsOpen(OutputBox, false);
            UpdateQuickUnderlineCursor();
            if (DataContext is not QuickTranslateViewModel { IsInserting: true })
                ScheduleDeactivationCheck();
        };
    }

    bool IsAnyDropDownOpen =>
        SourceLangCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen ||
        PresetCombo.IsDropDownOpen || ModelButton.Flyout?.IsOpen == true ||
        SourceBox.ContextFlyout?.IsOpen == true || OutputBox.ContextFlyout?.IsOpen == true ||
        OutputTranslit.ContextFlyout?.IsOpen == true || StatusText.ContextFlyout?.IsOpen == true;

    void OnModelButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is QuickTranslateViewModel vm)
            vm.LoadModelMenu();
    }

    void OnModelPicked(object? sender, RoutedEventArgs e)
    {
        var vm = DataContext as QuickTranslateViewModel;
        var choice = (sender as Button)?.CommandParameter as QuickModelChoice;
        deactivationGen++;
        if (!isClosed && IsVisible) Activate();
        ModelButton.Flyout?.Hide();
        if (vm is not null && choice is not null)
            vm.PickModel(choice);
    }

    void ShowQuickInsightPick(InsightPick pick)
    {
        OutputBox.Focus();
        // After the layout, which the banner above the text changes.
        Dispatcher.UIThread.Post(() =>
        {
            if (isClosed || !ReferenceEquals((DataContext as QuickTranslateViewModel)?.InsightPick, pick)) return;
            var length = pick.Insight.Current.Trim().Length;
            Rect? first = null;
            foreach (var place in pick.Places)
            {
                if (!InsightUnderlineLayer.TryGetLineRects(OutputBox, place, length, OutputBox, out var rects)) continue;
                if (OutputBox.TranslatePoint(rects[0].TopLeft, OutputScroll) is { } top &&
                    top.Y >= 0 && top.Y + rects[0].Height <= OutputScroll.Viewport.Height)
                    return;
                first ??= rects[0];
            }
            if (first is { } rect) OutputBox.BringIntoView(rect);
        }, DispatcherPriority.Loaded);
    }

    async void OnInsightPickPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        pickAtPointerPress = null;
        if (DataContext is not QuickTranslateViewModel { InsightPick: { } pick } vm || e.Source is not Visual source) return;
        if (source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;

        var isOnText = source.FindAncestorOfType<TextBox>(includeSelf: true) == OutputBox;
        if (isOnText && e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed &&
            QuickOutputUnderlines.HitTestMark(e.GetPosition(QuickOutputUnderlines)) is { } mark)
        {
            e.Handled = true;
            await SafeUi.Guard(async () =>
            {
                if (await vm.PickInsightPlaceAsync(mark.Start) && pick.Insight.OutputStart is { } start)
                    OutputBox.CaretIndex = start + pick.Insight.Current.Trim().Length;
            });
            return;
        }
        pickAtPointerPress = pick;
    }

    /// <summary>A click anywhere else cancels the choice. Only on release, because hiding the banner moves the button
    /// under the pointer; and not when that click has started another choice.</summary>
    void OnInsightPickPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is QuickTranslateViewModel vm && pickAtPointerPress is { } pick && ReferenceEquals(vm.InsightPick, pick))
            vm.CancelInsightPick();
        pickAtPointerPress = null;
    }

    static int SelectionStart(TextBox box) => Math.Min(box.SelectionStart, box.SelectionEnd);

    static string? GetValidQuickSelection(TextBox box)
    {
        var text = box.Text;
        if (string.IsNullOrEmpty(text)) return null;
        var start = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, text.Length);
        if (end <= start) return null;
        var selected = text[start..end].Trim();
        if (selected.Length == 0 || selected.Length > TranslateViewModel.MaxFocusPhraseChars) return null;
        if (selected.Contains('\r') || selected.Contains('\n')) return null;
        return selected;
    }

    void OnSourceContextFlyoutOpening(object? sender, EventArgs e)
    {
        var hasSel = SourceBox.SelectionStart != SourceBox.SelectionEnd;
        QuickSourceCutItem.IsEnabled = hasSel;
        QuickSourceCopyItem.IsEnabled = hasSel;
        QuickSourceSelectAllItem.IsEnabled = !string.IsNullOrEmpty(SourceBox.Text);
        var phrase = GetValidQuickSelection(SourceBox);
        QuickSourceNuancesItem.IsEnabled = phrase is not null &&
                                           DataContext is QuickTranslateViewModel vm &&
                                           vm.CanOpenPhraseInsights(phrase, fromOutput: false);
    }

    void OnOutputContextFlyoutOpening(object? sender, EventArgs e)
    {
        ClearQuickUnderlineHover();
        var hasSel = OutputBox.SelectionStart != OutputBox.SelectionEnd;
        QuickOutputCutItem.IsEnabled = hasSel && !OutputBox.IsReadOnly;
        QuickOutputCopyItem.IsEnabled = hasSel;
        QuickOutputPasteItem.IsEnabled = !OutputBox.IsReadOnly;
        QuickOutputSelectAllItem.IsEnabled = !string.IsNullOrEmpty(OutputBox.Text);
        var phrase = GetValidQuickSelection(OutputBox);
        QuickOutputNuancesItem.IsEnabled = phrase is not null &&
                                           DataContext is QuickTranslateViewModel vm &&
                                           vm.CanOpenPhraseInsights(phrase, fromOutput: true, SelectionStart(OutputBox));
    }

    void OnQuickSourceCut(object? sender, RoutedEventArgs e) => SourceBox.Cut();
    void OnQuickSourceCopy(object? sender, RoutedEventArgs e) => SourceBox.Copy();
    void OnQuickSourcePaste(object? sender, RoutedEventArgs e) => SourceBox.Paste();
    void OnQuickSourceSelectAll(object? sender, RoutedEventArgs e) => SourceBox.SelectAll();

    void OnQuickOutputCut(object? sender, RoutedEventArgs e) => OutputBox.Cut();
    void OnQuickOutputCopy(object? sender, RoutedEventArgs e) => OutputBox.Copy();
    void OnQuickOutputPaste(object? sender, RoutedEventArgs e) => OutputBox.Paste();
    void OnQuickOutputSelectAll(object? sender, RoutedEventArgs e) => OutputBox.SelectAll();

    async void OnQuickSourceNuances(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (GetValidQuickSelection(SourceBox) is not { } phrase) return;
        await SafeUi.Guard(() => vm.InsightsForPhraseAsync(phrase, fromOutput: false));
    }

    async void OnQuickOutputNuances(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (GetValidQuickSelection(OutputBox) is not { } phrase) return;
        await SafeUi.Guard(() => vm.InsightsForPhraseAsync(phrase, fromOutput: true, SelectionStart(OutputBox)));
    }

    (string Phrase, bool FromOutput)? GetFocusedQuickSelection()
    {
        if (OutputBox.IsFocused)
            return GetValidQuickSelection(OutputBox) is { } outFocused ? (outFocused, true) : null;
        if (SourceBox.IsFocused)
            return GetValidQuickSelection(SourceBox) is { } srcFocused ? (srcFocused, false) : null;
        return null;
    }

    async void OnQuickInsightsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        await SafeUi.Guard(vm.InsightsAsync);
    }

    async void OnQuickInsightVariantClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (sender is not Control { DataContext: Alternative { Text.Length: > 0 } alt } control) return;
        var insight = FindQuickInsightContext(control);
        var shiftFlip = lastPointerShift;
        lastPointerShift = false;
        bool? useAiOverride = shiftFlip ? !vm.UsesSmartInsightApply : null;
        var selStart = OutputBox.SelectionStart;
        var selEnd = OutputBox.SelectionEnd;
        await SafeUi.Guard(() => vm.ApplyInsightVariantAsync(insight, alt.Text, useAiOverride, selStart, selEnd));
    }

    async void OnQuickRevertInsightWord(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (sender is not Control control) return;
        var insight = control.DataContext as WordInsight ?? FindQuickInsightContext(control);
        if (insight is null) return;
        var shiftFlip = lastPointerShift;
        lastPointerShift = false;
        bool? useAiOverride = shiftFlip ? !vm.UsesSmartInsightApply : null;
        await SafeUi.Guard(() => vm.RevertInsightWordAsync(insight, useAiOverride, OutputBox.SelectionStart, OutputBox.SelectionEnd));
    }

    void SyncQuickInsightItemSubscriptions(QuickTranslateViewModel vm)
    {
        ClearQuickInsightItemSubscriptions();
        foreach (var item in vm.Insights)
        {
            if (item is null) continue;
            item.PropertyChanged += OnQuickInsightItemPropertyChanged;
            subscribedQuickInsights.Add(item);
        }
    }

    void ClearQuickInsightItemSubscriptions()
    {
        foreach (var item in subscribedQuickInsights)
            item.PropertyChanged -= OnQuickInsightItemPropertyChanged;
        subscribedQuickInsights.Clear();
    }

    void OnQuickInsightItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WordInsight.Current) or nameof(WordInsight.Original) or nameof(WordInsight.CanRevertWord))
            ScheduleQuickUnderlinesRefresh();
    }

    void ScheduleQuickUnderlinesRefresh()
    {
        if (isClosed || quickUnderlinesPending) return;
        quickUnderlinesPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            quickUnderlinesPending = false;
            if (!isClosed) RefreshQuickUnderlines();
        }, DispatcherPriority.Render);
    }

    void OnQuickOutputPointerMoved(object? sender, PointerEventArgs e)
    {
        isCtrlPressed = ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers);
        if (e.GetCurrentPoint(OutputBox).Properties.IsLeftButtonPressed || IsAnyDropDownOpen)
        {
            ClearQuickUnderlineHover();
            return;
        }
        if (DataContext is QuickTranslateViewModel { InsightPick: not null })
        {
            OutputBox.Cursor = QuickOutputUnderlines.HitTestMark(e.GetPosition(QuickOutputUnderlines)) is not null ? HandCursor : null;
            return;
        }
        if (QuickOutputUnderlines.TryHitTest(e.GetPosition(QuickOutputUnderlines), out var hit) && hit is not null)
        {
            if (!ReferenceEquals(hoveredQuickUnderlineInsight, hit))
            {
                hoveredQuickUnderlineInsight = hit;
                quickUnderlineTipTimer.Stop();
                ToolTip.SetIsOpen(OutputBox, false);
                ToolTip.SetTip(OutputBox, Main.TranslationWorkspace.FormatUnderlineTip(hit));
                quickUnderlineTipTimer.Start();
                ScheduleQuickUnderlinesRefresh();
            }
            UpdateQuickUnderlineCursor();
        }
        else
        {
            ClearQuickUnderlineHover();
        }
    }

    void ClearQuickUnderlineHover(bool resetCtrl = false)
    {
        quickUnderlineTipTimer.Stop();
        if (resetCtrl) isCtrlPressed = false;
        if (hoveredQuickUnderlineInsight is null)
        {
            UpdateQuickUnderlineCursor();
            return;
        }
        hoveredQuickUnderlineInsight = null;
        ToolTip.SetIsOpen(OutputBox, false);
        ToolTip.SetTip(OutputBox, null);
        UpdateQuickUnderlineCursor();
        ScheduleQuickUnderlinesRefresh();
    }

    void UpdateQuickUnderlineCursor()
    {
        OutputBox.Cursor = hoveredQuickUnderlineInsight is not null && isCtrlPressed ? HandCursor : null;
    }

    void RefreshQuickUnderlines()
    {
        if (DataContext is not QuickTranslateViewModel vm || vm.IsBusy || vm.IsOutputStale || vm.Insights.Count == 0)
        {
            ClearQuickUnderlineHover();
            QuickOutputUnderlines.SetMarks(null);
            return;
        }
        var outputText = OutputBox.Text ?? "";
        var pick = vm.InsightPick;
        var marks = new List<InsightMark>(vm.Insights.Count);
        var used = new List<(int Start, int End)>(vm.Insights.Count);

        void TryAdd(WordInsight insight, InsightMarkKind kind)
        {
            var length = insight.Current.Trim().Length;
            foreach (var start in pick?.Places ?? InsightTracker.FindShownPlaces(outputText, insight))
            {
                var end = start + length;
                if (used.Exists(span => start < span.End && end > span.Start)) continue;
                if (!InsightUnderlineLayer.TryGetLineRects(OutputBox, start, length, QuickOutputUnderlines, out var rects))
                    continue;
                used.Add((start, end));
                marks.Add(new InsightMark(rects, kind, insight, start));
            }
        }

        if (pick is not null)
        {
            TryAdd(pick.Insight, InsightMarkKind.Active);
            QuickOutputUnderlines.SetMarks(marks);
            return;
        }
        if (hoveredQuickUnderlineInsight is not null)
            TryAdd(hoveredQuickUnderlineInsight, InsightMarkKind.Active);
        foreach (var item in vm.Insights)
            if (item is { CanRevertWord: true } && !ReferenceEquals(item, hoveredQuickUnderlineInsight))
                TryAdd(item, InsightMarkKind.Applied);
        foreach (var item in vm.Insights)
            if (item is { CanRevertWord: false } && !ReferenceEquals(item, hoveredQuickUnderlineInsight))
                TryAdd(item, InsightMarkKind.Available);

        QuickOutputUnderlines.SetMarks(marks);
    }

    static WordInsight? FindQuickInsightContext(Control control)
    {
        for (var cur = control.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is StyledElement { DataContext: WordInsight insight })
                return insight;
        }
        return null;
    }

    void OnSpeakForcePressed(object? sender, PointerPressedEventArgs e)
    {
        if (isClosed || !SpeakButton.IsEnabled || DataContext is not QuickTranslateViewModel { CanSpeak: true } vm) return;
        if (!ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers)) return;
        if (!e.GetCurrentPoint(SpeakButton).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        vm.Speak?.ForceToggleCommand.Execute(null);
    }

    void OnOpenModelSettings(object? sender, RoutedEventArgs e)
    {
        var vm = DataContext as QuickTranslateViewModel;
        ModelButton.Flyout?.Hide();
        vm?.OpenQuickTranslateSettingsCommand.Execute(null);
    }

    void ApplySourceCollapsedHeight(bool collapsed)
    {
        SourceBox.MaxHeight = collapsed ? 36 : 126;
        ScrollViewer.SetVerticalScrollBarVisibility(SourceBox,
            collapsed ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);
    }

    void UpdatePresetBarLayout()
    {
        if (isClosed) return;
        var gridWidth = PresetBarGrid.Bounds.Width;
        var tierWidth = TierTrack.Bounds.Width;
        if (gridWidth <= 0 || tierWidth <= 0) return;

        var usedWidth =
            PresetLabelText.Bounds.Width + PresetLabelText.Margin.Left + PresetLabelText.Margin.Right +
            PresetCombo.Bounds.Width + PresetCombo.Margin.Left + PresetCombo.Margin.Right +
            tierWidth + TierTrack.Margin.Left + TierTrack.Margin.Right;
        var remainingWidth = gridWidth - usedWidth;

        if (remainingWidth < 120)
        {
            Grid.SetRow(ModelButton, 1);
            Grid.SetColumn(ModelButton, 0);
            Grid.SetColumnSpan(ModelButton, 4);
            ModelButton.HorizontalAlignment = HorizontalAlignment.Right;
            ModelButton.Margin = new Thickness(0, 4, 0, 0);
            ModelLabelText.MaxWidth = 320;
        }
        else
        {
            Grid.SetRow(ModelButton, 0);
            Grid.SetColumn(ModelButton, 2);
            Grid.SetColumnSpan(ModelButton, 1);
            ModelButton.HorizontalAlignment = HorizontalAlignment.Right;
            ModelButton.Margin = new Thickness(8, 0, 0, 0);
            ModelLabelText.MaxWidth = 170;
        }
    }

    void UpdateStatusLayout()
    {
        if (isClosed || DataContext is not QuickTranslateViewModel vm) return;

        var status = vm.Status ?? "";
        var promote = false;
        if (!string.IsNullOrEmpty(status))
        {
            if (vm.IsError)
            {
                promote = true;
            }
            else if (FooterRow1Grid.Bounds.Width > 0)
            {
                var availableRow1Width = FooterRow1Grid.Bounds.Width - FooterButtonsPanel.Bounds.Width - 16;
                var typeface = new Typeface(StatusText.FontFamily, StatusText.FontStyle, StatusText.FontWeight);
                var formatted = new FormattedText(
                    status,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    StatusText.FontSize,
                    Brushes.Black);
                var measuredWidth = formatted.Width;
                if (vm.HasStatusSettingsTab && StatusSettingsButton.Bounds.Width > 0)
                    measuredWidth += StatusSettingsButton.Bounds.Width + 6;
                if (measuredWidth > availableRow1Width)
                    promote = true;
            }
        }

        if (promote)
        {
            Grid.SetRow(StatusArea, 0);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 2);
            StatusArea.Margin = new Thickness(0, 0, 0, 6);
            StatusText.TextWrapping = TextWrapping.Wrap;
            StatusText.TextTrimming = TextTrimming.None;
        }
        else
        {
            Grid.SetRow(StatusArea, 1);
            Grid.SetColumn(StatusArea, 0);
            Grid.SetColumnSpan(StatusArea, 1);
            StatusArea.Margin = new Thickness(0, 0, 8, 0);
            StatusText.TextWrapping = TextWrapping.NoWrap;
            StatusText.TextTrimming = TextTrimming.CharacterEllipsis;
        }
    }

    void OnStatusSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickTranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        vm.OpenSettingsForErrorCommand.Execute(null);
    }

    void OnStatusReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (StatusText.SelectionStart != StatusText.SelectionEnd) return;
        if (DataContext is not QuickTranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        e.Handled = true;
        vm.OpenSettingsForErrorCommand.Execute(null);
    }

    void ScheduleDeactivationCheck()
    {
        var gen = ++deactivationGen;
        _ = HandleDeactivatedAsync(gen);
    }

    async Task HandleDeactivatedAsync(int gen)
    {
        if (isClosed || !hasBeenActivated || !IsVisible) return;
        await Task.Delay(80);
        if (gen != deactivationGen || isClosed || !hasBeenActivated || !IsVisible || IsActive) return;
        if (IsAnyDropDownOpen) return;
        if (DataContext is QuickTranslateViewModel vm && (vm.IsInserting || vm.IsPinned)) return;
        Close();
    }

    void ScheduleInitialFocus()
    {
        ApplyInitialFocus();
        if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
        {
            // Re-apply after activation/layout so Enter pastes instead of typing into SourceBox,
            // without stealing focus if the user already interacted with SourceBox or a picker.
            Dispatcher.UIThread.Post(() =>
            {
                if (isClosed || !IsVisible || userInteractedWithSource) return;
                if (SourceBox.IsKeyboardFocusWithin || OutputBox.IsKeyboardFocusWithin || IsAnyDropDownOpen) return;
                if (!string.IsNullOrWhiteSpace(vm.SourceText))
                    Focus();
            }, DispatcherPriority.Background);
        }
    }

    void ApplyInitialFocus()
    {
        if (DataContext is not QuickTranslateViewModel vm) return;
        if (string.IsNullOrWhiteSpace(vm.SourceText))
            SourceBox.Focus();
        else
            Focus();
    }

    void OnComboDropDownClosed(object? sender, EventArgs e)
    {
        if (IsActive)
        {
            if (DataContext is QuickTranslateViewModel vm && !string.IsNullOrWhiteSpace(vm.SourceText))
                Focus();
            return;
        }
        ScheduleDeactivationCheck();
    }

    void OnFlyoutClosed(object? sender, EventArgs e)
    {
        if (!IsActive)
            ScheduleDeactivationCheck();
    }

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            UpdatePresetBarLayout();
        if (LinuxSession.IsNativeWayland) return; // the KWin script and the GNOME extension do this
        if (!IsVisible || userResized || !e.HeightChanged) return;
        if (!placedAboveCursor && e.NewSize.Height <= e.PreviousSize.Height) return;
        var screen = (anchorCursor is { } c ? Screens.ScreenFromPoint(c) : null) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling((e.NewSize.Width > 0 ? e.NewSize.Width : Width) * scaling);
        var popupHeight = (int)Math.Ceiling(e.NewSize.Height * scaling);
        var x = Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - popupWidth));
        int y;

        if (anchorCursor is { } cursor)
        {
            var pad = (int)(12 * scaling);
            if (placedAboveCursor)
            {
                y = cursor.Y - popupHeight - pad;
            }
            else if (Position.Y + popupHeight > area.Bottom && cursor.Y - popupHeight - pad >= area.Y)
            {
                placedAboveCursor = true;
                y = cursor.Y - popupHeight - pad;
            }
            else
            {
                y = Position.Y;
            }
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        }
        else
        {
            y = Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        }

        if (x != Position.X || y != Position.Y)
            Position = new PixelPoint(x, y);
    }

    /// <summary>
    /// Asks to be moved next to the pointer via the desktop bridge once the window is shown (native Wayland only).
    /// The window stays fully transparent until it is placed (or a short deadline passes), so the user never sees
    /// it appear centered and then jump.
    /// </summary>
    internal void RequestShellPlacementNearPointer()
    {
        shellPlacementPending = true;
        Opacity = 0;
    }

    async Task PlaceNearPointerViaShellAsync()
    {
        // Safety net: whatever happens below, the popup becomes visible again.
        DispatcherTimer.RunOnce(
            RestoreOpacityAfterShellPlacement, ShellPlacement.Deadline + TimeSpan.FromMilliseconds(500));
        try
        {
            await ShellPlacement.PlaceNearPointerAsync(ShellBridge, () => Title ?? "", () => isClosed);
        }
        catch (Exception)
        {
            // Optional integration; the window stays where the compositor put it (centered).
        }
        finally
        {
            RestoreOpacityAfterShellPlacement();
        }
    }

    void RestoreOpacityAfterShellPlacement()
    {
        if (!isClosed && Opacity < 1)
            Opacity = 1;
    }

    public void PositionNearCursor(PixelPoint cursor)
    {
        anchorCursor = cursor;
        var logicalWidth = Width > 0 ? Width : 600;
        var logicalHeight = Bounds.Height > 0 ? Bounds.Height : 280;
        placedAboveCursor = CursorPopupPositioner.PositionNearCursor(this, cursor, logicalWidth, logicalHeight);
    }

    void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (!ShouldStartWindowDrag(e.Source)) return;
        anchorCursor = null;
        BeginMoveDrag(e);
    }

    void OnResizeGripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        userResized = true;
        anchorCursor = null;
        if (SizeToContent != SizeToContent.Manual)
        {
            var currentHeight = Bounds.Height > 0 ? Bounds.Height : Height;
            SizeToContent = SizeToContent.Manual;
            if (!double.IsNaN(currentHeight) && currentHeight >= MinHeight)
                Height = currentHeight;
            OutputScroll.MaxHeight = double.PositiveInfinity;
        }
        BeginResizeDrag(WindowEdge.SouthEast, e);
        e.Handled = true;
    }

    internal static bool ShouldStartWindowDrag(object? source) =>
        source is not Visual v ||
        (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
         v.FindAncestorOfType<Button>(includeSelf: true) is null &&
         v.FindAncestorOfType<ToggleButton>(includeSelf: true) is null &&
         v.FindAncestorOfType<TextBox>(includeSelf: true) is null);

    static bool IsPrimaryModifierKey(Key key) =>
        OperatingSystem.IsMacOS()
            ? key is Key.LWin or Key.RWin
            : key is Key.LeftCtrl or Key.RightCtrl;

    async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            lastPointerShift = false;
            if (IsPrimaryModifierKey(e.Key))
            {
                isCtrlPressed = true;
                UpdateQuickUnderlineCursor();
            }
            if (DataContext is not QuickTranslateViewModel vm) return;

            // Let open dropdowns or flyouts handle Escape / Enter natively.
            if (IsAnyDropDownOpen) return;

            if (TextBoxUndo.TryHandleKey(OutputBox, e))
            {
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && vm.InsightPick is not null)
            {
                e.Handled = true;
                vm.CancelInsightPick(); // the first Escape must not close the window
                return;
            }

            var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            if (OperatingSystem.IsMacOS() && e.Key == Key.W &&
                ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                !shift && !ShortcutPlatform.HasDisallowedExtraModifiers(e.KeyModifiers))
            {
                e.Handled = true;
                Close();
                return;
            }

            var shortcut = MapShortcutKey(e.Key);
            if (shortcut == ShortcutKey.None) return;

            var allowBareEnter = CanBareEnterSubmit(e.Source);

            if (shortcut == ShortcutKey.I &&
                ShortcutPlatform.HasPrimaryModifier(e.KeyModifiers) &&
                !shift &&
                !ShortcutPlatform.HasDisallowedExtraModifiers(e.KeyModifiers))
            {
                e.Handled = true;
                if (GetFocusedQuickSelection() is { } sel)
                {
                    await vm.InsightsForPhraseAsync(sel.Phrase, sel.FromOutput, SelectionStart(sel.FromOutput ? OutputBox : SourceBox));
                    return;
                }
                await vm.InsightsAsync();
                return;
            }

            if (vm.WillHandleShortcut(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
            if (await vm.HandleShortcutAsync(shortcut, ctrl, shift, alt, meta, allowBareEnter))
                e.Handled = true;
        }
        catch (Exception ex)
        {
            Log.Error("a keyboard shortcut failed", ex);
        }
    }

    bool CanBareEnterSubmit(object? source) =>
        !SourceBox.IsKeyboardFocusWithin &&
        !OutputBox.IsKeyboardFocusWithin &&
        (source is not Visual v ||
         (v.FindAncestorOfType<SearchablePicker>(includeSelf: true) is null &&
          v.FindAncestorOfType<LanguagePicker>(includeSelf: true) is null &&
          v.FindAncestorOfType<Button>(includeSelf: true) is null &&
          v.FindAncestorOfType<ToggleButton>(includeSelf: true) is null));

    static ShortcutKey MapShortcutKey(Key key) => key switch
    {
        Key.Escape => ShortcutKey.Escape,
        Key.Enter => ShortcutKey.Enter,
        Key.C => ShortcutKey.C,
        Key.S => ShortcutKey.S,
        Key.O => ShortcutKey.O,
        Key.I => ShortcutKey.I,
        Key.D0 or Key.NumPad0 => ShortcutKey.Digit0,
        Key.D1 or Key.NumPad1 => ShortcutKey.Digit1,
        Key.D2 or Key.NumPad2 => ShortcutKey.Digit2,
        Key.D3 or Key.NumPad3 => ShortcutKey.Digit3,
        _ => ShortcutKey.None,
    };
}
