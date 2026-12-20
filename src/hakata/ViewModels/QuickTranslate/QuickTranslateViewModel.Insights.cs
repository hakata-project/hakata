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

    public bool HasInsightsStatus => !string.IsNullOrEmpty(InsightsStatus);
    public bool HasInsightsStatusNonError => HasInsightsStatus && !InsightsFailed;
    public bool HasInsightsError => HasInsightsStatus && InsightsFailed;
    public bool HasInsightsItems => Insights.Count > 0;
    public bool HasAppliedQuickInsightEdits => !IsOutputStale && Insights.Any(i => i is { CanRevertWord: true });
    public bool HasCachedQuickInsightsIndicator => !InsightsVisible && !IsOutputStale && Insights.Count > 0;
    public bool CanAskInsights =>
        HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale && settings.HasProvider;
    public bool CanOpenOrToggleInsights =>
        CanAskInsights || (HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale && Insights.Count > 0);
    public bool CanApplyQuickInsight =>
        HasOutput && !IsBusy && !InsightsBusy && !ApplyInsightBusy && !IsOutputStale;
    public bool ShowBusyProgress => IsBusy || ApplyInsightBusy || Speak?.IsFetching == true;
    public bool UsesSmartInsightApply => settings.InsightsApplyMode == InsightApplyMode.SmartAi;

    public bool UseSmartInsightApply
    {
        get => settings.InsightsApplyMode == InsightApplyMode.SmartAi;
        set
        {
            var next = value ? InsightApplyMode.SmartAi : InsightApplyMode.InstantLocal;
            if (settings.InsightsApplyMode == next) return;
            settingsService.TryMutate(s => s.InsightsApplyMode = next, Loc.T("VM_Translate_SettingsSaveFailed"), m =>
            {
                if (!string.IsNullOrEmpty(m)) { Status = m; IsError = true; }
            });
            Notify(nameof(UsesSmartInsightApply), nameof(UseSmartInsightApply), nameof(InsightApplyModeLabel), nameof(InsightApplyModeTip));
        }
    }

    public string InsightApplyModeLabel => UseSmartInsightApply
        ? Loc.T("Workspace_InsightApplyMode_Smart")
        : Loc.T("Workspace_InsightApplyMode_Local");

    public string InsightApplyModeTip => UseSmartInsightApply
        ? Loc.T("Workspace_InsightApplyMode_SmartTip")
        : Loc.T("Workspace_InsightApplyMode_LocalTip");

    public string QuickInsightsTip
    {
        get
        {
            if (!InsightsVisible && !IsOutputStale && Insights.Count > 0)
            {
                var edited = Insights.Count(i => i is { CanRevertWord: true });
                return edited > 0
                    ? Loc.T("Workspace_InsightsTipReadyEdited", Insights.Count, edited)
                    : Loc.T("Workspace_InsightsTipReady", Insights.Count);
            }
            return Loc.T("Workspace_InsightsTipShortcut");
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

    partial void OnInsightsStatusChanged(string value) =>
        Notify(nameof(HasInsightsStatus), nameof(HasInsightsStatusNonError), nameof(HasInsightsError));
    partial void OnInsightsFailedChanged(bool value) =>
        Notify(nameof(HasInsightsStatusNonError), nameof(HasInsightsError));
    partial void OnInsightsChanged(List<WordInsight> value) => NotifyQuickInsightIndicatorsChanged();
    partial void OnInsightsVisibleChanged(bool value) => Notify(nameof(HasCachedQuickInsightsIndicator), nameof(QuickInsightsTip));

    partial void OnInsightsBusyChanged(bool value) => NotifyQuickInsightsCanExecute();
    partial void OnApplyInsightBusyChanged(bool value) => NotifyQuickInsightsCanExecute();

    void NotifyQuickInsightsCanExecute()
    {
        OnPropertyChanged(nameof(CanAskInsights));
        OnPropertyChanged(nameof(CanOpenOrToggleInsights));
        OnPropertyChanged(nameof(CanApplyQuickInsight));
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
            if (Insights.Count == 0) InsightsVisible = false;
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

    static WordInsight? FindQuickCachedInsight(IReadOnlyList<WordInsight> pool, string phrase, bool fromOutput)
    {
        var trimmed = InsightMatcher.NormalizePhraseEdgePunctuation(phrase);
        if (trimmed.Length == 0) return null;
        foreach (var insight in pool)
        {
            if (insight is null) continue;
            if (!fromOutput)
            {
                if (string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.Word), trimmed, StringComparison.OrdinalIgnoreCase))
                    return insight;
            }
            else
            {
                if (string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.Current), trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.Original), trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(insight.ActiveVariant), trimmed, StringComparison.OrdinalIgnoreCase) ||
                    insight.Alternatives.Any(a => a is not null && string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(a.Text), trimmed, StringComparison.OrdinalIgnoreCase)))
                    return insight;
            }
        }
        return null;
    }

    internal void PromoteInsightToTop(WordInsight? target)
    {
        if (target is null || !Insights.Contains(target) || Insights.Count <= 1 || ReferenceEquals(Insights[0], target)) return;
        var reordered = new List<WordInsight>(Insights.Count) { target };
        foreach (var item in Insights)
            if (!ReferenceEquals(item, target)) reordered.Add(item);
        Insights = reordered;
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

    public bool CanOpenPhraseInsights(string? phrase, bool fromOutput)
    {
        var trimmed = phrase?.Trim() ?? "";
        if (trimmed.Length == 0 || !HasOutput || IsBusy || InsightsBusy || ApplyInsightBusy || IsOutputStale)
            return false;
        if (CanAskInsights) return true;
        var pool = Insights.Count > 0 ? Insights : (lastEntry?.Insights ?? []);
        return FindQuickCachedInsight(pool, trimmed, fromOutput) is not null;
    }

    [RelayCommand(CanExecute = nameof(CanOpenOrToggleInsights))]
    public Task InsightsAsync() => InsightsCoreAsync(focusPhrase: null, focusIsFromOutput: false, forceRefresh: false);

    [RelayCommand(CanExecute = nameof(CanAskInsights))]
    public Task RefreshInsightsAsync() => InsightsCoreAsync(focusPhrase: null, focusIsFromOutput: false, forceRefresh: true);

    public Task InsightsForPhraseAsync(string phrase, bool fromOutput)
    {
        var trimmed = phrase?.Trim() ?? "";
        if (trimmed.Length == 0) return Task.CompletedTask;
        if (trimmed.Length > TranslateViewModel.MaxFocusPhraseChars)
        {
            Status = Loc.T("VM_Translate_SelectionTooLongForInsights", TranslateViewModel.MaxFocusPhraseChars);
            IsError = false;
            return Task.CompletedTask;
        }
        return InsightsCoreAsync(focusPhrase: trimmed, focusIsFromOutput: fromOutput, forceRefresh: false);
    }

    async Task InsightsCoreAsync(string? focusPhrase, bool focusIsFromOutput, bool forceRefresh)
    {
        if (disposed || !HasOutput || IsBusy || InsightsBusy || ApplyInsightBusy || IsOutputStale) return;
        var source = SourceText?.Trim() ?? "";
        var output = OutputText?.Trim() ?? "";
        if (source.Length == 0 || output.Length == 0) return;

        if (!forceRefresh && focusPhrase is null && InsightsVisible && !InsightsFailed && (hasFullInsightsScan || !settings.HasProvider))
        {
            InsightsVisible = false;
            return;
        }

        var fromIso = SourceSelected?.Iso is { Length: > 0 } s && s != "auto"
            ? s
            : (detectedIso.Length > 0 ? detectedIso : "auto");
        var toIso = TargetSelected?.Iso ?? lastTargetIso;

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
            InsightsFailed = false;
            InsightsStatus = "";
            InsightsVisible = true;
            return;
        }

        if (!forceRefresh && focusPhrase is not null && FindQuickCachedInsight(Insights, focusPhrase, focusIsFromOutput) is { } matchedCached)
        {
            PromoteInsightToTop(matchedCached);
            SyncQuickInsightsGlossaryState();
            InsightsFailed = false;
            InsightsStatus = "";
            InsightsVisible = true;
            return;
        }

        if (!settings.HasProvider) return;
        var route = ActiveRoute;
        if (CheckQuickExtrasSecretBlocked(Loc.T("VM_Translate_ExtrasWhatInsights"), source, output, route))
            return;

        var entry = lastEntry;
        var priorFocused = !forceRefresh && focusPhrase is null && !hasFullInsightsScan ? Insights : [];
        var myGen = ++insightsGen;
        var styleOptions = SelectedPreset?.Options;
        var reqOptions = new InsightRequestOptions(
            MaxWords: settings.InsightsMaxWords,
            VariantsPerWord: settings.InsightsVariantsPerWord,
            ExplanationLanguage: Prompts.ResolveInsightExplanationLanguage(
                settings.InsightsExplanationLanguage, fromIso, toIso, Loc.Instance.CurrentCode),
            FocusPhrase: focusPhrase,
            FocusIsFromOutput: focusIsFromOutput,
            StyleContext: Prompts.FormatInsightStyleContext(styleOptions));

        InsightsVisible = true;
        InsightsFailed = false;
        if (forceRefresh)
        {
            hasFullInsightsScan = false;
            Insights = [];
        }
        InsightsStatus = focusPhrase is not null
            ? Loc.T("VM_Translate_AskingInsightsForPhrase", focusPhrase)
            : Loc.T("VM_Translate_AskingInsights");
        InsightsBusy = true;

        try
        {
            TokenUsage? reported = null;
            var fetched = await coordinator.InsightsAsync(
                source, output, fromIso, toIso,
                u => reported = u,
                routeOverride: route,
                insightOptions: reqOptions);

            var usage = reported ?? TokenUsage.EstimatedFor(source + output, "");
            var cost = Pricing.Cost(usage, route) ?? 0;
            if (entry is null || history is null || !history.AddUsage(entry, usage, cost))
                coordinator.AddPendingUsage(usage, route);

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
                next = fetched.Count > 0
                    ? TranslateViewModel.MergeFocusedInsights(Insights, fetched)
                    : Insights;
            }
            else if (priorFocused.Count > 0)
            {
                next = TranslateViewModel.MergeFocusedInsights(priorFocused, fetched);
                foreach (var item in next)
                    if (item is not null) item.FromFullScan = true;
                hasFullInsightsScan = true;
            }
            else
            {
                next = fetched;
                hasFullInsightsScan = true;
            }

            if (settings.SaveExtras && entry is not null && history is not null && next.Count > 0)
                history.SaveInsights(entry, next);

            Insights = next;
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
                if (Insights.Count == 0) InsightsVisible = false;
            }
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == insightsGen)
            {
                InsightsFailed = true;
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
        WordInsight? insight, string text, bool? useAiOverride = null, int selectionStart = 0, int selectionEnd = 0)
    {
        if (disposed || !CanApplyQuickInsight || string.IsNullOrEmpty(text)) return false;
        if (IsQuickAlreadyActiveVariant(insight, text)) return false;
        var useAi = useAiOverride ?? (settings.InsightsApplyMode == InsightApplyMode.SmartAi);
        if (!useAi || !settings.HasProvider)
            return ApplyInsightVariantLocal(insight, text, selectionStart, selectionEnd);

        var source = SourceText?.Trim() ?? "";
        var existing = OutputText;
        var route = ActiveRoute;
        if (CheckQuickExtrasSecretBlocked(Loc.T("VM_Translate_WhatApplyVariant"), source, existing, route))
            return false;
        var entry = lastEntry;
        var myGen = ++applyInsightGen;
        var fromIso = SourceSelected?.Iso is { Length: > 0 } s && s != "auto"
            ? s
            : (detectedIso.Length > 0 ? detectedIso : "auto");
        var toIso = TargetSelected?.Iso ?? lastTargetIso;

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
        try
        {
            TokenUsage? reported = null;
            var updated = await coordinator.ApplyInsightAsync(
                source, existing, insight?.Word ?? "", insight?.Current ?? "", text,
                fromIso, toIso, u => reported = u, routeOverride: route);

            var usage = reported ?? TokenUsage.EstimatedFor(source + existing, updated);
            var cost = Pricing.Cost(usage, route) ?? 0;
            if (entry is null || history is null || !history.AddUsage(entry, usage, cost))
                coordinator.AddPendingUsage(usage, route);

            if (disposed || myGen != applyInsightGen) return false;
            var trimmedUpdated = updated?.Trim() ?? "";
            if (trimmedUpdated.Length == 0 || string.Equals(trimmedUpdated, existing.Trim(), StringComparison.Ordinal))
                return ApplyInsightVariantLocal(insight, text, selectionStart, selectionEnd);

            var isReverting = insight is not null && !string.IsNullOrWhiteSpace(insight.Original) &&
                string.Equals(insight.Original.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase);
            var rendered = isReverting
                ? text
                : InsightMatcher.ExtractSmartAppliedPhrase(existing, trimmedUpdated, text);
            ApplyQuickOutputMutation(entry, insight, rendered, trimmedUpdated, activeVariant: isReverting ? "" : text);
            Status = Loc.T("VM_Translate_AppliedVariant");
            IsError = false;
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myGen == applyInsightGen)
                Status = Loc.T("VM_Translate_VariantApplyCancelled");
            return false;
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == applyInsightGen)
            {
                Status = ProviderErrors.StatusMessage(
                    ex, Loc.T("VM_Translate_WhatApplyVariant"), ProviderErrors.SafeUrl(() => route.BaseUrl));
                StatusDetail = ex.Message;
                StatusSettingsTab = ProviderErrors.SettingsTabFor(ex);
                IsError = true;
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
        }
    }

    public async Task<bool> RevertInsightWordAsync(WordInsight? insight, bool? useAiOverride = null)
    {
        if (insight is null || !insight.CanRevertWord) return false;
        var original = insight.Original;
        var applied = await ApplyInsightVariantAsync(insight, original, useAiOverride);
        if (applied)
        {
            Status = Loc.T("VM_Translate_RevertedWord", insight.Word);
            IsError = false;
        }
        return applied;
    }

    bool ApplyInsightVariantLocal(WordInsight? insight, string text, int selectionStart = 0, int selectionEnd = 0)
    {
        var output = OutputText ?? "";
        var matched = false;
        ReplacementResult result = default;

        if (selectionStart != selectionEnd && SelectionMatchesQuickInsight(output, selectionStart, selectionEnd, insight))
            matched = InsightMatcher.TryApplyVariant(output, insight, text, selectionStart, selectionEnd, out result);
        if (!matched)
            matched = InsightMatcher.TryApplyVariant(output, insight, text, 0, 0, out result);
        if (!matched && selectionStart != selectionEnd)
            matched = InsightMatcher.TryApplyVariant(output, insight, text, selectionStart, selectionEnd, out result);

        if (!matched)
        {
            Status = Loc.T("VM_Translate_SelectPhraseToReplace");
            IsError = false;
            return false;
        }
        var isReverting = insight is not null && !string.IsNullOrWhiteSpace(insight.Original) &&
            string.Equals(insight.Original.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase);
        ApplyQuickOutputMutation(lastEntry, insight, result.AppliedText, result.UpdatedText, activeVariant: isReverting ? "" : text);
        Status = result.StatusMessage;
        IsError = false;
        return true;
    }

    static bool SelectionMatchesQuickInsight(string output, int selStart, int selEnd, WordInsight? insight)
    {
        if (string.IsNullOrEmpty(output) || insight is null) return false;
        var start = Math.Clamp(Math.Min(selStart, selEnd), 0, output.Length);
        var end = Math.Clamp(Math.Max(selStart, selEnd), 0, output.Length);
        if (end <= start) return false;
        var selected = InsightMatcher.NormalizePhraseEdgePunctuation(output[start..end]);
        if (selected.Length == 0) return false;
        if (string.Equals(selected, InsightMatcher.NormalizePhraseEdgePunctuation(insight.Current), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(selected, InsightMatcher.NormalizePhraseEdgePunctuation(insight.Original), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(selected, InsightMatcher.NormalizePhraseEdgePunctuation(insight.ActiveVariant), StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var alt in insight.Alternatives)
            if (alt is not null && string.Equals(selected, InsightMatcher.NormalizePhraseEdgePunctuation(alt.Text), StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    void ApplyQuickOutputMutation(HistoryEntry? entry, WordInsight? insight, string renderedCurrent, string updatedOutput, string activeVariant = "")
    {
        if (insight is not null)
        {
            if (string.IsNullOrWhiteSpace(insight.Original) && !string.IsNullOrWhiteSpace(insight.Current))
                insight.Original = insight.Current;
            insight.Current = renderedCurrent;
            insight.ActiveVariant = activeVariant;
            insight.SyncActiveState();
        }
        NotifyQuickInsightIndicatorsChanged();
        outputDirty = false;
        Cts.CancelAndDispose(ref outputSaveCts);
        suppressQuickOutputEdit = true;
        try { OutputText = updatedOutput; }
        finally { suppressQuickOutputEdit = false; }
        if (entry is not null && history is not null)
        {
            history.SaveOutput(entry, updatedOutput);
            if (settings.SaveExtras && Insights.Count > 0)
                history.SaveInsights(entry, Insights);
        }
    }

    void SyncQuickInsightsWithManualOutputEdit(string output)
    {
        if (Insights.Count == 0) return;
        var changed = false;
        foreach (var insight in Insights)
        {
            if (insight is null) continue;
            var cur = insight.Current.Trim();
            if (cur.Length > 0 && InsightMatcher.TryFindBounded(output, cur, StringComparison.OrdinalIgnoreCase, out _))
                continue;
            var orig = insight.Original.Trim();
            if (orig.Length > 0 && InsightMatcher.TryFindBounded(output, orig, StringComparison.OrdinalIgnoreCase, out _))
            {
                insight.Current = insight.Original;
                insight.ActiveVariant = "";
                insight.SyncActiveState();
                changed = true;
                continue;
            }
            foreach (var alt in insight.Alternatives)
            {
                if (alt is null || string.IsNullOrWhiteSpace(alt.Text)) continue;
                var altText = alt.Text.Trim();
                if (InsightMatcher.TryFindBounded(output, altText, StringComparison.OrdinalIgnoreCase, out _))
                {
                    insight.Current = altText;
                    insight.ActiveVariant = altText;
                    insight.SyncActiveState();
                    changed = true;
                    break;
                }
            }
        }
        if (changed)
            NotifyQuickInsightIndicatorsChanged();
    }
}
