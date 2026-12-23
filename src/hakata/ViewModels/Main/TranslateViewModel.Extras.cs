using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Extras requests (alternatives, word insights, back-translation) and variant application,
/// split out of <see cref="TranslateViewModel"/>.</summary>
public partial class TranslateViewModel
{
    public const int MaxFocusPhraseChars = 160;

    /// <summary>The rewrite in flight replaces the whole translation, so the output box is read-only until it lands.</summary>
    public bool IsApplyingInsight => applyInsightBusy;

    void UpdateExtraBusy()
    {
        IsExtraBusy = alternativesBusy || insightsBusy || backTranslationBusy || applyInsightBusy;
        OnPropertyChanged(nameof(IsApplyingInsight));
    }

    async Task RunExtraAsync(HistoryEntry? entry, Action<bool> setBusy, Func<bool> isCurrent,
        Func<Task> body, Action onCancel, Action<Exception> onError)
    {
        setBusy(true);
        UpdateExtraBusy();
        try
        {
            await body();
        }
        catch (OperationCanceledException)
        {
            if (!disposed && isCurrent() && ReferenceEquals(entry, History.Current)) onCancel();
        }
        catch (Exception ex)
        {
            if (!disposed && isCurrent() && ReferenceEquals(entry, History.Current)) onError(ex);
        }
        finally
        {
            if (isCurrent())
            {
                setBusy(false);
                UpdateExtraBusy();
            }
        }
    }

    InsightRequestOptions BuildInsightOptions(
        string effectiveFrom, string to, string? focusPhrase = null, bool focusIsFromOutput = false,
        IReadOnlyList<string>? excludeVariants = null, InsightSteering steering = InsightSteering.None,
        string? focusSourceWord = null) => new(
        MaxWords: settings.InsightsMaxWords,
        VariantsPerWord: settings.InsightsVariantsPerWord,
        ExplanationLanguage: Prompts.ResolveInsightExplanationLanguage(
            settings.InsightsExplanationLanguage, effectiveFrom, to, Loc.Instance.CurrentCode),
        FocusPhrase: focusPhrase,
        FocusIsFromOutput: focusIsFromOutput,
        StyleContext: Prompts.FormatInsightStyleContext(settings.Options),
        ExcludeVariants: excludeVariants,
        Steering: steering,
        FocusSourceWord: focusSourceWord);

    /// <summary>Syncs active variant highlight and Glossary hit badges across all loaded insights.</summary>
    public void SyncInsightsGlossaryState()
    {
        var from = EffectiveFrom(ResolveSource("auto"));
        var to = ResolveTarget(settings.TargetLang);
        foreach (var insight in Insights)
        {
            if (insight is null) continue;
            insight.SyncActiveState();
            insight.SyncGlossaryState(settings.Options.Glossary, from, to);
        }
        if (PopoverInsight is { } pop)
        {
            pop.SyncActiveState();
            pop.SyncGlossaryState(settings.Options.Glossary, from, to);
        }
    }

    /// <summary>True when opening the inline word popover for <paramref name="phrase"/> can either
    /// show an already-cached insight immediately or start a fresh provider lookup.</summary>
    public bool CanOpenPopoverForPhrase(string? phrase, bool fromOutput, int outputStart = -1)
    {
        var trimmed = phrase?.Trim() ?? "";
        if (trimmed.Length == 0) return false;
        if (FindCachedInsightForPhrase(trimmed, fromOutput, outputStart) is not null) return true;
        return ExtrasEnabled;
    }

    /// <summary>Cancels an in-flight popover-triggered insights lookup or AI variant rewrite when
    /// the user dismisses the floating popover before results arrive, immediately restoring toolbar state.</summary>
    public void CancelPopoverInsights()
    {
        if (!PopoverBusy) return;
        var wasInsights = insightsBusy;
        var wasApplying = applyInsightBusy;
        if (wasInsights)
        {
            insightsGen++;
            if (activeInsightsDismiss is { } dismiss) dismiss.Dismissed = true;
            coordinator.CancelInsights();
            insightsBusy = false;
        }
        if (wasApplying)
        {
            applyInsightGen++;
            coordinator.CancelApplyInsight();
            applyInsightBusy = false;
            ClearActiveApplyingAlt();
        }
        PopoverBusy = false;
        PopoverStatus = "";
        PopoverFailed = false;
        UpdateExtraBusy();
        if (wasInsights) Status = Loc.T("VM_Translate_InsightsCancelled");
        else if (wasApplying) Status = Loc.T("VM_Translate_VariantApplyCancelled");
    }

    /// <summary>Finds an already-loaded (or history-cached) <see cref="WordInsight"/> matching
    /// <paramref name="phrase"/> so the inline word popover can open instantaneously at 0 tokens.
    /// <paramref name="outputStart"/> tells identical words of the translation apart; -1 when it is unknown.</summary>
    public WordInsight? FindCachedInsightForPhrase(string? phrase, bool fromOutput, int outputStart = -1)
    {
        var trimmed = InsightMatcher.NormalizePhraseEdgePunctuation(phrase);
        if (trimmed.Length == 0 || IsStale) return null;

        IEnumerable<WordInsight> pool = Insights.Count > 0
            ? Insights
            : (History.Current?.Insights ?? []);

        if (fromOutput)
            return InsightMatcher.FindByOutputPhrase(pool, OutputText, trimmed, outputStart);
        return pool.FirstOrDefault(i => i is not null &&
            string.Equals(InsightMatcher.NormalizePhraseEdgePunctuation(i.Word), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    void CancelQuietAutoInsights()
    {
        if (!autoInsightsBusy) return;
        insightsGen++;
        if (activeInsightsDismiss is { } dismiss) dismiss.Dismissed = true;
        activeInsightsDismiss = null;
        coordinator.CancelInsights();
        autoInsightsBusy = false;
    }

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task AlternativesAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (!AlternativesVisible && !IsStale && History.Current is { Alternatives.Count: > 0 } cached)
        {
            AlternativesDescription = cached.AlternativesDescription;
            Alternatives = cached.Alternatives;
            AlternativesFailed = false;
            AlternativesVisible = true;
            return;
        }
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatAlternatives"), out var source, out var output, out var from, out var to)) return;
        // the entry whose translation these describe: billed and stored on it even if the panes move on
        var entry = History.Current;
        var myGen = ++alternativesGen;
        var dismiss = new ExtraDismissFlag();
        activeAlternativesDismiss = dismiss;
        AlternativesVisible = true;
        AlternativesFailed = false;
        Alternatives = [];
        AlternativesDescription = Loc.T("VM_Translate_AskingAlternatives", settings.Options.AlternativesCount);
        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        await RunExtraAsync(entry, b => alternativesBusy = b, () => myGen == alternativesGen, async () =>
        {
            var (description, items) = await BilledAsync(entry, source, output, liveRoute, u => coordinator.AlternativesAsync(source, output, effectiveFrom, to, u, routeOverride));
            if (disposed) return;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (settings.SaveExtras && !dismiss.Dismissed && (!sameEntry || myGen == alternativesGen))
                History.SaveAlternatives(entry, description, items);
            if (!sameEntry || myGen != alternativesGen) return; // the panes show another entry or the card was closed
            AlternativesDescription = description;
            Alternatives = items;
            AlternativesVisible = items.Count > 0;
            Status = items.Count == 0
                ? Loc.T("VM_Translate_NoAlternatives")
                : Loc.T("VM_Translate_AlternativesCount", items.Count);
        },
        () =>
        {
            AlternativesDescription = "";
            AlternativesVisible = false;
            Status = Loc.T("VM_Translate_AlternativesCancelled");
        },
        ex =>
        {
            AlternativesFailed = true;
            AlternativesDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatAlternativesCap"), ex, liveRoute);
            ReportProviderError(Loc.T("VM_Translate_AlternativesFailed"), ex);
        });
    }

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public Task InsightsAsync() => InsightsCoreAsync(forceRefresh: false);

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public Task RefreshInsightsAsync() => InsightsCoreAsync(forceRefresh: true);

    async Task InsightsCoreAsync(bool forceRefresh)
    {
        if (IsBusy || IsExtraBusy) return;
        if (!forceRefresh && autoInsightsBusy)
        {
            // Promote the quiet background scan to visible instead of launching a duplicate request.
            autoInsightsBusy = false;
            insightsBusy = true;
            UpdateExtraBusy();
            InsightsVisible = true;
            InsightsFailed = false;
            InsightsDescription = Loc.T("VM_Translate_AskingInsights");
            Status = Loc.T("VM_Translate_ReadingNuance");
            return;
        }
        if (forceRefresh && autoInsightsBusy)
            CancelQuietAutoInsights();
        if (!forceRefresh && InsightsVisible && !InsightsFailed && hasFullInsightsScan)
        {
            InsightsVisible = false;
            return;
        }
        if (!forceRefresh && !InsightsVisible && !IsStale && hasFullInsightsScan)
        {
            if (Insights.Count > 0)
            {
                EnsureOriginalPopulated(Insights);
                InsightsDescription = "";
                SyncInsightsGlossaryState();
                InsightsFailed = false;
                InsightsVisible = true;
                return;
            }
            if (History.Current?.Insights is { Count: > 0 } cachedInsights)
            {
                EnsureOriginalPopulated(cachedInsights);
                InsightsDescription = "";
                Insights = cachedInsights;
                SyncInsightsGlossaryState();
                InsightsFailed = false;
                InsightsVisible = true;
                return;
            }
        }
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatInsights"), out var source, out var output, out var from, out var to)) return;
        // same as alternatives: the entry captured at the start owns the bill, not whatever is current later
        var entry = History.Current;
        var priorInsights = Insights.Count > 0 ? Insights : (entry?.Insights ?? []);
        var isRescan = forceRefresh || hasFullInsightsScan;
        var myGen = ++insightsGen;
        var dismiss = new ExtraDismissFlag();
        activeInsightsDismiss = dismiss;
        InsightsVisible = true;
        InsightsFailed = false;
        if (forceRefresh)
        {
            // The old insights stay in the list until the new ones arrive: the request may fail.
            InsightPick = null;
            PopoverInsight = null;
            PopoverStatus = "";
            PopoverFailed = false;
        }
        InsightsDescription = Loc.T("VM_Translate_AskingInsights");
        Status = Loc.T("VM_Translate_ReadingNuance");
        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        var options = BuildInsightOptions(effectiveFrom, to);
        await RunExtraAsync(entry, b => insightsBusy = b, () => myGen == insightsGen, async () =>
        {
            var insights = await BilledAsync(entry, source, output, liveRoute,
                u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, routeOverride, options));
            if (disposed) return;
            EnsureOriginalPopulated(insights);
            var combined = MergeFullScan(priorInsights, insights, output, isRescan);
            foreach (var item in combined)
                if (item is not null) item.FromFullScan = true;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (settings.SaveExtras && !dismiss.Dismissed && (!sameEntry || myGen == insightsGen))
                History.SaveInsights(entry, combined);
            if (!sameEntry || myGen != insightsGen) return; // the panes show another entry or the card was closed
            hasFullInsightsScan = true;
            InsightsDescription = "";
            Insights = combined;
            SwitchPopoverTo(combined);
            SyncInsightsGlossaryState();
            InsightsVisible = combined.Count > 0;
            Status = combined.Count == 0
                ? Loc.T("VM_Translate_NoInsights")
                : Loc.T("VM_Translate_InsightsCount", combined.Count);
        },
        () =>
        {
            InsightsDescription = "";
            if (Insights.Count == 0) InsightsVisible = false;
            Status = Loc.T("VM_Translate_InsightsCancelled");
        },
        ex =>
        {
            InsightsFailed = true;
            InsightsDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, liveRoute);
            ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
        });
    }

    /// <summary>Requests nuance variants specifically for a user-selected word or short phrase from
    /// either the source or translation box, merging the result into <see cref="Insights"/> without
    /// discarding previously loaded words. Returns the resulting insight (or a cached match immediately).</summary>
    public async Task<WordInsight?> InsightsForPhraseAsync(string phrase, bool fromOutput, bool openCard = true, bool forceRefresh = false, int outputStart = -1)
    {
        var trimmed = InsightMatcher.TrimSelectedPhrase(phrase);
        if (trimmed.Length == 0) return null;
        if (outputStart >= 0) outputStart += phrase!.IndexOf(trimmed, StringComparison.Ordinal); // past an opening quote
        if (trimmed.Length > MaxFocusPhraseChars)
        {
            var msg = Loc.T("VM_Translate_SelectionTooLongForInsights", MaxFocusPhraseChars);
            Status = msg;
            PopoverInsight = null;
            PopoverBusy = false;
            PopoverStatus = msg;
            PopoverFailed = true;
            return null;
        }

        // Materialize persisted insights once into Insights so any cached match returned below is the
        // exact same WordInsight instance (avoiding HistoryEntry.Insights double-deserialization).
        if (Insights.Count == 0 && !IsStale && History.Current?.Insights is { Count: > 0 } historyInsights)
        {
            EnsureOriginalPopulated(historyInsights);
            Insights = historyInsights;
            SyncInsightsGlossaryState();
        }

        if (!forceRefresh && FindCachedInsightForPhrase(trimmed, fromOutput, outputStart) is { } cached)
        {
            cached.SyncActiveState();
            cached.SyncGlossaryState(settings.Options.Glossary, EffectiveFrom(ResolveSource("auto")), ResolveTarget(settings.TargetLang));
            if (fromOutput && outputStart >= 0)
                InsightTracker.PointAt(cached, OutputText, outputStart, trimmed.Length);
            PopoverInsight = cached;
            PopoverBusy = false;
            PopoverFailed = false;
            PopoverStatus = "";
            if (openCard) InsightsVisible = true;
            return cached;
        }

        if (IsBusy || IsExtraBusy) return null;
        if (autoInsightsBusy) CancelQuietAutoInsights();
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatInsights"), out var source, out var output, out var from, out var to))
        {
            PopoverInsight = null;
            PopoverStatus = "";
            PopoverFailed = false;
            return null;
        }

        var entry = History.Current;
        var myGen = ++insightsGen;
        var dismiss = new ExtraDismissFlag();
        activeInsightsDismiss = dismiss;
        PopoverBusy = true;
        PopoverFailed = false;
        PopoverStatus = Loc.T("VM_Translate_AskingInsightsForPhrase", trimmed);
        PopoverInsight = null;
        Status = PopoverStatus;
        if (openCard && !InsightsVisible)
        {
            InsightsVisible = true;
            InsightsFailed = false;
            if (Insights.Count == 0) InsightsDescription = PopoverStatus;
        }

        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        var options = BuildInsightOptions(effectiveFrom, to, focusPhrase: trimmed, focusIsFromOutput: fromOutput);
        var askedOutput = OutputText;
        WordInsight? resultInsight = null;

        await RunExtraAsync(entry, b => { insightsBusy = b; PopoverBusy = b; }, () => myGen == insightsGen, async () =>
        {
            var fetched = await BilledAsync(entry, source, output, liveRoute,
                u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, routeOverride, options));
            if (disposed) return;
            EnsureOriginalPopulated(fetched);
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (fromOutput && outputStart >= 0 && sameEntry && OutputText == askedOutput && fetched.Count > 0)
                InsightTracker.BindToSelection(fetched[0], askedOutput, trimmed, outputStart);
            var existingPool = sameEntry && Insights.Count > 0 ? Insights : (entry?.Insights ?? []);
            var merged = MergeFocusedInsights(existingPool, fetched);
            if (settings.SaveExtras && !dismiss.Dismissed && (!sameEntry || myGen == insightsGen))
                History.SaveInsights(entry, merged);
            if (!sameEntry || myGen != insightsGen) return;

            resultInsight = fetched.FirstOrDefault();
            InsightsDescription = "";
            Insights = merged;
            SyncInsightsGlossaryState();
            if (resultInsight is not null)
            {
                PopoverInsight = resultInsight;
                PopoverStatus = "";
                PopoverFailed = false;
                if (openCard) InsightsVisible = true;
                Status = Loc.T("VM_Translate_InsightsPhraseReady", resultInsight.Word, resultInsight.Alternatives.Count);
            }
            else
            {
                PopoverStatus = Loc.T("VM_Translate_NoInsightsForPhrase", trimmed);
                PopoverFailed = false;
                if (Insights.Count == 0) InsightsVisible = false;
                Status = PopoverStatus;
            }
        },
        () =>
        {
            PopoverStatus = "";
            PopoverFailed = false;
            if (Insights.Count == 0) { InsightsDescription = ""; InsightsVisible = false; }
            Status = Loc.T("VM_Translate_InsightsCancelled");
        },
        ex =>
        {
            var errMsg = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, liveRoute);
            PopoverFailed = true;
            PopoverStatus = errMsg;
            if (Insights.Count == 0) { InsightsFailed = true; InsightsDescription = errMsg; }
            ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
        });

        return resultInsight;
    }

    /// <summary>Requests additional distinct nuance variants for one existing <see cref="WordInsight"/>,
    /// optionally steered toward <see cref="InsightSteering.Formal"/>, <see cref="InsightSteering.Casual"/>,
    /// or <see cref="InsightSteering.Shorter"/>, and appends them in place.</summary>
    public async Task<int> MoreInsightVariantsAsync(
        WordInsight? insight, InsightSteering steering = InsightSteering.None, bool fromPopover = false)
    {
        if (insight is null || IsBusy || IsExtraBusy) return 0;
        if (autoInsightsBusy) CancelQuietAutoInsights();
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatInsights"), out var source, out var output, out var from, out var to)) return 0;

        var entry = History.Current;
        var myGen = ++insightsGen;
        var dismiss = new ExtraDismissFlag();
        activeInsightsDismiss = dismiss;
        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;

        var exclude = new List<string>();
        if (!string.IsNullOrWhiteSpace(insight.Current)) exclude.Add(insight.Current);
        if (!string.IsNullOrWhiteSpace(insight.Original)) exclude.Add(insight.Original);
        foreach (var alt in insight.Alternatives)
            if (alt is not null && !string.IsNullOrWhiteSpace(alt.Text)) exclude.Add(alt.Text);

        // Asked about the source word, the model more often answers for a longer phrase than the one on screen.
        var isOnScreen = insight.HasCurrent && !insight.IsMissing;
        var options = BuildInsightOptions(
            effectiveFrom, to,
            focusPhrase: isOnScreen ? insight.Current : insight.Word,
            focusIsFromOutput: isOnScreen,
            excludeVariants: exclude,
            steering: steering,
            focusSourceWord: isOnScreen ? insight.Word : null);

        var addedCount = 0;
        Status = Loc.T("VM_Translate_AskingMoreVariants", insight.Word);
        if (fromPopover)
        {
            PopoverFailed = false;
            PopoverStatus = Status;
        }

        await RunExtraAsync(entry, b => { insightsBusy = b; if (fromPopover) PopoverBusy = b; }, () => myGen == insightsGen, async () =>
        {
            var fetched = await BilledAsync(entry, source, output, liveRoute,
                u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, routeOverride, options));
            if (disposed) return;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (!sameEntry || myGen != insightsGen) return;

            var existingSet = new HashSet<string>(exclude.Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
            var answer = fetched.FirstOrDefault();
            // Variants for another phrase would repeat or drop the words around this one.
            var isForAnotherPhrase = isOnScreen && answer is { HasCurrent: true } &&
                !string.Equals(answer.Current.Trim(), insight.Current.Trim(), StringComparison.OrdinalIgnoreCase);
            var incoming = answer is null || isForAnotherPhrase ? [] : answer.Alternatives;
            var updatedList = new List<Alternative>(insight.Alternatives);
            foreach (var alt in incoming)
            {
                if (alt is null || string.IsNullOrWhiteSpace(alt.Text)) continue;
                if (!existingSet.Add(alt.Text.Trim())) continue;
                updatedList.Add(alt);
                addedCount++;
            }

            if (addedCount > 0)
            {
                insight.Alternatives = updatedList;
                insight.SyncActiveState();
                insight.SyncGlossaryState(settings.Options.Glossary, effectiveFrom, to);
                if (settings.SaveExtras && !dismiss.Dismissed)
                    History.SaveInsights(entry, Insights);
                Status = Loc.T("VM_Translate_AddedMoreVariants", addedCount, insight.Word);
                if (fromPopover) PopoverStatus = "";
            }
            else
            {
                Status = Loc.T("VM_Translate_NoMoreVariants", insight.Word);
                if (fromPopover)
                {
                    PopoverFailed = false;
                    PopoverStatus = Status;
                }
            }
        },
        () =>
        {
            if (fromPopover) PopoverStatus = "";
            Status = Loc.T("VM_Translate_InsightsCancelled");
        },
        ex =>
        {
            var errMsg = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, liveRoute);
            if (fromPopover)
            {
                PopoverFailed = true;
                PopoverStatus = errMsg;
            }
            ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
        });

        return addedCount;
    }

    static void EnsureOriginalPopulated(IEnumerable<WordInsight> items)
    {
        foreach (var item in items)
        {
            if (item is not null && string.IsNullOrEmpty(item.Original) && !string.IsNullOrEmpty(item.Current))
                item.Original = item.Current;
        }
    }

    /// <summary>A popover opened during a scan has to go on with the insight that is now in the list.</summary>
    void SwitchPopoverTo(List<WordInsight> insights)
    {
        if (PopoverInsight is not { } shown || insights.Contains(shown)) return;
        // Different words may have been replaced with the same one, only their originals tell them apart.
        var matches = insights.FindAll(i => IsSameWord(i, shown) && IsSameRendering(i, shown) &&
            string.Equals(i.Original, shown.Original, StringComparison.OrdinalIgnoreCase));
        var updated = matches.Find(i => i.OutputStart == shown.OutputStart) ?? matches.FirstOrDefault();
        if (updated is null) return;
        updated.OutputStart ??= shown.OutputStart;
        PopoverInsight = updated;
    }

    /// <summary>Adds the result of a full scan to the insights the user already has. A repeated scan replaces them, except
    /// the edited ones: only they can revert the words they have replaced. <paramref name="output"/> is the scanned text.</summary>
    internal static List<WordInsight> MergeFullScan(
        List<WordInsight> priorInsights, List<WordInsight> scannedInsights, string output, bool isRescan)
    {
        var keptInsights = priorInsights.Where(i => i is not null && (i.CanRevertWord || !isRescan)).ToList();
        var result = new List<WordInsight>();
        foreach (var scanned in scannedInsights)
        {
            var sameWordInsights = keptInsights.FindAll(i => IsSameWord(i, scanned));
            var foundAgain = sameWordInsights.FindAll(i => IsSameRendering(scanned, i));
            if (foundAgain.Count == 0)
            {
                foreach (var kept in sameWordInsights)
                    InsightTracker.FollowCorrection(kept, scanned.Current, output);
                foundAgain = sameWordInsights.FindAll(i => IsSameRendering(scanned, i));
            }
            if (foundAgain.Count == 0) result.Add(scanned);
            foreach (var kept in foundAgain)
            {
                var updated = scanned.Clone(); // two identical edits need an insight each
                PreservePriorInsightState(kept, updated);
                result.Add(updated);
            }
            keptInsights.RemoveAll(i => foundAgain.Contains(i) || (IsSameWord(i, scanned) && !i.CanRevertWord));
        }
        keptInsights.RemoveAll(i => InsightTracker.IsDeleted(i, output));
        return [.. result, .. keptInsights];
    }

    internal static List<WordInsight> MergeFocusedInsights(IReadOnlyList<WordInsight> existing, IReadOnlyList<WordInsight> focused)
    {
        if (focused.Count == 0) return existing.ToList();
        var incoming = new List<WordInsight>(focused.Count);
        foreach (var item in focused)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Word)) continue;
            if (incoming.Exists(i => IsSameWord(i, item))) continue;
            foreach (var prev in existing)
            {
                if (prev is null || !IsSameWord(prev, item)) continue;
                if (prev.FromFullScan) item.FromFullScan = true;
                if (IsSameRendering(item, prev)) PreservePriorInsightState(prev, item);
            }
            incoming.Add(item);
        }

        var result = new List<WordInsight>(incoming);
        foreach (var item in existing)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Word)) continue;
            // An edited word stays next to a result for a different fragment: only it can revert the edit.
            var isReplaced = incoming.Exists(i => IsSameWord(i, item) && (!item.CanRevertWord || IsSameRendering(i, item)));
            var isDuplicate = result.Exists(i => IsSameWord(i, item) && IsSameRendering(i, item));
            if (!isReplaced && !isDuplicate) result.Add(item);
        }
        return result;
    }

    static bool IsSameWord(WordInsight a, WordInsight b) =>
        string.Equals(a.Word.Trim(), b.Word.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when both insights stand for the same word of the translation, not for two identical ones.</summary>
    static bool IsSameRendering(WordInsight incoming, WordInsight prev)
    {
        if (!string.Equals(incoming.Current.Trim(), prev.Current.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (incoming.OutputStart is null || incoming.OutputStart == prev.OutputStart) return true;
        return prev.OutputStart is null && !InsightTracker.MayBelongToAnotherWord(prev);
    }

    static void PreservePriorInsightState(WordInsight prev, WordInsight incoming)
    {
        // Never wipe out a user's single-word revert history or previously steered/added alternatives
        // when a full scan or re-lookup returns an item for the same source word.
        if (!string.IsNullOrWhiteSpace(prev.Original))
            incoming.Original = prev.Original;
        if (prev.CanRevertWord && !string.IsNullOrWhiteSpace(prev.ActiveVariant))
            incoming.ActiveVariant = prev.ActiveVariant;
        incoming.OutputStart ??= prev.OutputStart;
        incoming.HadIdenticalWords = prev.HadIdenticalWords;
        incoming.IsCurrentSelected = prev.IsCurrentSelected;
        incoming.States = [.. prev.States]; // the popover may still show prev, which then goes on separately

        var altSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedAlts = new List<Alternative>(incoming.Alternatives.Count + prev.Alternatives.Count);
        foreach (var alt in incoming.Alternatives)
        {
            if (alt is null || string.IsNullOrWhiteSpace(alt.Text)) continue;
            if (altSet.Add(alt.Text.Trim())) mergedAlts.Add(alt);
        }
        foreach (var alt in prev.Alternatives)
        {
            if (alt is null || string.IsNullOrWhiteSpace(alt.Text)) continue;
            if (altSet.Add(alt.Text.Trim())) mergedAlts.Add(alt);
        }
        incoming.Alternatives = mergedAlts;
        incoming.SyncActiveState();
    }

    IEnumerable<WordInsight> LoadedInsights()
    {
        foreach (var insight in Insights)
            if (insight is not null) yield return insight;
        if (PopoverInsight is { } pop && !Insights.Contains(pop)) yield return pop;
    }

    void FollowManualInsightEdits(string before, string after)
    {
        var changed = false;
        foreach (var insight in LoadedInsights())
            if (InsightTracker.FollowManualEdit(insight, before, after)) changed = true;
        if (changed) NotifyInsightIndicatorsChanged();
    }

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task BackTranslateAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatBackTranslate"), out var source, out var output, out var from, out var to)) return;
        var effectiveFrom = EffectiveFrom(from);
        var entry = History.Current;
        var myGen = ++backTranslationGen;
        BackTranslationVisible = true;
        BackTranslationFailed = false;
        BackTranslationText = "";
        BackTranslationDescription = Loc.T("VM_Translate_BackTranslating");
        Status = Loc.T("VM_Translate_BackTranslating");
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        await RunExtraAsync(entry, b => backTranslationBusy = b, () => myGen == backTranslationGen, async () =>
        {
            var result = await BilledAsync(entry, source, output, liveRoute,
                u => coordinator.BackTranslateAsync(source, output, effectiveFrom, to, u, routeOverride));
            if (disposed || myGen != backTranslationGen) return;
            if (!ReferenceEquals(entry, History.Current)) return;
            var trimmed = result.Trim();
            BackTranslationDescription = "";
            BackTranslationText = trimmed;
            BackTranslationVisible = trimmed.Length > 0;
            Status = trimmed.Length > 0
                ? Loc.T("VM_Translate_BackTranslationReady")
                : Loc.T("VM_Translate_NoBackTranslation");
        },
        () =>
        {
            BackTranslationDescription = "";
            BackTranslationVisible = false;
            Status = Loc.T("VM_Translate_BackTranslationCancelled");
        },
        ex =>
        {
            BackTranslationFailed = true;
            BackTranslationDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatBackTranslateCap"), ex, liveRoute);
            ReportProviderError(Loc.T("VM_Translate_BackTranslationFailed"), ex);
        });
    }

    public async Task RunExtrasAsync()
    {
        await AlternativesAsync();
        await InsightsAsync();
    }

    /// <summary>Runs one extras request and bills it: the provider charges even when zero items come
    /// back, so a run that reports no usage is charged the estimate.</summary>
    async Task<T> BilledAsync<T>(HistoryEntry? entry, string source, string output, ProviderRoute liveRoute, Func<Action<TokenUsage>, Task<T>> call)
    {
        TokenUsage? usage = null;
        var result = await call(u => usage = u);
        if (!disposed) AddUsage(entry, usage ?? TokenUsage.EstimatedFor(source, output), liveRoute);
        return result;
    }

    /// <summary>Replaces the current translation with the chosen whole-text alternative in one click,
    /// resetting word insights that described the previous wording.</summary>
    public bool ApplyAlternative(string text)
    {
        if (!CanApplyAlternative || string.IsNullOrEmpty(text)) return false;
        var wasInsights = insightsBusy || autoInsightsBusy;
        var wasApplying = applyInsightBusy;
        if (wasInsights && activeInsightsDismiss is { } dismiss) dismiss.Dismissed = true;
        activeInsightsDismiss = null;
        insightsGen++;
        applyInsightGen++;
        if (wasInsights) coordinator.CancelInsights();
        if (wasApplying) coordinator.CancelApplyInsight();
        insightsBusy = false;
        autoInsightsBusy = false;
        applyInsightBusy = false;
        ClearActiveApplyingAlt();
        hasFullInsightsScan = false;
        UpdateExtraBusy();
        Insights = [];
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsDescription = "";
        PopoverInsight = null;
        PopoverBusy = false;
        PopoverStatus = "";
        PopoverFailed = false;
        ApplyOutputChange(History.Current, text);
        if (History.Current is { } current && (settings.SaveExtras || current.InsightsJson.Length > 0))
            History.SaveInsights(current, []);
        Status = Loc.T("VM_Translate_AppliedAlternative");
        return true;
    }

    static bool IsAlreadyActiveVariant(WordInsight? insight, string text)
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

    /// <summary>Substitutes a word-insight variant locally. Of several identical words the selected one is replaced;
    /// without a selection <see cref="InsightPick"/> asks the user to click the right one. Returns the new caret, or -1.</summary>
    public int ApplyInsightVariant(WordInsight? insight, string text, int selectionStart, int selectionEnd, bool fromPopover = false)
    {
        if (!CanApplyInsight || string.IsNullOrEmpty(text) || IsAlreadyActiveVariant(insight, text)) return -1;
        return ApplyInsightVariantCore(insight, text, selectionStart, selectionEnd, fromPopover);
    }

    int ApplyInsightVariantCore(WordInsight? insight, string text, int selectionStart, int selectionEnd, bool fromPopover = false)
    {
        InsightPick = null;
        if (insight is null) return -1;
        if (!InsightMatcher.TryApplyVariant(OutputText, insight, text, selectionStart, selectionEnd, out var result))
        {
            if (AskWhichWord(insight, text, useAi: false)) return -1;
            Status = Loc.T(insight.HasCurrent ? "VM_Translate_InsightWordMissing" : "VM_Translate_SelectPhraseToReplace");
            if (fromPopover)
            {
                PopoverFailed = false;
                PopoverStatus = Status;
            }
            return -1;
        }

        var isReverting = IsOriginalPhrase(insight, text);
        var rendered = new RenderedVariant(result.AppliedText, result.NewCaret - result.AppliedText.Length);
        ReplaceInsightWord(History.Current, insight, rendered, result.UpdatedText, activeVariant: isReverting ? "" : text);
        Status = isReverting ? Loc.T("VM_Translate_RevertedWord", insight.Word) : result.StatusMessage;
        if (fromPopover) PopoverStatus = "";
        return result.NewCaret;
    }

    bool AskWhichWord(WordInsight insight, string text, bool useAi)
    {
        var places = InsightTracker.FindPlaces(OutputText, insight);
        if (places.Count == 0) return false;
        InsightPick = new InsightPick(insight, text, useAi, places);
        Status = "";
        return true;
    }

    void ReplaceInsightWord(HistoryEntry? entry, WordInsight? insight, RenderedVariant rendered, string updatedOutput, string activeVariant)
    {
        var before = OutputText;
        InsightTracker.OnReplacing(LoadedInsights(), before);
        ApplyOutputChange(entry, updatedOutput, isUndoable: true);
        InsightTracker.OnReplaced(LoadedInsights(), insight, before, updatedOutput, rendered, activeVariant);
        SaveChangedInsights(entry);
    }

    /// <summary>Reverts the word by putting the previous translation back, when nothing else has changed since.</summary>
    bool TryRestoreTextBefore(WordInsight insight)
    {
        if (InsightTracker.FindTextBefore(insight, OutputText) is not { } textBefore) return false;
        ApplyOutputChange(History.Current, textBefore, isUndoable: true);
        InsightTracker.OnTextBeforeRestored(LoadedInsights(), insight, textBefore);
        SaveChangedInsights(History.Current);
        Status = Loc.T("VM_Translate_RevertedWord", insight.Word);
        return true;
    }

    void SaveChangedInsights(HistoryEntry? entry)
    {
        if (settings.SaveExtras && Insights.Count > 0)
            History.SaveInsights(entry, Insights);
        NotifyInsightIndicatorsChanged();
    }

    internal static bool IsOriginalPhrase(WordInsight? insight, string text) =>
        insight is not null && !string.IsNullOrWhiteSpace(insight.Original) &&
        string.Equals(insight.Original.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase);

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

    [RelayCommand]
    public void CancelInsightPick()
    {
        if (InsightPick is null) return;
        InsightPick = null;
        Status = Loc.T("VM_Translate_VariantApplyCancelled");
    }

    /// <summary>Applies a word-insight variant using either the configured <see cref="AppSettings.InsightsApplyMode"/>
    /// or a per-click <paramref name="useAiOverride"/> (e.g. Shift+Click flips Smart AI ↔ Instant Local).</summary>
    public async Task<bool> ApplyInsightVariantAsync(
        WordInsight? insight, string text, bool? useAiOverride = null, bool fromPopover = false,
        int selectionStart = 0, int selectionEnd = 0)
    {
        if (IsBusy || IsExtraBusy || IsStale || string.IsNullOrEmpty(text) || OutputText.Trim().Length == 0) return false;
        if (IsAlreadyActiveVariant(insight, text)) return false;
        if (insight is not null && IsOriginalPhrase(insight, text) && TryRestoreTextBefore(insight))
        {
            if (fromPopover) PopoverStatus = "";
            return true;
        }
        var useAi = useAiOverride ?? (settings.InsightsApplyMode == InsightApplyMode.SmartAi);
        if (!useAi || !settings.HasProvider)
            return ApplyInsightVariant(insight, text, selectionStart, selectionEnd, fromPopover) >= 0;

        InsightPick = null;
        var source = InputText?.Trim() ?? "";
        var existing = OutputText;
        var whatApplyVariant = Loc.T("VM_Translate_WhatApplyVariant");
        if (CheckExtrasSecretBlocked(whatApplyVariant, source, existing)) return false;
        var start = -1;
        if (insight is not null) InsightTracker.TakeCurrentFromSelection(insight, existing, selectionStart, selectionEnd);
        if (insight is not null && !InsightTracker.TryFindTarget(existing, insight, selectionStart, selectionEnd, out start) &&
            AskWhichWord(insight, text, useAi: true))
            return false;
        if (start >= 0) (selectionStart, selectionEnd) = (start, start + insight!.Current.Trim().Length);
        var target = InsightAiTarget.For(existing, insight, start);

        var entry = History.Current;
        var myGen = ++applyInsightGen;
        var from = EffectiveFrom(ResolveSource("auto"));
        var to = ResolveTarget(settings.TargetLang);
        var applied = false;
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        Status = Loc.T("VM_Translate_ApplyingVariant");
        if (fromPopover)
        {
            PopoverFailed = false;
            PopoverStatus = Status;
        }
        var targetAlt = insight?.Alternatives.FirstOrDefault(a =>
            a is not null && string.Equals(a.Text.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase));
        ClearActiveApplyingAlt();
        if (targetAlt is not null)
        {
            targetAlt.IsApplying = true;
            activeApplyingAlt = targetAlt;
        }
        try
        {
            await RunExtraAsync(entry, b => { applyInsightBusy = b; if (fromPopover) PopoverBusy = b; }, () => myGen == applyInsightGen, async () =>
            {
                var updated = await BilledAsync(entry, source, existing, liveRoute,
                    u => coordinator.ApplyInsightAsync(source, existing, insight?.Word ?? "", insight?.Current ?? "", text, from, to, u, routeOverride, target.Spot));
                if (disposed || myGen != applyInsightGen) return;
                if (!ReferenceEquals(entry, History.Current)) return;
                if (OutputText != existing) // Ctrl+Z works even while the box is read-only; keep what the user has now
                {
                    if (fromPopover) PopoverStatus = "";
                    Status = Loc.T("VM_Translate_VariantApplyCancelled");
                    return;
                }
                var trimmedUpdated = updated?.Trim() ?? "";
                if (trimmedUpdated.Length == 0 || string.Equals(trimmedUpdated, existing.Trim(), StringComparison.Ordinal))
                {
                    applied = ApplyInsightVariantCore(insight, text, selectionStart, selectionEnd, fromPopover) >= 0;
                    if (applied && fromPopover) PopoverStatus = "";
                    return;
                }
                if (!target.IsChangedIn(trimmedUpdated))
                {
                    Status = Loc.T("VM_Translate_AiChangedOtherWord");
                    if (fromPopover) PopoverStatus = Status;
                    return;
                }

                var isReverting = IsOriginalPhrase(insight, text);
                var rendered = target.FindRendered(trimmedUpdated, text);
                if (isReverting) rendered = rendered with { Text = text };
                if (start >= 0) insight!.OutputStart = start; // a revert brings the known place back too
                ReplaceInsightWord(entry, insight, rendered, trimmedUpdated, activeVariant: isReverting ? "" : text);
                Status = isReverting ? Loc.T("VM_Translate_RevertedWord", insight!.Word) : Loc.T("VM_Translate_AppliedVariant");
                if (fromPopover) PopoverStatus = "";
                applied = true;
            },
            () =>
            {
                if (fromPopover) PopoverStatus = "";
                Status = Loc.T("VM_Translate_VariantApplyCancelled");
            },
            ex =>
            {
                var errMsg = ProviderErrorMessage(whatApplyVariant, ex, liveRoute);
                if (fromPopover)
                {
                    PopoverFailed = true;
                    PopoverStatus = errMsg;
                }
                ReportProviderError(errMsg, ex);
            });
        }
        finally
        {
            if (myGen == applyInsightGen && ReferenceEquals(activeApplyingAlt, targetAlt))
                ClearActiveApplyingAlt();
            if (insight is not null) InsightTracker.ForgetSelectedWord(insight);
        }
        return applied;
    }

    /// <summary>Reverts a single word back to its <see cref="WordInsight.Original"/> rendering.</summary>
    public async Task<bool> RevertInsightWordAsync(
        WordInsight? insight, bool? useAiOverride = null, bool fromPopover = false, int selectionStart = 0, int selectionEnd = 0)
    {
        if (insight is null || !insight.CanRevertWord) return false;
        var original = insight.Original;
        var applied = await ApplyInsightVariantAsync(insight, original, useAiOverride, fromPopover, selectionStart, selectionEnd);
        if (applied)
        {
            Status = Loc.T("VM_Translate_RevertedWord", insight.Word);
        }
        return applied;
    }

    /// <summary>Toggles a <c>Word → Variant</c> rule in the active profile's Glossary for the current language pair
    /// (adding/updating when absent or different; removing when the exact same pair is already saved).</summary>
    public bool SaveInsightToGlossary(WordInsight? insight, Alternative? variant)
    {
        var src = insight?.Word?.Trim() ?? "";
        var tgt = variant?.Text?.Trim() ?? "";
        if (src.Length == 0 || tgt.Length == 0) return false;

        var rawFrom = EffectiveFrom(ResolveSource("auto"));
        var rawTo = ResolveTarget(settings.TargetLang);
        var from = NormalizeGlossaryScope(rawFrom);
        var to = NormalizeGlossaryScope(rawTo);
        var failed = false;
        var removed = false;
        settingsService.TryMutate(s =>
        {
            // Untoggle whichever rule currently governs this word+variant (exact pair, wildcard, or source-scoped under "auto").
            var effective = FindEffectiveGlossaryEntry(s.Options.Glossary, src, rawFrom, rawTo);
            if (effective is { Enabled: true, Kind: GlossaryRuleKind.TranslateAs } &&
                string.Equals(effective.Target.Trim(), tgt, StringComparison.OrdinalIgnoreCase))
            {
                s.Options.Glossary.Remove(effective);
                removed = true;
                return;
            }
            var existing = FindShadowingSourceScopedRule(effective, from, to)
                ?? FindMatchingGlossaryEntry(s.Options.Glossary, src, from, to);
            if (existing is not null)
            {
                existing.Kind = GlossaryRuleKind.TranslateAs;
                existing.Target = tgt;
                existing.Enabled = true;
            }
            else
            {
                s.Options.Glossary.Add(new GlossaryEntry
                {
                    Source = src,
                    Target = tgt,
                    Kind = GlossaryRuleKind.TranslateAs,
                    From = from,
                    To = to,
                    Enabled = true,
                });
            }
        }, Loc.T("VM_Translate_GlossarySaveFailed"), m => { if (!string.IsNullOrEmpty(m)) { failed = true; Status = m; } });

        if (failed) return false;
        RefreshGlossary();
        Status = removed
            ? Loc.T("VM_Translate_RemovedFromGlossary", src)
            : Loc.T("VM_Translate_SavedToGlossary", src, tgt);
        return true;
    }

    /// <summary>Toggles a Do-Not-Translate Glossary rule for <see cref="WordInsight.Word"/> on the current language pair.</summary>
    public bool SaveInsightDoNotTranslate(WordInsight? insight)
    {
        var src = insight?.Word?.Trim() ?? "";
        if (src.Length == 0) return false;

        var rawFrom = EffectiveFrom(ResolveSource("auto"));
        var rawTo = ResolveTarget(settings.TargetLang);
        var from = NormalizeGlossaryScope(rawFrom);
        var to = NormalizeGlossaryScope(rawTo);
        var failed = false;
        var removed = false;
        settingsService.TryMutate(s =>
        {
            var effective = FindEffectiveGlossaryEntry(s.Options.Glossary, src, rawFrom, rawTo);
            if (effective is { Enabled: true, Kind: GlossaryRuleKind.DoNotTranslate })
            {
                s.Options.Glossary.Remove(effective);
                removed = true;
                return;
            }
            var existing = FindShadowingSourceScopedRule(effective, from, to)
                ?? FindMatchingGlossaryEntry(s.Options.Glossary, src, from, to);
            if (existing is not null)
            {
                existing.Kind = GlossaryRuleKind.DoNotTranslate;
                existing.Target = "";
                existing.Enabled = true;
            }
            else
            {
                s.Options.Glossary.Add(new GlossaryEntry
                {
                    Source = src,
                    Target = "",
                    Kind = GlossaryRuleKind.DoNotTranslate,
                    From = from,
                    To = to,
                    Enabled = true,
                });
            }
        }, Loc.T("VM_Translate_GlossarySaveFailed"), m => { if (!string.IsNullOrEmpty(m)) { failed = true; Status = m; } });

        if (failed) return false;
        RefreshGlossary();
        Status = removed
            ? Loc.T("VM_Translate_RemovedFromGlossary", src)
            : Loc.T("VM_Translate_SavedDoNotTranslate", src);
        return true;
    }

    static GlossaryEntry? FindEffectiveGlossaryEntry(List<GlossaryEntry> glossary, string source, string from, string to)
    {
        GlossaryEntry? matched = null;
        var bestSpecificity = -1;
        foreach (var entry in glossary)
        {
            if (entry is null || !entry.Matches(from, to)) continue;
            var cmp = entry.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!string.Equals(entry.Source.Trim(), source, cmp)) continue;
            var specificity = (string.IsNullOrEmpty(NormalizeGlossaryScope(entry.From)) ? 0 : 1) +
                              (string.IsNullOrEmpty(NormalizeGlossaryScope(entry.To)) ? 0 : 1);
            if (specificity >= bestSpecificity)
            {
                bestSpecificity = specificity;
                matched = entry;
            }
        }
        return matched;
    }

    static string NormalizeGlossaryScope(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        return string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) || trimmed == "*" ? "" : trimmed;
    }

    static GlossaryEntry? FindShadowingSourceScopedRule(GlossaryEntry? effective, string from, string to) =>
        from.Length == 0 &&
        effective is { Enabled: true } &&
        NormalizeGlossaryScope(effective.From).Length > 0 &&
        string.Equals(NormalizeGlossaryScope(effective.To), to, StringComparison.OrdinalIgnoreCase)
            ? effective
            : null;

    static GlossaryEntry? FindMatchingGlossaryEntry(List<GlossaryEntry> glossary, string source, string from, string to) =>
        glossary.FirstOrDefault(g =>
            g is not null &&
            string.Equals(g.Source.Trim(), source, g.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeGlossaryScope(g.From), from, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeGlossaryScope(g.To), to, StringComparison.OrdinalIgnoreCase));

    string EffectiveFrom(string from) =>
        from == "auto" && detectedLang.Length > 0 ? detectedLang : from;

    bool CheckExtrasSecretBlocked(string what, string source, string output)
    {
        var routeUrl = ActiveRoute.BaseUrl;
        if (!settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl))
            return false;

        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            Status = Loc.T("VM_Translate_ExtrasSecretBlocked", what, secretGuard.CurrentDetection?.FormatSummary() ?? Loc.T("VM_Translate_SecretFallback"));
            IsError = false;
            return true;
        }

        var opts = settings.BuildSecretGuardOptions();
        var sourceAllowed = secretGuard.IsAllowed(source);
        if (!sourceAllowed)
        {
            var sourceDetection = SecretGuard.Detect(source, opts);
            if (sourceDetection is not null)
            {
                Status = Loc.T("VM_Translate_ExtrasSecretBlocked", what, sourceDetection.FormatSummary());
                IsError = false;
                return true;
            }
        }
        var outputDetection = SecretGuard.Detect(output, opts);
        if (outputDetection is not null && (!sourceAllowed || HasNewOutputSecret(source, output, outputDetection)))
        {
            Status = Loc.T("VM_Translate_ExtrasOutputSecretBlocked", what, outputDetection.FormatSummary());
            IsError = false;
            return true;
        }
        return false;
    }

    internal static bool HasNewOutputSecret(string source, string output, SecretDetection detection)
    {
        if (detection.Spans is not { Count: > 0 } spans) return true;
        foreach (var span in spans)
        {
            if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > output.Length)
                return true;
            var token = output.Substring(span.Start, span.Length);
            if (!source.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    bool NeedTranslation(string what, out string source, out string output, out string from, out string to)
    {
        source = InputText?.Trim() ?? "";
        output = OutputText.Trim();
        from = ResolveSource("auto");
        to = ResolveTarget(settings.TargetLang);
        // an edited source must not be sent to extras and billed onto the entry whose stored source differs
        if (IsStale)
        {
            Status = Loc.T("VM_Translate_StaleRetranslateFirst", Loc.T(staleReasonKey));
            return false;
        }
        if (source.Length == 0 || output.Length == 0)
        {
            Status = Loc.T("VM_Translate_TranslateFirstThenAsk", what);
            return false;
        }
        if (CheckExtrasSecretBlocked(what, source, output))
            return false;
        return true;
    }
}
