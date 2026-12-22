using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Translation execution, history restoration, usage/error accounting, and clear/cancel lifecycle,
/// split out of <see cref="TranslateViewModel"/>.</summary>
public sealed partial class TranslateViewModel
{

    /// <summary>
    /// The provider bills speech too. The amount joins the entry the panel is showing; a dictation made
    /// before any translation rides on the next entry instead of vanishing.
    /// </summary>
    void AddCost(double cost)
    {
        if (cost <= 0) return;
        if (History.AddCost(cost) && History.Current is { } current) Usage.UpdateEntryUsage(current);
        else coordinator.AddPendingCost(cost);
    }

    /// <summary>Speech is billed to the entry that was current when the render started; an entry that
    /// vanished meanwhile (or none at all) lets the amount ride the next one.</summary>
    void AddCost(HistoryEntry? entry, double cost)
    {
        if (cost <= 0) return;
        if (entry is null || !History.AddCost(entry, cost)) coordinator.AddPendingCost(cost);
        else if (ReferenceEquals(entry, History.Current)) Usage.UpdateEntryUsage(entry);
    }

    /// <summary>An extra request's tokens join the entry's bill at the route's prices (or the entry's
    /// frozen prices when no explicit route is given); an entry that vanished (or none at all) lets them
    /// ride the next one at the live route's prices.</summary>
    void AddUsage(HistoryEntry? entry, TokenUsage usage, ProviderRoute? route = null)
    {
        var cost = route is not null
            ? Pricing.Cost(usage, route) ?? 0
            : entry is not null
                ? Pricing.Cost(usage, entry.InputPricePerMTok, entry.OutputPricePerMTok) ?? 0
                : Pricing.Cost(usage, settings) ?? 0;
        if (entry is not null && History.AddUsage(entry, usage, cost))
        {
            if (ReferenceEquals(entry, History.Current)) Usage.UpdateEntryUsage(entry);
            return;
        }
        coordinator.AddPendingUsage(usage, route);
    }

    void ReportProviderError(string status, Exception ex) =>
        statusSink.ReportProviderError(status, ex);

    string ProviderErrorMessage(string what, Exception ex, ProviderRoute? route = null) =>
        ProviderErrors.StatusMessage(ex, what, ProviderErrors.SafeUrl(() => (route ?? ActiveRoute).BaseUrl));

    // ---- history ---------------------------------------------------------

    void Restore(HistoryEntry entry)
    {
        CommitOutputEdit();
        // a selection switch must not kill a speak render or a history-saving translation in flight:
        // both finish and land on the entry they started for, they just stop repainting the panes.
        // Non-history masked runs have nowhere to save, so cancel them instead of burning tokens.
        var wasRecording = Dictation.IsRecording;
        if (wasRecording) Dictation.DiscardRecording();
        Dictation.Cancel(silent: true);
        if (IsBusy && !activeRunSavesToHistory)
        {
            coordinator.Cancel();
            IsBusy = false;
        }
        shown++; // chunks still arriving belong to the replaced view
        OnPropertyChanged(nameof(IsStreamingToShown));
        History.Current = entry;
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        // shownSource and target/output state first so assigning InputText never reads as an edit or flickers IsStale
        shownSource = entry.Source.Trim();
        shownOptions = CurrentOptionsSnapshot();
        SetOutputSystem(entry.Output);
        outputDirty = false;
        SetLanguages(entry.From, entry.To);
        ResetResult();
        InputText = entry.Source;
        // extras stored on the entry come back with it, no new request needed
        AlternativesDescription = entry.AlternativesDescription;
        Alternatives = entry.Alternatives;
        AlternativesVisible = Alternatives.Count > 0;
        var restoredInsights = entry.Insights;
        EnsureOriginalPopulated(restoredInsights);
        hasFullInsightsScan = restoredInsights.Exists(i => i is { FromFullScan: true });
        Insights = restoredInsights;
        SyncInsightsGlossaryState();
        InsightsVisible = false;
        Usage.SetUsage(entry); // the footer re-renders the entry's own frozen usage, not the live prices
        // the romanisation was paid for once: restoring the entry brings it back with the text
        TranslitSource = entry.TranslitSource;
        TranslitTarget = entry.TranslitTarget;
        IsStale = false; // the restored output matches the restored source (shownSource set above)
        NotifyRevertState();
        RefreshSecretDetection();
        Status = wasRecording
            ? Loc.T("VM_Dictation_RecordingDiscarded")
            : IsBusy
                ? Loc.T("VM_Translate_RestoredRunningInBackground")
                : Loc.T("VM_Translate_RestoredFromHistory");
    }

    internal void LoadFromQuickTranslate(
        string source, string fromIso, string toIso, HistoryEntry? entry,
        string? outputOverride = null, IReadOnlyList<WordInsight>? insightsOverride = null,
        bool insightsFromFullScan = false, bool outputIsStale = false)
    {
        if (entry is not null)
        {
            Restore(entry);
            if (Insights.Count == 0 && insightsOverride is { Count: > 0 })
            {
                var carried = insightsOverride.Where(i => i is not null).Select(i => i.Clone()).ToList();
                EnsureOriginalPopulated(carried);
                hasFullInsightsScan = insightsFromFullScan || carried.Exists(i => i is { FromFullScan: true });
                Insights = carried;
                SyncInsightsGlossaryState();
            }
            else if (insightsOverride is not null)
                InsightTracker.TakeStates(Insights.Where(i => i is not null), insightsOverride.Where(i => i is not null), OutputText);
            return;
        }

        CommitOutputEdit();
        var wasRecording = Dictation.IsRecording;
        if (wasRecording) Dictation.DiscardRecording();
        Dictation.Cancel(silent: true);
        if (IsBusy && !activeRunSavesToHistory)
        {
            coordinator.Cancel();
            IsBusy = false;
        }
        shown++;
        OnPropertyChanged(nameof(IsStreamingToShown));
        History.Current = null;
        History.ClearSelectionCommand.Execute(null);
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        shownSource = outputIsStale ? null : source.Trim();
        shownOptions = CurrentOptionsSnapshot();
        SetOutputSystem(outputOverride ?? "");
        outputDirty = false;
        SetLanguages(fromIso, toIso);
        shownLanguages = CurrentLanguageSnapshot();
        InputText = source;
        ResetResult();
        if (insightsOverride is { Count: > 0 })
        {
            var carried = insightsOverride.Where(i => i is not null).Select(i => i.Clone()).ToList();
            EnsureOriginalPopulated(carried);
            hasFullInsightsScan = insightsFromFullScan || carried.Exists(i => i is { FromFullScan: true });
            Insights = carried;
            SyncInsightsGlossaryState();
        }
        Usage.Reset();
        staleReasonKey = "VM_Translate_StaleSourceEdited";
        IsStale = outputIsStale && !string.IsNullOrWhiteSpace(outputOverride);
        Status = wasRecording
            ? Loc.T("VM_Dictation_RecordingDiscarded")
            : IsBusy
                ? Loc.T("VM_Translate_RestoredRunningInBackground")
                : "";
        showingStaleStatus = IsStale && string.IsNullOrEmpty(Status);
        NotifyStatusPresentation();
        RefreshSecretDetection();
    }

    /// <summary>A fresh translation (or a restored one) starts with empty side panels.</summary>
    void ResetResult()
    {
        var wasApplying = applyInsightBusy;
        alternativesGen++;
        insightsGen++;
        backTranslationGen++;
        applyInsightGen++;
        if (wasApplying) coordinator.CancelApplyInsight();
        alternativesBusy = false;
        insightsBusy = false;
        autoInsightsBusy = false;
        backTranslationBusy = false;
        applyInsightBusy = false;
        ClearActiveApplyingAlt();
        hasFullInsightsScan = false;
        UpdateExtraBusy();
        Alternatives = [];
        AlternativesVisible = false;
        AlternativesFailed = false;
        AlternativesDescription = "";
        Insights = [];
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsDescription = "";
        PopoverInsight = null;
        PopoverBusy = false;
        PopoverFailed = false;
        PopoverStatus = "";
        ClearBackTranslationState();
        ShowVersionDiff = false;
        SetDetectedLang("");
        TranslitSource = "";
        TranslitTarget = "";
        var hadPartialFailure = isPartialFailure;
        isPartialFailure = false;
        IsError = false;
        if (hadPartialFailure)
        {
            OnPropertyChanged(nameof(ExtrasEnabled));
            OnPropertyChanged(nameof(CanExportSound));
            OnPropertyChanged(nameof(CanApplyInsight));
            OnPropertyChanged(nameof(CanSpeak));
            NotifyExtrasCanExecuteChanged();
        }
    }

    void ClearBackTranslationState()
    {
        var wasBusy = backTranslationBusy;
        backTranslationGen++;
        if (wasBusy) coordinator.CancelBackTranslation();
        backTranslationBusy = false;
        UpdateExtraBusy();
        BackTranslationVisible = false;
        BackTranslationText = "";
        BackTranslationFailed = false;
        BackTranslationDescription = "";
    }

    // ---- secret protection -----------------------------------------------

    static string SecretPausedStatus => Loc.T("VM_Translate_SecretPaused");

    internal void RefreshSecretDetection(bool resetAllowed = false, bool ignoreSafeMask = false)
    {
        var source = InputText ?? "";
        var trimmed = source.Trim();
        var routeUrl = ActiveRoute.BaseUrl;
        var resolvedFrom = ResolveSource("auto");
        var mayUseBasic = !HasSessionModelOverride && Chrome.Tier != QualityTier.Basic &&
            (resolvedFrom == "auto" ||
             LocalLanguageDetector.CheckScriptAndDetect(trimmed, resolvedFrom, out _) ||
             settings.WantsTransliteration(source));
        secretGuard.RefreshSecretDetection(
            source,
            isQuickTranslate: false,
            routeUrl,
            mayUseBasic,
            resetAllowed: resetAllowed,
            ignoreSafeMask: ignoreSafeMask);
    }

    [RelayCommand(CanExecute = nameof(CanRunSecretAction))]
    Task MaskAndTranslateAsync()
    {
        if (disposed || !CanRunSecretAction) return Task.CompletedTask;
        var source = InputText ?? "";
        if (string.IsNullOrWhiteSpace(source)) return Task.CompletedTask;

        var masked = secretGuard.MaskInPlace(source);
        InputText = masked;
        RefreshSecretDetection();
        if (IsSecretBlocked)
            return Task.CompletedTask;
        return TranslateAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRunSecretAction))]
    async Task MaskAndRestoreTranslateAsync()
    {
        if (disposed || !CanRunSecretAction) return;
        var source = InputText ?? "";
        if (string.IsNullOrWhiteSpace(source)) return;

        RefreshSecretDetection(ignoreSafeMask: true);
        if (secretGuard.CreateRoundTripSession(source) is not { } session)
        {
            if (secretGuard.ClearSafeMask())
            {
                RefreshSecretDetection();
                if (!IsSecretBlocked)
                {
                    await TranslateAsync();
                    return;
                }
            }
            Status = SecretPausedStatus;
            IsError = false;
            return;
        }
        if (session.Entries.Count == 0 || !session.HasTranslatableText)
        {
            Status = Loc.T("VM_Translate_OnlySecrets");
            IsError = false;
            return;
        }

        var myRun = ++run;
        shown = myRun;
        OnPropertyChanged(nameof(IsStreamingToShown));

        var detectionText = SecretGuardViewModel.StripSecretPlaceholders(session.MaskedText);
        var trimmed = source.Trim();
        var allowRouteRule = manualTargetForText is null || !string.Equals(manualTargetForText, trimmed, StringComparison.Ordinal);
        var preflight = TranslationRouteResolver.ResolvePreflight(
            settings,
            detectionText.Length > 0 ? detectionText : session.MaskedText.Trim(),
            ResolveSource("auto"),
            ResolveTarget(settings.TargetLang),
            isQuickTranslate: false,
            allowRouteRule: allowRouteRule);

        var from = preflight.From;
        var to = preflight.To;
        var mismatchedFrom = preflight.MismatchedFrom;
        var targetChosenByRule = preflight.TargetChosenByRule;
        if (mismatchedFrom is not null || preflight.TargetChanged)
            SetLanguages("auto", to);

        if (preflight.SameLanguageIso is { } sameIso)
        {
            ClearForSameLanguagePreflight(sameIso, preflight.WasDetectedSameLanguage, trimmed);
            return;
        }

        var flipHint = preflight.ChangeKind switch
        {
            RouteTargetChangeKind.Ruled => Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(preflight.LocalDetectedIso!), LanguageNames.Label(to)),
            RouteTargetChangeKind.FlippedToMismatch => Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(preflight.LocalDetectedIso!), LanguageNames.Label(to)),
            _ => null,
        };
        settings.SourceLang = mismatchedFrom is not null || preflight.LocalDetectedIso is not null ? "auto" : from;
        if (!targetChosenByRule)
            settings.TargetLang = to;
        var hint = LanguageHintFor();
        LanguageHint = flipHint is not null
            ? (hint.Length > 0 ? $"{flipHint} {hint}" : flipHint)
            : hint;
        LanguageHintIsWarn = hint.Length > 0;

        BeginTranslationWorkspaceReset();
        if (preflight.LocalDetectedIso is { } localDetectedIso)
            SetDetectedLang(localDetectedIso);
        IsStale = false;
        shownSource = trimmed;
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
        activeRunSavesToHistory = false;
        var streamed = "";
        var startedRoute = ActiveRoute;
        var hasSessionOverride = HasSessionModelOverride;

        try
        {
            IsBusy = true;
            Status = Loc.T("VM_Translate_TranslatingSafely");
            var outcome = await coordinator.TranslateAsync(
                session.MaskedText.Trim(), from, to, Chrome.Tier,
                soFar =>
                {
                    streamed = soFar;
                    if (myRun == shown)
                    {
                        SetOutputSystem(session.Restore(soFar));
                        if (!IsStale && OutputText.Trim().Length > 0)
                            UpdateStaleState("", showStatus: false);
                    }
                },
                iso => { if (myRun == shown) SetDetectedLang(iso); },
                (current, total) => { if (myRun == shown && total > 1) Status = Loc.T("VM_Translate_TranslatingSafelyChunk", current, total); },
                resolveTarget: detectedIso =>
                {
                    if (disposed || myRun != run)
                        throw new OperationCanceledException();
                    var resolved = TranslationRouteResolver.ResolveTargetOrThrow(
                        settings, detectedIso, to, mismatchedFrom, isQuickTranslate: false, allowRouteRule);
                    if (resolved.ChosenByRule)
                        targetChosenByRule = true;
                    if (resolved.TargetChanged)
                    {
                        to = resolved.Target;
                        if (myRun == shown)
                        {
                            var languagesWereClean = CurrentLanguageSnapshot() == shownLanguages;
                            SetLanguages("auto", to);
                            if (languagesWereClean)
                                shownLanguages = CurrentLanguageSnapshot();
                            if (resolved.ChangeKind == RouteTargetChangeKind.FlippedToMismatch)
                                settings.TargetLang = to;
                            LanguageHint = resolved.ChangeKind == RouteTargetChangeKind.Ruled
                                ? Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(detectedIso), LanguageNames.Label(to))
                                : Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(detectedIso), LanguageNames.Label(to));
                            LanguageHintIsWarn = false;
                        }
                    }
                    return resolved.Target;
                },
                saveToHistory: false,
                routeOverride: startedRoute,
                detectOnRouteOverride: hasSessionOverride);
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            SetOutputSystem(session.Restore(outcome.Entry.Output));
            UpdateStaleState("", showStatus: false);
            History.Current = null;
            if (string.Equals((InputText ?? "").Trim(), source.Trim(), StringComparison.Ordinal))
                secretGuard.MarkSafeMasked(source);
            Usage.SetUsage(outcome.Entry, new TokenUsage(outcome.Entry.PromptTokens, outcome.Entry.CompletionTokens, outcome.Entry.UsageEstimated));
            Status = outcome.Truncated
                ? Loc.T("VM_Translate_DoneTruncated", outcome.Elapsed.TotalSeconds)
                : Loc.T("VM_Translate_DoneSafely", outcome.Elapsed.TotalSeconds);
        }
        catch (SameLanguageException ex)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            HandleSameLanguageException(ex);
        }
        catch (OperationCanceledException)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            if (streamed.Trim().Length > 0)
            {
                UpdateStaleState("", showStatus: false);
                Usage.SetUsage(new TokenUsage(TokenUsage.Estimate(session.MaskedText.Trim()), TokenUsage.Estimate(streamed), Estimated: true));
            }
            Status = Loc.T("VM_Translate_Cancelled");
        }
        catch (ChunkTranslationException chunkEx)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            ReportChunkTranslationFailure(chunkEx, startedRoute, session.Restore);
        }
        catch (Exception ex)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            ReportProviderError(ProviderErrorMessage(Loc.T("VM_Translate_WhatTranslation"), ex, startedRoute), ex);
            isTranslationError = !IsSecretBlocked;
            OnPropertyChanged(nameof(CanRetry));
        }
        finally
        {
            if (myRun == run) IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunSecretAction))]
    Task TranslateAnywayAsync()
    {
        if (disposed || !CanRunSecretAction) return Task.CompletedTask;
        var trimmed = InputText?.Trim() ?? "";
        if (trimmed.Length == 0) return Task.CompletedTask;
        secretGuard.AllowOnce(trimmed);
        RefreshSecretDetection();
        return TranslateAsync();
    }

    // ---- translation -----------------------------------------------------

    [RelayCommand(CanExecute = nameof(NotBusy))]
    public async Task TranslateAsync()
    {
        var text = InputText?.Trim() ?? "";
        if (text.Length == 0)
        {
            Status = Loc.T("VM_Translate_NothingToTranslate");
            return;
        }

        if (secretGuard.MatchesSafeMask(text))
        {
            await MaskAndRestoreTranslateAsync();
            return;
        }

        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            Status = SecretPausedStatus;
            IsError = false;
            return;
        }

        var myRun = ++run; // a newer run owns the status line from here on
        shown = myRun; // ...and the panes
        OnPropertyChanged(nameof(IsStreamingToShown));
        var allowRouteRule = manualTargetForText is null || !string.Equals(manualTargetForText, text, StringComparison.Ordinal);
        var preflight = TranslationRouteResolver.ResolvePreflight(
            settings,
            text,
            ResolveSource("auto"),
            ResolveTarget(settings.TargetLang),
            isQuickTranslate: false,
            allowRouteRule: allowRouteRule);

        var from = preflight.From;
        var to = preflight.To;
        var mismatchedFrom = preflight.MismatchedFrom;
        var targetChosenByRule = preflight.TargetChosenByRule;
        if (mismatchedFrom is not null || preflight.TargetChanged)
            SetLanguages("auto", to);

        if (preflight.SameLanguageIso is { } sameIso)
        {
            ClearForSameLanguagePreflight(sameIso, preflight.WasDetectedSameLanguage, text);
            return;
        }

        var flipHint = preflight.ChangeKind switch
        {
            RouteTargetChangeKind.Ruled => Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(preflight.LocalDetectedIso!), LanguageNames.Label(to)),
            RouteTargetChangeKind.FlippedToMismatch => Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(preflight.LocalDetectedIso!), LanguageNames.Label(to)),
            _ => null,
        };

        settings.SourceLang = mismatchedFrom is not null || preflight.LocalDetectedIso is not null ? "auto" : from;
        if (!targetChosenByRule)
            settings.TargetLang = to;
        var hint = LanguageHintFor();
        LanguageHint = flipHint is not null
            ? (hint.Length > 0 ? $"{flipHint} {hint}" : flipHint)
            : hint;
        LanguageHintIsWarn = hint.Length > 0;

        BeginTranslationWorkspaceReset();
        if (preflight.LocalDetectedIso is { } localDetectedIso)
            SetDetectedLang(localDetectedIso);
        IsStale = false;
        shownSource = text; // the run's source: edits away from it go stale, edits back clear it
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
        // the run's own partial text: the pane may have changed hands while streaming
        var streamed = "";
        var saveToHistory = !HasSecretWarning;
        activeRunSavesToHistory = saveToHistory;
        var startedRoute = ActiveRoute;
        var hasSessionOverride = HasSessionModelOverride;
        var resolvedFrom = from;
        try
        {
            IsBusy = true;
            Status = Loc.T("VM_Translate_Translating");
            var outcome = await coordinator.TranslateAsync(text, from, to, Chrome.Tier,
                soFar =>
                {
                    streamed = soFar;
                    if (myRun == shown)
                    {
                        SetOutputSystem(soFar);
                        if (!IsStale && OutputText.Trim().Length > 0)
                            UpdateStaleState("", showStatus: false);
                    }
                },
                iso => { resolvedFrom = iso; if (myRun == shown) SetDetectedLang(iso); },
                (current, total) => { if (myRun == shown && total > 1) Status = Loc.T("VM_Translate_TranslatingChunk", current, total); },
                resolveTarget: detectedIso =>
                {
                    if (disposed || myRun != run)
                        throw new OperationCanceledException();
                    var resolved = TranslationRouteResolver.ResolveTargetOrThrow(
                        settings, detectedIso, to, mismatchedFrom, isQuickTranslate: false, allowRouteRule);
                    if (resolved.ChosenByRule)
                        targetChosenByRule = true;
                    if (resolved.TargetChanged)
                    {
                        to = resolved.Target;
                        if (myRun == shown)
                        {
                            var languagesWereClean = CurrentLanguageSnapshot() == shownLanguages;
                            SetLanguages("auto", to);
                            if (languagesWereClean)
                                shownLanguages = CurrentLanguageSnapshot();
                            if (resolved.ChangeKind == RouteTargetChangeKind.FlippedToMismatch)
                                settings.TargetLang = to;
                            LanguageHint = resolved.ChangeKind == RouteTargetChangeKind.Ruled
                                ? Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(detectedIso), LanguageNames.Label(to))
                                : Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(detectedIso), LanguageNames.Label(to));
                            LanguageHintIsWarn = false;
                        }
                    }
                    return resolved.Target;
                },
                saveToHistory: saveToHistory,
                routeOverride: startedRoute,
                detectOnRouteOverride: hasSessionOverride);
            if (disposed || myRun != run) return; // a clear or profile swap superseded this run; its result belongs to nobody
            if (saveToHistory) History.Refresh(); // the finished entry lands in the list even if the user moved on
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return; // the panes show another entry now - leave them alone
            }
            History.Current = saveToHistory ? outcome.Entry : null;
            NotifyRevertState();
            // A fresh result is what the panes and the star now show, so a row picked before the run no longer keeps the focus.
            History.ClearSelectionCommand.Execute(null);
            UpdateStaleState("", showStatus: false);
            Status = outcome.Truncated
                ? Loc.T("VM_Translate_DoneTruncated", outcome.Elapsed.TotalSeconds)
                : Loc.T("VM_Translate_Done", outcome.Elapsed.TotalSeconds);
            Usage.SetUsage(outcome.Entry, new TokenUsage(outcome.Entry.PromptTokens, outcome.Entry.CompletionTokens, outcome.Entry.UsageEstimated)); // live run stays repricable from the footer flyout
            // cosmetic and slower than the translation: it lands beside the finished text, never on the status line
            if (saveToHistory)
            {
                _ = LoadTransliterationAsync(outcome.Entry, text, streamed, from, to, myRun, startedRoute, hasSessionOverride);
                _ = LoadAutoInsightsAsync(outcome.Entry, text, streamed, resolvedFrom, to, myRun, startedRoute, hasSessionOverride);
            }
        }
        catch (SameLanguageException ex)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            HandleSameLanguageException(ex);
        }
        catch (OperationCanceledException)
        {
            if (disposed || myRun != run) return;
            var usage = new TokenUsage(TokenUsage.Estimate(text), TokenUsage.Estimate(streamed), Estimated: true);
            if (streamed.Trim().Length > 0 && saveToHistory)
            {
                var entry = coordinator.Commit(text, streamed, resolvedFrom, to, usage, saveToHistory: true, route: startedRoute);
                History.Refresh(); // the partial is in the list even if the user moved on
                if (myRun != shown)
                {
                    ClearRestoredRunningStatusIfNeeded();
                    return;
                }
                History.Current = entry;
                OnPropertyChanged(nameof(CanRevertOutput));
                RevertOutputCommand.NotifyCanExecuteChanged();
                // The kept partial is the new current entry, so the previous list selection no longer matches the panes.
                History.ClearSelectionCommand.Execute(null);
                UpdateStaleState("", showStatus: false);
                Usage.SetUsage(entry);
                Status = Loc.T("VM_Translate_CancelledPartial");
            }
            else
            {
                if (myRun != shown)
                {
                    ClearRestoredRunningStatusIfNeeded();
                    return;
                }
                if (streamed.Trim().Length > 0)
                {
                    UpdateStaleState("", showStatus: false);
                    Usage.SetUsage(usage); // no entry exists, so the footer keeps the bare estimate
                }
                Status = Loc.T("VM_Translate_Cancelled");
            }
        }
        catch (ChunkTranslationException chunkEx)
        {
            if (disposed || myRun != run) return;
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return;
            }
            ReportChunkTranslationFailure(chunkEx, startedRoute);
        }
        catch (Exception ex)
        {
            if (disposed || myRun != run) return; // a superseded run's failure belongs to nobody
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return; // the panes show another entry; its failure is not theirs to show
            }
            // a status line that names the fix; the raw provider detail stays on the tooltip
            ReportProviderError(ProviderErrorMessage(Loc.T("VM_Translate_WhatTranslation"), ex, startedRoute), ex);
            isTranslationError = true;
            OnPropertyChanged(nameof(CanRetry));
        }
        finally
        {
            if (myRun == run) IsBusy = false;
        }
    }

    void BeginTranslationWorkspaceReset()
    {
        CommitOutputEdit();
        if (Dictation.IsRecording) Dictation.DiscardRecording();
        Dictation.Cancel(silent: true);
        Speak.Cancel(silent: true);
        History.Current = null;
        History.ClearSelectionCommand.Execute(null);
        SetOutputSystem("");
        outputDirty = false;
        ResetResult();
        NotifyRevertState();
        Usage.Reset();
    }

    void ClearForSameLanguagePreflight(string sameIso, bool wasDetectedSameLanguage, string trimmedSource)
    {
        BeginTranslationWorkspaceReset();
        shownSource = trimmedSource;
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
        IsStale = false;
        if (wasDetectedSameLanguage)
        {
            SetDetectedLang(sameIso);
            LanguageHint = Loc.T("VM_Translate_AlreadyInLanguageHint", LanguageNames.Label(sameIso));
            LanguageHintIsWarn = false;
            Status = Loc.T("VM_Translate_AlreadyInLanguageStatus", LanguageNames.Label(sameIso));
        }
        else
        {
            LanguageHint = Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(sameIso));
            LanguageHintIsWarn = false;
            Status = Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(sameIso));
        }
        IsError = false;
    }

    void HandleSameLanguageException(SameLanguageException ex)
    {
        Usage.Reset();
        History.Current = null;
        History.ClearSelectionCommand.Execute(null);
        IsStale = false;
        SetDetectedLang(ex.Iso);
        LanguageHint = Loc.T("VM_Translate_AlreadyInLanguageHint", LanguageNames.Label(ex.Iso));
        LanguageHintIsWarn = false;
        Status = Loc.T("VM_Translate_AlreadyInLanguageStatus", LanguageNames.Label(ex.Iso));
        IsError = false;
    }

    void ClearRestoredRunningStatusIfNeeded()
    {
        if (string.Equals(Status, Loc.T("VM_Translate_RestoredRunningInBackground"), StringComparison.Ordinal))
        {
            IsError = false;
            Status = History.Current is not null ? Loc.T("VM_Translate_RestoredFromHistory") : "";
        }
    }

    void ReportChunkTranslationFailure(ChunkTranslationException chunkEx, ProviderRoute? route = null, Func<string, string>? restore = null)
    {
        SetOutputSystem(restore is not null ? restore(chunkEx.PartialOutput) : chunkEx.PartialOutput);
        outputDirty = false;
        UpdateStaleState("", showStatus: false);
        var inner = chunkEx.InnerException ?? chunkEx;
        var reason = ProviderErrorMessage(Loc.T("VM_Translate_WhatTranslation"), inner, route);
        ReportProviderError(Loc.T("VM_Translate_ChunkFailedIncomplete", chunkEx.FailedChunk, chunkEx.TotalChunks, reason), inner);
        if (chunkEx.BilledUsage is { } billed)
            Usage.SetUsage(billed);
        isPartialFailure = true;
        isTranslationError = !IsSecretBlocked;
        OnPropertyChanged(nameof(ExtrasEnabled));
        OnPropertyChanged(nameof(CanExportSound));
        OnPropertyChanged(nameof(CanApplyInsight));
        OnPropertyChanged(nameof(CanSpeak));
        OnPropertyChanged(nameof(CanRetry));
        NotifyExtrasCanExecuteChanged();
    }

    void SetDetectedLang(string iso)
    {
        detectedLang = iso;
        Detected = iso.Length > 0 ? Loc.T("VM_Translate_Detected", LanguageNames.Label(iso)) : "";
        SwapCommand.NotifyCanExecuteChanged();
        LockDetectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Romanises both sides of a finished translation and stores them on its entry; a failure
    /// leaves the panes as they are.</summary>
    async Task LoadTransliterationAsync(HistoryEntry entry, string source, string output, string from, string to, int myRun,
        ProviderRoute startedRoute, bool useRouteOverride)
    {
        if (!settings.WantsTransliteration(source)) return;
        try
        {
            await coordinator.TrackAsync(async () =>
            {
                TokenUsage? usage = null;
                var effectiveFrom = from == "auto" && detectedLang.Length > 0 ? detectedLang : from;
                var usedRoute = useRouteOverride ? startedRoute : settings.Route(QualityTier.Basic);
                var (translitSource, translitTarget) = await coordinator.TransliterationAsync(
                    source, output, effectiveFrom, to, u => usage = u,
                    routeOverride: startedRoute, useRouteOverride: useRouteOverride, onRouteUsed: r => usedRoute = r);
                if (disposed) return;
                // the request was paid even when a newer run has superseded this one
                AddUsage(entry, usage ?? TokenUsage.EstimatedFor(source, output), usedRoute);
                var romanisedSource = settings.TransliterationOnSource ? translitSource : "";
                History.SaveTransliteration(entry, romanisedSource, translitTarget);
                if (myRun != shown || !ReferenceEquals(History.Current, entry) || IsStale ||
                    !string.Equals((OutputText ?? "").Trim(), output.Trim(), StringComparison.Ordinal))
                    return; // the panes moved on, became stale, or output was edited
                TranslitSource = romanisedSource;
                TranslitTarget = translitTarget;
            });
        }
        catch
        {
            // the translation itself succeeded; never turn this into an error
        }
    }

    /// <summary>Stops the streaming run; whatever already arrived stays on screen.</summary>
    [RelayCommand]
    void Stop() => Cancel();

    /// <summary>Hides the alternatives card locally while keeping saved results in History; cancels an in-flight request.</summary>
    [RelayCommand]
    void CloseAlternatives()
    {
        var wasBusy = alternativesBusy;
        if (wasBusy && activeAlternativesDismiss is { } dismiss) dismiss.Dismissed = true;
        activeAlternativesDismiss = null;
        alternativesGen++;
        if (wasBusy) coordinator.CancelAlternatives();
        alternativesBusy = false;
        UpdateExtraBusy();
        AlternativesVisible = false;
        AlternativesFailed = false;
        AlternativesDescription = "";
        if (wasBusy) Status = Loc.T("VM_Translate_AlternativesCancelled");
    }

    /// <summary>Quietly loads Word Insights beside a finished translation when AutoInsights is enabled
    /// and the source fits within <see cref="AppSettings.AutoInsightsMaxChars"/>. Never blocks toolbar
    /// actions or spins the footer progress bar unless the user explicitly opens Key nuances while it runs.</summary>
    async Task LoadAutoInsightsAsync(HistoryEntry entry, string source, string output, string from, string to, int myRun,
        ProviderRoute startedRoute, bool useRouteOverride)
    {
        if (!settings.WantsAutoInsights(source) || !settings.HasProvider) return;
        if (string.IsNullOrWhiteSpace(output)) return;
        var autoRoute = !useRouteOverride && settings.AutoInsightsModel == AutoInsightsModelMode.BasicFast
            ? settings.Route(QualityTier.Basic)
            : startedRoute;
        if (IsQuietAutoInsightsSecretBlocked(source, output, autoRoute)) return;
        var myGen = ++insightsGen;
        var dismiss = new ExtraDismissFlag();
        activeInsightsDismiss = dismiss;
        var effectiveFrom = EffectiveFrom(from);
        var options = BuildInsightOptions(effectiveFrom, to);
        try
        {
            autoInsightsBusy = true;
            var fetched = await BilledAsync(entry, source, output, autoRoute,
                u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, autoRoute, options));
            if (disposed) return;
            EnsureOriginalPopulated(fetched);
            foreach (var item in fetched)
                if (item is not null) item.FromFullScan = true;
            var sameEntry = ReferenceEquals(entry, History.Current);
            var currentEntryOutput = sameEntry ? OutputText : entry.Output;
            var sameOutput = string.Equals((currentEntryOutput ?? "").Trim(), output.Trim(), StringComparison.Ordinal);
            if (settings.SaveExtras && !dismiss.Dismissed && sameOutput && (!sameEntry || myGen == insightsGen))
                History.SaveInsights(entry, fetched);
            if (!sameEntry || !sameOutput || myRun != shown || myGen != insightsGen || IsStale)
            {
                if (sameEntry && myGen == insightsGen && insightsBusy)
                {
                    InsightsDescription = "";
                    if (Insights.Count == 0) InsightsVisible = false;
                    if (string.Equals(Status, Loc.T("VM_Translate_ReadingNuance"), StringComparison.Ordinal))
                        Status = "";
                }
                return;
            }
            hasFullInsightsScan = true;
            InsightsDescription = "";
            InsightsFailed = false;
            Insights = fetched;
            SyncInsightsGlossaryState();
            if (insightsBusy)
            {
                InsightsVisible = fetched.Count > 0;
                Status = fetched.Count == 0
                    ? Loc.T("VM_Translate_NoInsights")
                    : Loc.T("VM_Translate_InsightsCount", fetched.Count);
            }
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myGen == insightsGen && insightsBusy)
            {
                InsightsDescription = "";
                if (Insights.Count == 0) InsightsVisible = false;
                Status = Loc.T("VM_Translate_InsightsCancelled");
            }
        }
        catch (Exception ex)
        {
            if (!disposed && myGen == insightsGen && insightsBusy)
            {
                InsightsFailed = true;
                InsightsDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, autoRoute);
                ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
            }
        }
        finally
        {
            if (myGen == insightsGen)
            {
                autoInsightsBusy = false;
                if (insightsBusy)
                {
                    insightsBusy = false;
                    UpdateExtraBusy();
                }
            }
        }
    }

    bool IsQuietAutoInsightsSecretBlocked(string source, string output, ProviderRoute route)
    {
        if (!settings.ShouldProtectSecrets(isQuickTranslate: false, route.BaseUrl))
            return false;
        if (IsSecretBlocked) return true;
        if (secretGuard.IsAllowed(source)) return false;
        var opts = settings.BuildSecretGuardOptions();
        return SecretGuard.Detect(source, opts) is not null || SecretGuard.Detect(output, opts) is not null;
    }

    /// <summary>Hides the word-insights card locally while keeping saved results in History; cancels in-flight insights or rewrite.</summary>
    [RelayCommand]
    void CloseInsights()
    {
        var wasBusy = insightsBusy;
        var wasAuto = autoInsightsBusy;
        var wasApplying = applyInsightBusy;
        if ((wasBusy || wasAuto) && activeInsightsDismiss is { } dismiss) dismiss.Dismissed = true;
        activeInsightsDismiss = null;
        insightsGen++;
        applyInsightGen++;
        if (wasBusy || wasAuto) coordinator.CancelInsights();
        if (wasApplying) coordinator.CancelApplyInsight();
        insightsBusy = false;
        autoInsightsBusy = false;
        applyInsightBusy = false;
        ClearActiveApplyingAlt();
        PopoverBusy = false;
        PopoverStatus = "";
        PopoverFailed = false;
        UpdateExtraBusy();
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsDescription = "";
        if (wasBusy) Status = Loc.T("VM_Translate_InsightsCancelled");
        else if (wasApplying) Status = Loc.T("VM_Translate_VariantApplyCancelled");
    }

    [RelayCommand]
    void CloseBackTranslation()
    {
        var wasBusy = backTranslationBusy;
        ClearBackTranslationState();
        if (wasBusy) Status = Loc.T("VM_Translate_BackTranslationCancelled");
    }

    // ---- clear -----------------------------------------------------------

    /// <summary>Empties the source and the translation it produced: both describe the deleted text.</summary>
    [RelayCommand]
    void ClearInput()
    {
        CommitOutputEdit();
        var wasRecording = Dictation.IsRecording;
        Cancel(speak: true, silentDictation: true, silentSpeak: true);
        shown = ++run; // a chunk or a romanisation still in flight belongs to the cleared text
        IsBusy = false;
        OnPropertyChanged(nameof(IsStreamingToShown));
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        History.Current = null;
        History.ClearSelectionCommand.Execute(null);
        InputText = "";
        SetOutputSystem("");
        outputDirty = false;
        ResetResult();
        NotifyRevertState();
        shownSource = "";
        shownOptions = CurrentOptionsSnapshot();
        shownLanguages = CurrentLanguageSnapshot();
        IsStale = false;
        Usage.Reset();
        Status = wasRecording ? Loc.T("VM_Dictation_RecordingDiscarded") : "";
        KeyboardHost?.FocusInput();
    }

    [RelayCommand]
    void ClearAll() => ClearInput();

    public void Cancel(bool speak = true, bool silentDictation = false, bool silentSpeak = false)
    {
        if (Dictation.IsRecording) Dictation.DiscardRecording(silent: silentDictation);
        Dictation.Cancel(silent: silentDictation);
        if (speak) Speak.Cancel(silent: silentSpeak);
        coordinator.Cancel();
    }

    /// <summary>Completes when no request is in flight - awaited after Cancel so a profile swap never disposes a running graph.</summary>
    public Task WhenIdleAsync() => coordinator.UntilIdleAsync();
}
