using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Compact on-demand Word Insights support for Quick Translate, split out of
/// <see cref="QuickTranslateViewModel"/>.</summary>
public sealed partial class QuickTranslateViewModel
{
    int insightsGen;
    int applyInsightGen;
    bool hasFullInsightsScan;
    /// <summary>What <see cref="InsightsFailed"/> is about: the request for the whole text, or a smaller one.</summary>
    bool isFailureOfFullScan;
    bool suppressQuickOutputEdit;
    Alternative? activeQuickApplyingAlt;

    internal bool HasFullInsightsScan => hasFullInsightsScan;

    void ClearActiveQuickApplyingAlt()
    {
        if (activeQuickApplyingAlt is { } alt)
        {
            alt.IsApplying = false;
            activeQuickApplyingAlt = null;
        }
    }

    [ObservableProperty] private List<WordInsight> insights = [];
    [ObservableProperty] private bool insightsVisible;
    [ObservableProperty] private bool insightsBusy;
    [ObservableProperty] private bool applyInsightBusy;
    [ObservableProperty] private string insightsStatus = "";
    [ObservableProperty] private bool insightsFailed;
    /// <summary>Set while the user has to click which of several identical words to replace.</summary>
    [ObservableProperty] private InsightPick? insightPick;
    /// <summary>The word in the card, always one of <see cref="Insights"/>.</summary>
    [ObservableProperty] private WordInsight? popoverInsight;

    public bool HasPopoverInsight => PopoverInsight is not null;
    public bool PopoverBusy => InsightsBusy || ApplyInsightBusy;
    public string PopoverStatus => InsightsStatus;
    public bool HasPopoverStatus => !string.IsNullOrEmpty(PopoverStatus);
    public bool PopoverFailed => InsightsFailed;
    public bool HasProvider => settings.HasProvider;
    public bool CanShowInsights => HasOutput && !IsBusy && !IsOutputStale;
    public bool CanAskMoreVariants => CanAskInsights;
    public bool IsPopoverOpen { get => InsightsVisible; set => InsightsVisible = value; }
    public bool HasInsightsItems => Insights.Count > 0;
    public bool HasAppliedQuickInsightEdits => !IsOutputStale && Insights.Any(i => i is { CanRevertWord: true });
    public bool HasCachedQuickInsightsIndicator => !InsightsVisible && !IsOutputStale && Insights.Count > 0;
    public bool CanAskInsights =>
        HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale && settings.HasProvider;
    public bool CanOpenOrToggleInsights =>
        CanAskInsights || (HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale && Insights.Count > 0);
    public bool CanApplyInsight =>
        HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale;
    public bool ShowBusyProgress => IsBusy || ApplyInsightBusy || Speak?.IsFetching == true;
    public string QuickInsightsTip
    {
        get
        {
            if (!InsightsVisible && !IsOutputStale && Insights.Count > 0)
            {
                var edited = Insights.Count(i => i is { CanRevertWord: true });
                return FormatShortcut(edited > 0
                    ? Loc.T("Workspace_InsightsTipReadyEdited", Insights.Count, edited)
                    : Loc.T("Workspace_InsightsTipReady", Insights.Count));
            }
            return FormatShortcut(Loc.T("Workspace_InsightsTipShortcut"));
        }
    }

    public void NotifyQuickInsightIndicatorsChanged()
    {
        OnPropertyChanged(nameof(HasInsightsItems));
        OnPropertyChanged(nameof(HasAppliedQuickInsightEdits));
        OnPropertyChanged(nameof(HasCachedQuickInsightsIndicator));
        OnPropertyChanged(nameof(CanOpenOrToggleInsights));
        OnPropertyChanged(nameof(QuickInsightsTip));
    }

    partial void OnPopoverInsightChanged(WordInsight? value) => OnPropertyChanged(nameof(HasPopoverInsight));
    partial void OnInsightsStatusChanged(string value) => Notify(nameof(PopoverStatus), nameof(HasPopoverStatus));
    partial void OnInsightsFailedChanged(bool value) => OnPropertyChanged(nameof(PopoverFailed));
    partial void OnInsightsChanged(List<WordInsight> value)
    {
        InsightPick = null;
        foreach (var insight in value)
            if (insight is not null) InsightTracker.Refresh(insight, OutputText ?? "");
        NotifyQuickInsightIndicatorsChanged();
    }
    partial void OnInsightsVisibleChanged(bool value) => Notify(nameof(HasCachedQuickInsightsIndicator), nameof(QuickInsightsTip));

    partial void OnInsightsBusyChanged(bool value) => NotifyQuickInsightsCanExecute();
    partial void OnApplyInsightBusyChanged(bool value) => NotifyQuickInsightsCanExecute();

    void NotifyQuickInsightsCanExecute()
    {
        OnPropertyChanged(nameof(CanAskInsights));
        OnPropertyChanged(nameof(CanOpenOrToggleInsights));
        OnPropertyChanged(nameof(CanApplyInsight));
        OnPropertyChanged(nameof(CanAskMoreVariants));
        OnPropertyChanged(nameof(CanShowInsights));
        OnPropertyChanged(nameof(HasProvider));
        OnPropertyChanged(nameof(PopoverBusy));
        OnPropertyChanged(nameof(ShowBusyProgress));
        OnPropertyChanged(nameof(HasAppliedQuickInsightEdits));
        OnPropertyChanged(nameof(HasCachedQuickInsightsIndicator));
        OnPropertyChanged(nameof(QuickInsightsTip));
        InsightsCommand.NotifyCanExecuteChanged();
        RefreshInsightsCommand.NotifyCanExecuteChanged();
    }

    internal void ClearInsights(bool cancelInFlight = true)
    {
        var wasBusy = InsightsBusy;
        var wasApplying = ApplyInsightBusy;
        insightsGen++;
        applyInsightGen++;
        hasFullInsightsScan = false;
        if (cancelInFlight)
        {
            if (wasBusy) coordinator.CancelInsights();
            if (wasApplying) coordinator.CancelApplyInsight();
        }
        InsightsBusy = false;
        ApplyInsightBusy = false;
        ClearActiveQuickApplyingAlt();
        PopoverInsight = null;
        Insights = [];
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsStatus = "";
    }

    internal void CancelInsightsInFlight()
    {
        var wasInsights = InsightsBusy;
        var wasApplying = ApplyInsightBusy;
        if (wasInsights)
        {
            insightsGen++;
            coordinator.CancelInsights();
            InsightsBusy = false;
            InsightsStatus = "";
            InsightsFailed = false;
            if (PopoverInsight is null) InsightsVisible = false;
        }
        if (wasApplying)
        {
            applyInsightGen++;
            coordinator.CancelApplyInsight();
            ApplyInsightBusy = false;
            ClearActiveQuickApplyingAlt();
            Status = Loc.T("VM_Translate_VariantApplyCancelled");
            IsError = false;
        }
    }

    void SyncQuickInsightsGlossaryState()
    {
        if (Insights.Count == 0) return;
        var fromIso = SourceSelected?.Iso is { Length: > 0 } s && s != "auto"
            ? s
            : (detectedIso.Length > 0 ? detectedIso : "auto");
        var toIso = TargetSelected?.Iso ?? lastTargetIso;
        foreach (var item in Insights)
        {
            if (item is null) continue;
            item.SyncActiveState();
            item.SyncGlossaryState(settings.Options.Glossary, fromIso, toIso);
        }
    }

    static void EnsureQuickOriginalPopulated(IEnumerable<WordInsight> items)
    {
        foreach (var item in items)
        {
            if (item is not null && string.IsNullOrEmpty(item.Original) && !string.IsNullOrEmpty(item.Current))
                item.Original = item.Current;
        }
    }

    bool CheckQuickExtrasSecretBlocked(string what, string source, string output, ProviderRoute route)
    {
        if (!settings.ShouldProtectSecrets(isQuickTranslate: true, route.BaseUrl))
            return false;
        var opts = settings.BuildSecretGuardOptions();
        var sourceAllowed = secretGuard.IsAllowed(source);
        if (!sourceAllowed && SecretGuard.Detect(source, opts) is { } det)
        {
            Status = Loc.T("VM_Translate_ExtrasSecretBlocked", what, det.FormatSummary());
            IsError = false;
            return true;
        }
        if (SecretGuard.Detect(output, opts) is { } outDet &&
            (!sourceAllowed || TranslateViewModel.HasNewOutputSecret(source, output, outDet)))
        {
            Status = Loc.T("VM_Translate_ExtrasOutputSecretBlocked", what, outDet.FormatSummary());
            IsError = false;
            return true;
        }
        return false;
    }

    WordInsight? FindQuickCachedInsight(IReadOnlyList<WordInsight> pool, string phrase, bool fromOutput, int outputStart)
    {
        var trimmed = InsightMatcher.NormalizePhraseEdgePunctuation(phrase);
        if (trimmed.Length == 0) return null;
        if (fromOutput)
            return InsightMatcher.FindByOutputPhrase(pool, OutputText ?? "", trimmed, outputStart);
        return pool.FirstOrDefault(i => i is not null &&
            string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(i.Word), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public void SelectPopoverInsight(WordInsight insight)
    {
        PopoverInsight = insight;
        InsightsFailed = false;
        InsightsStatus = "";
        SyncQuickInsightsGlossaryState();
    }

    public void CancelPopoverInsights()
    {
        if (PopoverBusy) CloseInsights();
    }

    [RelayCommand]
    void CloseInsights()
    {
        var wasBusy = InsightsBusy;
        var wasApplying = ApplyInsightBusy;
        insightsGen++;
        applyInsightGen++;
        if (wasBusy) coordinator.CancelInsights();
        if (wasApplying) coordinator.CancelApplyInsight();
        InsightsBusy = false;
        ApplyInsightBusy = false;
        ClearActiveQuickApplyingAlt();
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsStatus = "";
        if (wasApplying)
        {
            Status = Loc.T("VM_Translate_VariantApplyCancelled");
            IsError = false;
        }
    }

    public bool CanOpenPhraseInsights(string? phrase, bool fromOutput, int outputStart = -1)
    {
        var trimmed = phrase?.Trim() ?? "";
        if (trimmed.Length == 0 || !HasOutput || IsBusy || InsightsBusy || ApplyInsightBusy || IsOutputStale)
            return false;
        if (CanAskInsights) return true;
        var pool = Insights.Count > 0 ? Insights : (lastEntry?.Insights ?? []);
        return FindQuickCachedInsight(pool, trimmed, fromOutput, outputStart) is not null;
    }

    [RelayCommand(CanExecute = nameof(CanOpenOrToggleInsights))]
    public Task InsightsAsync() => InsightsCoreAsync(focusPhrase: null, focusIsFromOutput: false, forceRefresh: false);

    [RelayCommand(CanExecute = nameof(CanAskInsights))]
    public Task RefreshInsightsAsync() => InsightsCoreAsync(focusPhrase: null, focusIsFromOutput: false, forceRefresh: true);

    public Task InsightsForPhraseAsync(string phrase, bool fromOutput, int outputStart = -1)
    {
        var trimmed = InsightMatcher.TrimSelectedPhrase(phrase);
        if (trimmed.Length == 0) return Task.CompletedTask;
        if (outputStart >= 0) outputStart += phrase!.IndexOf(trimmed, StringComparison.Ordinal); // past an opening quote
        if (trimmed.Length > TranslateViewModel.MaxFocusPhraseChars)
        {
            Status = Loc.T("VM_Translate_SelectionTooLongForInsights", TranslateViewModel.MaxFocusPhraseChars);
            IsError = false;
            return Task.CompletedTask;
        }
        return InsightsCoreAsync(focusPhrase: trimmed, focusIsFromOutput: fromOutput, forceRefresh: false, outputStart);
    }

    async Task InsightsCoreAsync(string? focusPhrase, bool focusIsFromOutput, bool forceRefresh, int outputStart = -1)
    {
        if (disposed || !HasOutput || IsBusy || InsightsBusy || ApplyInsightBusy || IsOutputStale) return;
        var source = SourceText?.Trim() ?? "";
        var output = OutputText?.Trim() ?? "";
        if (source.Length == 0 || output.Length == 0) return;

        var isRepeatOfFailed = InsightsFailed && isFailureOfFullScan;
        if (!forceRefresh && focusPhrase is null && InsightsVisible && !isRepeatOfFailed && (hasFullInsightsScan || !settings.HasProvider))
        {
            InsightsVisible = false;
            return;
        }

        var (fromIso, toIso) = InsightLanguages();

        // Materialize persisted insights once so we never deserialize HistoryEntry.Insights multiple times.
        if (Insights.Count == 0 && lastEntry?.Insights is { Count: > 0 } cachedInsights)
        {
            EnsureQuickOriginalPopulated(cachedInsights);
            hasFullInsightsScan = cachedInsights.Exists(i => i is { FromFullScan: true });
            foreach (var item in cachedInsights)
            {
                if (item is null) continue;
                item.SyncActiveState();
                item.SyncGlossaryState(settings.Options.Glossary, fromIso, toIso);
            }
            Insights = cachedInsights;
        }

        if (!forceRefresh && focusPhrase is null && !InsightsVisible && Insights.Count > 0 && (hasFullInsightsScan || !settings.HasProvider))
        {
            SyncQuickInsightsGlossaryState();
            PopoverInsight ??= Insights[0];
            InsightsFailed = false;
            InsightsStatus = "";
            InsightsVisible = true;
            return;
        }

        if (!forceRefresh && focusPhrase is not null && FindQuickCachedInsight(Insights, focusPhrase, focusIsFromOutput, outputStart) is { } matchedCached)
        {
            if (focusIsFromOutput && outputStart >= 0)
                InsightTracker.PointAt(matchedCached, OutputText ?? "", outputStart, focusPhrase.Length);
            SyncQuickInsightsGlossaryState();
            PopoverInsight = matchedCached;
            InsightsFailed = false;
            InsightsStatus = "";
            InsightsVisible = true;
            return;
        }

        if (!settings.HasProvider) return;
        var route = settings.InsightsRoute(ActiveRoute);
        if (CheckQuickExtrasSecretBlocked(Loc.T("VM_Translate_ExtrasWhatInsights"), source, output, route))
            return;

        var entry = lastEntry;
        var isRescan = forceRefresh || hasFullInsightsScan;
        var myGen = ++insightsGen;
        var reqOptions = BuildQuickInsightOptions(fromIso, toIso, route, focusPhrase, focusIsFromOutput);
        var sent = focusPhrase is null
            ? ParagraphPair.Whole(source, output)
            : ParagraphPair.ForLookup(source, OutputText ?? "", focusPhrase, focusIsFromOutput, outputStart);

        // On a refresh the old insights and the shown word stay until the new ones arrive: the request may fail.
        if (forceRefresh) InsightPick = null;
        else PopoverInsight = null;
        InsightsFailed = false;
        InsightsStatus = focusPhrase is not null
            ? Loc.T("VM_Translate_AskingInsightsForPhrase", focusPhrase)
            : Loc.T("VM_Translate_AskingInsights");
        InsightsBusy = true;
        InsightsVisible = true; // last: the card opens on this and needs something to show

        try
        {
            var fetched = await BilledQuickAsync(entry, (reqOptions.ReferenceText ?? "") + sent.Source + sent.Output, route, onUsage => coordinator.InsightsAsync(
                sent.Source, sent.Output, fromIso, toIso, onUsage, routeOverride: route, insightOptions: reqOptions));

            if (disposed || myGen != insightsGen) return;

            foreach (var item in fetched)
            {
                if (item is null) continue;
                if (string.IsNullOrEmpty(item.Original)) item.Original = item.Current;
                if (focusPhrase is null) item.FromFullScan = true;
                item.SyncActiveState();
                item.SyncGlossaryState(settings.Options.Glossary, fromIso, toIso);
            }

            List<WordInsight> next;
            if (focusPhrase is not null)
            {
                if (focusIsFromOutput && outputStart >= 0 && fetched.Count > 0) // an edit would have cancelled the lookup
                    InsightTracker.BindToSelection(fetched[0], OutputText ?? "", focusPhrase, outputStart);
                next = fetched.Count > 0
                    ? TranslateViewModel.MergeFocusedInsights(Insights, fetched)
                    : Insights;
            }
            else
            {
                next = TranslateViewModel.MergeFullScan(Insights, fetched, output, isRescan);
                foreach (var item in next)
                    if (item is not null) item.FromFullScan = true;
                hasFullInsightsScan = true;
            }

            if (settings.SaveExtras && entry is not null && history is not null && next.Count > 0)
                history.SaveInsights(entry, next);

            var shown = PopoverInsight;
            Insights = next;
            PopoverInsight = focusPhrase is not null
                ? fetched.FirstOrDefault()
                : (shown is null ? null : TranslateViewModel.FindUpdated(next, shown)) ?? next.FirstOrDefault();
            if (fetched.Count > 0)
            {
                InsightsStatus = "";
                InsightsVisible = true;
            }
            else
            {
                InsightsStatus = focusPhrase is not null
                    ? Loc.T("VM_Translate_NoInsightsForPhrase", focusPhrase)
                    : Loc.T("VM_Translate_NoInsights");
            }
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myGen == insightsGen)
            {
                InsightsStatus = "";
                if (PopoverInsight is null) InsightsVisible = false;
            }
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == insightsGen)
            {
                InsightsFailed = true;
                isFailureOfFullScan = focusPhrase is null;
                InsightsStatus = ProviderErrors.StatusMessage(
                    ex, Loc.T("VM_Translate_WhatInsightsCap"), ProviderErrors.SafeUrl(() => route.BaseUrl));
            }
        }
        finally
        {
            if (myGen == insightsGen)
                InsightsBusy = false;
        }
    }

    static bool IsQuickAlreadyActiveVariant(WordInsight? insight, string text)
    {
        if (insight is null) return false;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        if (!string.IsNullOrWhiteSpace(insight.Current) &&
            string.Equals(insight.Current.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(insight.ActiveVariant) &&
            string.Equals(insight.ActiveVariant.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public async Task<bool> ApplyInsightVariantAsync(
        WordInsight? insight, string text, bool useAi = false, bool fromPopover = false,
        int selectionStart = 0, int selectionEnd = 0)
    {
        if (disposed || !CanApplyInsight || string.IsNullOrEmpty(text)) return false;
        var isAdjusting = useAi && IsQuickAlreadyActiveVariant(insight, text);
        if (!isAdjusting && IsQuickAlreadyActiveVariant(insight, text)) return false;
        if (insight is not null && TranslateViewModel.IsOriginalPhrase(insight, text) && TryRestoreTextBefore(insight))
        {
            ShowInCard(fromPopover, "");
            return true;
        }
        if (!useAi || !settings.HasProvider)
            return ApplyInsightVariantLocal(insight, text, selectionStart, selectionEnd, fromPopover);

        InsightPick = null;
        var source = SourceText?.Trim() ?? "";
        var existing = OutputText;
        var route = ActiveRoute;
        if (CheckQuickExtrasSecretBlocked(Loc.T("VM_Translate_WhatApplyVariant"), source, existing, route))
            return false;
        var start = -1;
        if (insight is not null) InsightTracker.TakeCurrentFromSelection(insight, existing, selectionStart, selectionEnd);
        if (insight is not null && !InsightTracker.TryFindTarget(existing, insight, selectionStart, selectionEnd, out start) &&
            AskWhichWord(insight, text, useAi: true))
            return false;
        if (start >= 0) (selectionStart, selectionEnd) = (start, start + insight!.Current.Trim().Length);
        var sent = ParagraphPair.ForRewrite(source, existing, insight, start);
        var target = InsightAiTarget.For(sent.Output, insight, start - sent.OutputStart);
        var entry = lastEntry;
        var myGen = ++applyInsightGen;
        var (fromIso, toIso) = InsightLanguages();

        var targetAlt = insight?.Alternatives.FirstOrDefault(a =>
            a is not null && string.Equals(a.Text.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase));
        ClearActiveQuickApplyingAlt();
        if (targetAlt is not null)
        {
            targetAlt.IsApplying = true;
            activeQuickApplyingAlt = targetAlt;
        }
        ApplyInsightBusy = true;
        Status = Loc.T("VM_Translate_ApplyingVariant");
        IsError = false;
        ShowInCard(fromPopover, Status);
        try
        {
            var updated = await BilledQuickAsync(entry, sent.Source + sent.Output, route, onUsage => coordinator.ApplyInsightAsync(
                sent.Source, sent.Output, insight?.Word ?? "", insight?.Current ?? "", text,
                fromIso, toIso, onUsage, routeOverride: route, targetSpot: target.Spot));

            if (disposed || myGen != applyInsightGen) return false;
            if (OutputText != existing) // Ctrl+Z works even while the box is read-only; keep what the user has now
            {
                Status = Loc.T("VM_Translate_VariantApplyCancelled");
                ShowInCard(fromPopover, "");
                return false;
            }
            var trimmedUpdated = updated?.Trim() ?? "";
            if (trimmedUpdated.Length == 0 || string.Equals(trimmedUpdated, sent.Output, StringComparison.Ordinal))
            {
                if (isAdjusting)
                {
                    Status = Loc.T("VM_Translate_NothingToAdjust");
                    ShowInCard(fromPopover, Status);
                    return false;
                }
                return ApplyInsightVariantLocal(insight, text, selectionStart, selectionEnd, fromPopover);
            }
            if (!target.IsChangedIn(trimmedUpdated, text, isAdjusting) || (isAdjusting && target.BringsBack(trimmedUpdated, insight!.Original, text)))
            {
                Status = Loc.T("VM_Translate_AiChangedOtherWord");
                ShowInCard(fromPopover, Status);
                return false;
            }

            var isReverting = TranslateViewModel.IsOriginalPhrase(insight, text);
            var rendered = target.FindRendered(trimmedUpdated, text);
            if (isReverting) rendered = rendered with { Text = text };
            rendered = rendered with { Start = rendered.Start + sent.OutputStart };
            if (start >= 0) insight!.OutputStart = start; // a revert brings the known place back too
            ApplyQuickOutputMutation(entry, insight, rendered, sent.PutBack(existing, trimmedUpdated), activeVariant: isReverting ? "" : text);
            Status = isReverting ? Loc.T("VM_Translate_RevertedWord", insight!.Word) : Loc.T("VM_Translate_AppliedVariant");
            IsError = false;
            ShowInCard(fromPopover, "");
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myGen == applyInsightGen)
            {
                Status = Loc.T("VM_Translate_VariantApplyCancelled");
                ShowInCard(fromPopover, "");
            }
            return false;
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == applyInsightGen)
            {
                ShowQuickProviderError(Loc.T("VM_Translate_WhatApplyVariant"), ex, route);
                ShowInCard(fromPopover, Status, failed: true);
            }
            return false;
        }
        finally
        {
            if (myGen == applyInsightGen)
            {
                if (ReferenceEquals(activeQuickApplyingAlt, targetAlt))
                    ClearActiveQuickApplyingAlt();
                ApplyInsightBusy = false;
            }
            if (insight is not null) InsightTracker.ForgetSelectedWord(insight);
        }
    }

    /// <summary>Lets the model fit the words around the variant that is already in the translation.</summary>
    public Task<bool> AdjustPhraseAsync(WordInsight? insight, bool fromPopover = false) =>
        insight is { CanRevertWord: true, IsMissing: false }
            ? ApplyInsightVariantAsync(insight, insight.AppliedVariant, useAi: true, fromPopover)
            : Task.FromResult(false);

    public async Task<bool> RevertInsightWordAsync(
        WordInsight? insight, bool fromPopover = false, int selectionStart = 0, int selectionEnd = 0)
    {
        if (insight is null || !insight.CanRevertWord) return false;
        var original = insight.Original;
        var applied = await ApplyInsightVariantAsync(insight, original, insight.NeedsAiToRevert, fromPopover, selectionStart, selectionEnd);
        if (applied)
        {
            Status = Loc.T("VM_Translate_RevertedWord", insight.Word);
            IsError = false;
        }
        return applied;
    }

    /// <summary>Requests more variants for one word and appends them in place. Returns their number.</summary>
    public async Task<int> MoreInsightVariantsAsync(
        WordInsight? insight, InsightSteering steering = InsightSteering.None, bool fromPopover = false)
    {
        if (disposed || insight is null || !CanAskMoreVariants) return 0;
        var source = SourceText?.Trim() ?? "";
        var output = OutputText.Trim();
        if (source.Length == 0) return 0;
        var route = settings.InsightsRoute(ActiveRoute);
        if (CheckQuickExtrasSecretBlocked(Loc.T("VM_Translate_ExtrasWhatInsights"), source, output, route))
            return 0;

        var entry = lastEntry;
        var myGen = ++insightsGen;
        var (fromIso, toIso) = InsightLanguages();
        var options = InsightVariants.BuildRequest(BuildQuickInsightOptions(fromIso, toIso, route), insight, steering);
        var sent = ParagraphPair.ForMoreVariants(source, OutputText, insight, options);
        var addedCount = 0;
        Status = Loc.T("VM_Translate_AskingMoreVariants", insight.Word);
        IsError = false;
        ShowInCard(fromPopover, Status);
        InsightsBusy = true;
        try
        {
            var fetched = await BilledQuickAsync(entry, (options.ReferenceText ?? "") + sent.Source + sent.Output, route, onUsage => coordinator.InsightsAsync(
                sent.Source, sent.Output, fromIso, toIso, onUsage, routeOverride: route, insightOptions: options));

            if (disposed || myGen != insightsGen) return 0;

            addedCount = InsightVariants.AddFrom(fetched, insight);
            if (addedCount > 0)
            {
                insight.SyncActiveState();
                insight.SyncGlossaryState(settings.Options.Glossary, fromIso, toIso);
                if (settings.SaveExtras && entry is not null && history is not null)
                    history.SaveInsights(entry, Insights);
                Status = Loc.T("VM_Translate_AddedMoreVariants", addedCount, insight.Word);
                ShowInCard(fromPopover, "");
            }
            else
            {
                Status = Loc.T("VM_Translate_NoMoreVariants", insight.Word);
                ShowInCard(fromPopover, Status);
            }
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myGen == insightsGen)
            {
                Status = Loc.T("VM_Translate_InsightsCancelled");
                ShowInCard(fromPopover, "");
            }
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == insightsGen)
            {
                ShowQuickProviderError(Loc.T("VM_Translate_WhatInsightsCap"), ex, route);
                ShowInCard(fromPopover, Status, failed: true);
            }
        }
        finally
        {
            if (myGen == insightsGen)
                InsightsBusy = false;
        }
        return addedCount;
    }

    /// <summary>Adds or removes a <c>Word → Variant</c> rule of the Glossary for the current language pair.</summary>
    public bool SaveInsightToGlossary(WordInsight? insight, Alternative? variant)
    {
        var src = insight?.Word?.Trim() ?? "";
        var tgt = variant?.Text?.Trim() ?? "";
        if (src.Length == 0 || tgt.Length == 0) return false;
        return ToggleGlossaryRule(
            (glossary, from, to) => InsightGlossary.ToggleTranslateAs(glossary, src, tgt, from, to),
            src, Loc.T("VM_Translate_SavedToGlossary", src, tgt));
    }

    /// <summary>Adds or removes a Do-Not-Translate Glossary rule for the word on the current language pair.</summary>
    public bool SaveInsightDoNotTranslate(WordInsight? insight)
    {
        var src = insight?.Word?.Trim() ?? "";
        if (src.Length == 0) return false;
        return ToggleGlossaryRule(
            (glossary, from, to) => InsightGlossary.ToggleDoNotTranslate(glossary, src, from, to),
            src, Loc.T("VM_Translate_SavedDoNotTranslate", src));
    }

    /// <param name="toggle">Changes the rules for a language pair and returns false when it has removed one.</param>
    bool ToggleGlossaryRule(Func<List<GlossaryEntry>, string, string, bool> toggle, string word, string savedStatus)
    {
        var (from, to) = InsightLanguages();
        var failed = false;
        var isSaved = false;
        settingsService.TryMutate(s => isSaved = toggle(s.Options.Glossary, from, to), Loc.T("VM_Translate_GlossarySaveFailed"), m =>
        {
            if (!string.IsNullOrEmpty(m)) { failed = true; Status = m; IsError = true; }
        });

        if (failed) return false;
        Status = isSaved ? savedStatus : Loc.T("VM_Translate_RemovedFromGlossary", word);
        IsError = false;
        return true;
    }

    public Task CopyTextAsync(string text)
    {
        CopyRequested?.Invoke(text);
        Status = Loc.T("VM_Quick_Copied");
        IsError = false;
        return Task.CompletedTask;
    }

    (string From, string To) InsightLanguages()
    {
        var from = SourceSelected?.Iso is { Length: > 0 } s && s != "auto"
            ? s
            : (detectedIso.Length > 0 ? detectedIso : "auto");
        return (from, TargetSelected?.Iso ?? lastTargetIso);
    }

    InsightRequestOptions BuildQuickInsightOptions(
        string from, string to, ProviderRoute route, string? focusPhrase = null, bool focusIsFromOutput = false)
    {
        var referenceText = HasContext ? PrepareReferenceTextForRoute(route.BaseUrl, updateNotice: false) : "";
        return new InsightRequestOptions(
            MaxWords: settings.InsightsMaxWords,
            VariantsPerWord: settings.InsightsVariantsPerWord,
            ExplanationLanguage: Prompts.ResolveInsightExplanationLanguage(
                settings.InsightsExplanationLanguage, from, to, Loc.Instance.CurrentCode),
            FocusPhrase: focusPhrase,
            FocusIsFromOutput: focusIsFromOutput,
            StyleContext: Prompts.FormatInsightStyleContext(SelectedPreset?.Options),
            ReferenceText: referenceText.Length > 0 ? referenceText : null);
    }

    Task<T> BilledQuickAsync<T>(HistoryEntry? entry, string sent, ProviderRoute route, Func<Action<TokenUsage>, Task<T>> send) =>
        TranslationCoordinator.BilledAsync(send, _ => TokenUsage.EstimatedFor(sent, ""), usage => BillQuickExtra(entry, usage, route));

    /// <summary>The provider charges for an extras request even when its answer is not used.</summary>
    void BillQuickExtra(HistoryEntry? entry, TokenUsage usage, ProviderRoute route)
    {
        var cost = Pricing.Cost(usage, route) ?? 0;
        if (entry is null || history is null || !history.AddUsage(entry, usage, cost))
            coordinator.AddPendingUsage(usage, route);
    }

    void ShowQuickProviderError(string what, Exception ex, ProviderRoute route)
    {
        Status = ProviderErrors.StatusMessage(ex, what, ProviderErrors.SafeUrl(() => route.BaseUrl));
        StatusDetail = ex.Message;
        StatusSettingsTab = ProviderErrors.SettingsTabFor(ex);
        IsError = true;
    }

    /// <summary>Shows a message of a request in the card too, when the request was started there.</summary>
    void ShowInCard(bool fromPopover, string message, bool failed = false)
    {
        if (!fromPopover) return;
        InsightsFailed = failed;
        isFailureOfFullScan = false;
        InsightsStatus = message;
    }

    bool ApplyInsightVariantLocal(WordInsight? insight, string text, int selectionStart, int selectionEnd, bool fromPopover)
    {
        InsightPick = null;
        if (insight is null) return false;
        var output = OutputText ?? "";
        if (!InsightMatcher.TryApplyVariant(output, insight, text, selectionStart, selectionEnd, out var result))
        {
            if (AskWhichWord(insight, text, useAi: false)) return false;
            Status = Loc.T(insight.HasCurrent ? "VM_Translate_InsightWordMissing" : "VM_Translate_SelectPhraseToReplace");
            IsError = false;
            ShowInCard(fromPopover, Status);
            return false;
        }
        var isReverting = TranslateViewModel.IsOriginalPhrase(insight, text);
        var rendered = new RenderedVariant(result.AppliedText, result.NewCaret - result.AppliedText.Length);
        ApplyQuickOutputMutation(lastEntry, insight, rendered, result.UpdatedText, activeVariant: isReverting ? "" : text);
        Status = isReverting ? Loc.T("VM_Translate_RevertedWord", insight.Word) : result.StatusMessage;
        IsError = false;
        ShowInCard(fromPopover, "");
        return true;
    }

    bool AskWhichWord(WordInsight insight, string text, bool useAi)
    {
        var places = InsightTracker.FindPlaces(OutputText ?? "", insight);
        if (places.Count == 0) return false;
        InsightPick = new InsightPick(insight, text, useAi, places);
        Status = "";
        IsError = false;
        return true;
    }

    public string InsightPickHint => InsightPick is { } pick
        ? Loc.T("VM_Translate_PickInsightWord", pick.Insight.Current.Trim(), pick.Places.Count)
        : "";

    partial void OnInsightPickChanged(InsightPick? value) => OnPropertyChanged(nameof(InsightPickHint));

    /// <summary>Finishes the replacement that waits in <see cref="InsightPick"/> with the word the user clicked.</summary>
    public async Task<bool> PickInsightPlaceAsync(int start)
    {
        if (InsightPick is not { } pick || !CanApplyInsight) return false;
        pick.Insight.OutputStart = start;
        var applied = await ApplyInsightVariantAsync(pick.Insight, pick.Text, pick.UseAi);
        if (!applied) pick.Insight.OutputStart = null; // the click was meant for this attempt only
        return applied;
    }

    /// <summary>Set by the view: changes the text through its text box, so that Ctrl+Z can undo the change.</summary>
    internal Action<string>? ReplaceOutputInBox { get; set; }

    [RelayCommand]
    public void CancelInsightPick()
    {
        if (InsightPick is null) return;
        InsightPick = null;
        Status = Loc.T("VM_Translate_VariantApplyCancelled");
        IsError = false;
    }

    void ApplyQuickOutputMutation(HistoryEntry? entry, WordInsight? insight, RenderedVariant rendered, string updatedOutput, string activeVariant)
    {
        var before = OutputText ?? "";
        InsightTracker.OnReplacing(LoadedQuickInsights(), before);
        SetQuickOutputUndoable(updatedOutput);
        InsightTracker.OnReplaced(LoadedQuickInsights(), insight, before, updatedOutput, rendered, activeVariant);
        SaveQuickOutputMutation(entry, updatedOutput);
    }

    /// <summary>Reverts the word by putting the previous translation back, when nothing else has changed since.</summary>
    bool TryRestoreTextBefore(WordInsight insight)
    {
        if (InsightTracker.FindTextBefore(insight, OutputText ?? "") is not { } textBefore) return false;
        SetQuickOutputUndoable(textBefore);
        InsightTracker.OnTextBeforeRestored(LoadedQuickInsights(), insight, textBefore);
        SaveQuickOutputMutation(lastEntry, textBefore);
        Status = Loc.T("VM_Translate_RevertedWord", insight.Word);
        IsError = false;
        return true;
    }

    IEnumerable<WordInsight> LoadedQuickInsights() => Insights.Where(i => i is not null);

    void SetQuickOutputUndoable(string text)
    {
        outputDirty = false;
        Cts.CancelAndDispose(ref outputSaveCts);
        suppressQuickOutputEdit = true;
        try
        {
            ReplaceOutputInBox?.Invoke(text);
            OutputText = text; // already there after the box, unless there is no view
        }
        finally { suppressQuickOutputEdit = false; }
    }

    void SaveQuickOutputMutation(HistoryEntry? entry, string output)
    {
        NotifyQuickInsightIndicatorsChanged();
        if (entry is null || history is null) return;
        history.SaveOutput(entry, output);
        if (settings.SaveExtras && Insights.Count > 0)
            history.SaveInsights(entry, Insights);
    }

    void FollowManualQuickInsightEdits(string before, string after)
    {
        var changed = false;
        foreach (var insight in Insights)
            if (insight is not null && InsightTracker.FollowManualEdit(insight, before, after)) changed = true;
        if (changed)
            NotifyQuickInsightIndicatorsChanged();
    }
}
