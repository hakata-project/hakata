using System;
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
    void UpdateExtraBusy() =>
        IsExtraBusy = alternativesBusy || insightsBusy || backTranslationBusy || applyInsightBusy;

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
    public async Task InsightsAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (!InsightsVisible && !IsStale && History.Current is { Insights.Count: > 0 } cached)
        {
            InsightsDescription = "";
            Insights = cached.Insights;
            InsightsFailed = false;
            InsightsVisible = true;
            return;
        }
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatInsights"), out var source, out var output, out var from, out var to)) return;
        // same as alternatives: the entry captured at the start owns the bill, not whatever is current later
        var entry = History.Current;
        var myGen = ++insightsGen;
        var dismiss = new ExtraDismissFlag();
        activeInsightsDismiss = dismiss;
        InsightsVisible = true;
        InsightsFailed = false;
        Insights = [];
        InsightsDescription = Loc.T("VM_Translate_AskingInsights");
        Status = Loc.T("VM_Translate_ReadingNuance");
        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        await RunExtraAsync(entry, b => insightsBusy = b, () => myGen == insightsGen, async () =>
        {
            var insights = await BilledAsync(entry, source, output, liveRoute, u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, routeOverride));
            if (disposed) return;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (settings.SaveExtras && !dismiss.Dismissed && (!sameEntry || myGen == insightsGen))
                History.SaveInsights(entry, insights);
            if (!sameEntry || myGen != insightsGen) return; // the panes show another entry or the card was closed
            InsightsDescription = "";
            Insights = insights;
            InsightsVisible = insights.Count > 0;
            Status = insights.Count == 0
                ? Loc.T("VM_Translate_NoInsights")
                : Loc.T("VM_Translate_InsightsCount", insights.Count);
        },
        () =>
        {
            InsightsDescription = "";
            InsightsVisible = false;
            Status = Loc.T("VM_Translate_InsightsCancelled");
        },
        ex =>
        {
            InsightsFailed = true;
            InsightsDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, liveRoute);
            ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
        });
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

    /// <summary>Replaces the current translation with the chosen whole-text alternative in one click.</summary>
    public bool ApplyAlternative(string text)
    {
        if (!CanApplyAlternative || string.IsNullOrEmpty(text)) return false;
        ApplyOutputChange(History.Current, text);
        Status = Loc.T("VM_Translate_AppliedAlternative");
        return true;
    }

    /// <summary>Substitutes a word-insight variant locally when a selection or matching phrase exists.
    /// Does not append to the end of the text when no match is found.</summary>
    public int ApplyInsightVariant(WordInsight? insight, string text, int selectionStart, int selectionEnd)
    {
        if (!CanApplyInsight || string.IsNullOrEmpty(text)) return -1;
        return ApplyInsightVariantCore(insight, text, selectionStart, selectionEnd);
    }

    int ApplyInsightVariantCore(WordInsight? insight, string text, int selectionStart, int selectionEnd)
    {
        if (!InsightMatcher.TryApplyVariant(OutputText ?? "", insight, text, selectionStart, selectionEnd, out var result))
        {
            Status = Loc.T("VM_Translate_SelectPhraseToReplace");
            return -1;
        }

        ApplyOutputChange(History.Current, result.UpdatedText);
        Status = result.StatusMessage;
        return result.NewCaret;
    }

    /// <summary>Asks the provider to weave the chosen word-insight variant naturally into the current
    /// translation, adjusting grammar, cases, and word order; falls back to local matching when no provider
    /// is configured.</summary>
    public async Task<bool> ApplyInsightVariantAsync(WordInsight? insight, string text)
    {
        if (IsBusy || IsExtraBusy || IsStale || string.IsNullOrEmpty(text) || OutputText.Trim().Length == 0) return false;
        if (!settings.HasProvider) return ApplyInsightVariant(insight, text, 0, 0) >= 0;

        var source = InputText?.Trim() ?? "";
        var existing = OutputText;
        var whatApplyVariant = Loc.T("VM_Translate_WhatApplyVariant");
        if (CheckExtrasSecretBlocked(whatApplyVariant, source, existing)) return false;

        var entry = History.Current;
        var myGen = ++applyInsightGen;
        var from = EffectiveFrom(ResolveSource("auto"));
        var to = ResolveTarget(settings.TargetLang);
        var applied = false;
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        Status = Loc.T("VM_Translate_ApplyingVariant");
        await RunExtraAsync(entry, b => applyInsightBusy = b, () => myGen == applyInsightGen, async () =>
        {
            var updated = await BilledAsync(entry, source, existing, liveRoute,
                u => coordinator.ApplyInsightAsync(source, existing, insight?.Word ?? "", insight?.Current ?? "", text, from, to, u, routeOverride));
            if (disposed || myGen != applyInsightGen) return;
            if (!ReferenceEquals(entry, History.Current)) return;
            if (string.IsNullOrWhiteSpace(updated))
            {
                applied = ApplyInsightVariantCore(insight, text, 0, 0) >= 0;
                return;
            }

            ApplyOutputChange(entry, updated.Trim());
            Status = Loc.T("VM_Translate_AppliedVariant");
            applied = true;
        },
        () => Status = Loc.T("VM_Translate_VariantApplyCancelled"),
        ex => ReportProviderError(ProviderErrorMessage(whatApplyVariant, ex, liveRoute), ex));
        return applied;
    }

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

        if (!secretGuard.IsAllowed(source))
        {
            var opts = settings.BuildSecretGuardOptions();
            var sourceDetection = SecretGuard.Detect(source, opts);
            if (sourceDetection is not null)
            {
                Status = Loc.T("VM_Translate_ExtrasSecretBlocked", what, sourceDetection.FormatSummary());
                IsError = false;
                return true;
            }
            var outputDetection = SecretGuard.Detect(output, opts);
            if (outputDetection is not null)
            {
                Status = Loc.T("VM_Translate_ExtrasOutputSecretBlocked", what, outputDetection.FormatSummary());
                IsError = false;
                return true;
            }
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
