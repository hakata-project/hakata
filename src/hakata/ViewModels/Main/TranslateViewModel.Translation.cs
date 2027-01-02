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

    static string DoneStatus(TranslationOutcome outcome, string doneKey)
    {
        if (outcome.Truncated) return Loc.T("VM_Translate_DoneTruncated", outcome.Elapsed.TotalSeconds);
        if (outcome.IsTooShort) return Loc.T("VM_Translate_DoneTooShort", outcome.Elapsed.TotalSeconds);
        return Loc.T(doneKey, outcome.Elapsed.TotalSeconds);
    }

    // ---- history & drafts ------------------------------------------------

    enum DraftSaveOutcome
    {
        None,
        Saved,
        SavedMasked,
        SkippedSecret,
    }

    DraftSaveOutcome SaveCurrentDraftIfNeeded(bool allowDuringActiveRun = false, HistoryDraft? preserveDraft = null)
    {
        var raw = InputText ?? "";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            if (activeDraft is { } emptyDraft)
            {
                if (!ReferenceEquals(emptyDraft, inFlightDraft))
                    historyStore.RemoveDraft(emptyDraft);
                activeDraft = null;
                History.CurrentDraft = null;
                History.SelectDraftWithoutRestore(null);
            }
            return DraftSaveOutcome.None;
        }

        if (History.Current is { } current && string.Equals(current.Source.Trim(), trimmed, StringComparison.Ordinal))
            return DraftSaveOutcome.None;

        if (!allowDuringActiveRun && IsBusy && activeRunSavesToHistory && IsStreamingToShown &&
            string.Equals(shownSource, trimmed, StringComparison.Ordinal))
            return DraftSaveOutcome.None;

        var from = ResolveSource("auto");
        var to = ResolveTarget(settings.TargetLang);
        RefreshSecretDetection();
        if (!HasSecretWarning && !secretGuard.MatchesSafeMask(raw) &&
            activeDraft is { } existingDraft &&
            historyStore.ContainsDraft(existingDraft) &&
            string.Equals(raw, existingDraft.Source, StringComparison.Ordinal) &&
            string.Equals(from, existingDraft.From, StringComparison.Ordinal) &&
            string.Equals(to, existingDraft.To, StringComparison.Ordinal))
            return DraftSaveOutcome.None;

        if (!secretGuard.TryPrepareForDraft(raw, out var safeSource, out var wasMasked))
            return DraftSaveOutcome.SkippedSecret;

        var lineageEntryId = activeDraft is not null
            ? activeDraft.LineageEntryId
            : History.Current is { } cur && historyStore.Contains(cur)
                ? cur.Id
                : lastLineageEntry is { } lin && historyStore.Contains(lin) && HistoryGrouping.AreSimilar(lin.Source, trimmed)
                    ? lin.Id
                    : "";

        var detachInFlightDraft = ReferenceEquals(activeDraft, inFlightDraft) &&
            !(allowDuringActiveRun &&
              !string.IsNullOrWhiteSpace(inFlightSource) &&
              string.Equals(trimmed, inFlightSource.Trim(), StringComparison.Ordinal));
        var editingDraft = detachInFlightDraft ? null : activeDraft;
        var saved = historyStore.SaveDraft(
            safeSource,
            from,
            to,
            lineageEntryId,
            editing: editingDraft,
            preserve: preserveDraft,
            preserveAlso: inFlightDraft);
        activeDraft = saved;
        if (saved is null)
            return DraftSaveOutcome.None;
        return wasMasked ? DraftSaveOutcome.SavedMasked : DraftSaveOutcome.Saved;
    }

    void ClearInFlightRun()
    {
        inFlightSource = null;
        inFlightFrom = "auto";
        inFlightTo = "en";
        inFlightLineageEntryId = "";
        inFlightRouteUrl = null;
        inFlightMayUseBasic = false;
        inFlightDraft = null;
        inFlightDraftSource = null;
    }

    DraftSaveOutcome SaveInFlightBackgroundDraftIfNeeded(HistoryDraft? preserveDraft = null)
    {
        if (string.IsNullOrWhiteSpace(inFlightSource))
            return DraftSaveOutcome.None;

        var trimmedInFlight = inFlightSource.Trim();
        if (History.Current is null &&
            string.Equals(trimmedInFlight, (InputText ?? "").Trim(), StringComparison.Ordinal))
            return DraftSaveOutcome.None;

        if (!secretGuard.TryPrepareBackgroundForDraft(
                inFlightSource,
                inFlightRouteUrl,
                ActiveRoute.BaseUrl,
                inFlightMayUseBasic,
                out var safeSource,
                out var wasMasked))
            return DraftSaveOutcome.SkippedSecret;

        if (inFlightDraft is { } existingDraft &&
            historyStore.ContainsDraft(existingDraft) &&
            string.Equals(safeSource, existingDraft.Source, StringComparison.Ordinal) &&
            string.Equals(inFlightFrom, existingDraft.From, StringComparison.Ordinal) &&
            string.Equals(inFlightTo, existingDraft.To, StringComparison.Ordinal))
            return DraftSaveOutcome.None;

        var saved = historyStore.SaveDraft(
            safeSource,
            inFlightFrom,
            inFlightTo,
            inFlightLineageEntryId,
            editing: inFlightDraft,
            preserve: preserveDraft);
        inFlightDraft = saved;
        inFlightDraftSource = saved?.Source.Trim();
        if (saved is null)
            return DraftSaveOutcome.None;
        return wasMasked ? DraftSaveOutcome.SavedMasked : DraftSaveOutcome.Saved;
    }

    /// <summary>Persists untranslated workspace input and any unfinished background run to drafts on window close or profile switch.</summary>
    public void SavePendingDraftOnClose()
    {
        if (disposed) return;
        var inputMatchesInFlight = !string.IsNullOrWhiteSpace(inFlightSource) &&
            History.Current is null &&
            string.Equals((InputText ?? "").Trim(), inFlightSource.Trim(), StringComparison.Ordinal);
        var currentOutcome = SaveCurrentDraftIfNeeded(allowDuringActiveRun: true);
        if (!string.IsNullOrWhiteSpace(inFlightSource) && activeDraft is not null)
        {
            var activeMatchesInFlight =
                string.Equals(activeDraft.Source.Trim(), inFlightSource.Trim(), StringComparison.Ordinal) ||
                (inputMatchesInFlight && currentOutcome == DraftSaveOutcome.SavedMasked);
            if (activeMatchesInFlight &&
                (inFlightDraft is null || !historyStore.ContainsDraft(inFlightDraft) || ReferenceEquals(inFlightDraft, activeDraft)))
            {
                inFlightDraft = activeDraft;
                inFlightDraftSource = activeDraft.Source.Trim();
            }
        }
        SaveInFlightBackgroundDraftIfNeeded(preserveDraft: activeDraft);
    }

    void Restore(HistoryEntry entry)
    {
        CommitOutputEdit();
        SaveCurrentDraftIfNeeded();
        activeDraft = null;
        History.CurrentDraft = null;
        History.SelectDraftWithoutRestore(null);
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
        lastLineageEntry = entry;
        History.Current = entry;
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        // shownSource and target/output state first so assigning InputText never reads as an edit or flickers IsStale
        shownSource = entry.Source.Trim();
        shownOptions = CurrentOptionsSnapshot();
        SetOutputSystem(entry.Output);
        outputDirty = false;
        // for a language that the list no longer has the box shows what the next request uses, and the result is stale:
        // alternatives and the other extras would ask for that language and be saved to this entry
        SetLanguages(Languages.CanonicalIso(entry.From) ?? "auto", Languages.CanonicalIso(entry.To) ?? settings.TargetLang);
        if (!Languages.IsKnown(entry.To))
            shownLanguages = shownLanguages with { Target = entry.To };
        ResetResult();
        InputText = entry.Source;
        // extras stored on the entry come back with it, no new request needed
        ShowAlternatives(entry.AlternativesDescription, entry.Alternatives);
        insightVersions = entry.InsightVersions;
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
        UpdateStaleState("VM_Translate_StaleLanguagesChanged", showStatus: false);
        NotifyRevertState();
        RefreshSecretDetection();
        Status = wasRecording
            ? Loc.T("VM_Dictation_RecordingDiscarded")
            : IsBusy
                ? Loc.T("VM_Translate_RestoredRunningInBackground")
                : Loc.T("VM_Translate_RestoredFromHistory");
        ResumeRequests(entry);
    }

    void RestoreDraft(HistoryDraft draft)
    {
        if (ReferenceEquals(draft, activeDraft))
        {
            History.SelectDraftWithoutRestore(draft);
            History.ClearSelectionCommand.Execute(null);
            KeyboardHost?.FocusInput();
            return;
        }
        CommitOutputEdit();
        SaveCurrentDraftIfNeeded(preserveDraft: draft);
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
        activeDraft = draft;
        History.CurrentDraft = draft;
        History.SelectDraftWithoutRestore(draft);
        History.Current = null;
        History.ClearSelectionCommand.Execute(null);
        lastLineageEntry = draft.LineageEntryId.Length > 0 ? historyStore.FindEntryById(draft.LineageEntryId) : null;
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        LanguageHint = "";
        LanguageHintIsWarn = false;
        shownSource = "";
        shownOptions = CurrentOptionsSnapshot();
        SetOutputSystem("");
        outputDirty = false;
        SetLanguages(Languages.CanonicalIso(draft.From) ?? "auto", Languages.CanonicalIso(draft.To) ?? settings.TargetLang);
        shownLanguages = CurrentLanguageSnapshot();
        ResetResult();
        InputText = draft.Source;
        IsStale = false;
        Usage.Reset();
        NotifyRevertState();
        RefreshSecretDetection();
        Status = wasRecording
            ? Loc.T("VM_Dictation_RecordingDiscarded")
            : IsBusy
                ? Loc.T("VM_Translate_RestoredRunningInBackground")
                : Loc.T("VM_Translate_RestoredDraft");
        KeyboardHost?.FocusInput();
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
        if (!string.Equals((InputText ?? "").Trim(), source.Trim(), StringComparison.Ordinal))
            SaveCurrentDraftIfNeeded();
        activeDraft = null;
        History.CurrentDraft = null;
        History.SelectDraftWithoutRestore(null);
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
        lastLineageEntry = null;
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
        autoInsightsGen++;
        backTranslationGen++;
        applyInsightGen++;
        CancelUnsavableRequests();
        if (wasApplying) coordinator.CancelApplyInsight();
        alternativesBusy = false;
        insightsBusy = false;
        autoInsightsBusy = false;
        backTranslationBusy = false;
        applyInsightBusy = false;
        ClearActiveApplyingAlt();
        hasFullInsightsScan = false;
        UpdateExtraBusy();
        unsavedOriginal = "";
        ShowAlternatives("", []);
        insightVersions = [];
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

    bool MayUseBasicRoute(string source, string trimmed, string resolvedFrom) =>
        !HasSessionModelOverride && Chrome.Tier != QualityTier.Basic &&
        (resolvedFrom == "auto" ||
         LocalLanguageDetector.CheckScriptAndDetect(trimmed, resolvedFrom, out _) ||
         settings.WantsTransliteration(source));

    internal void RefreshSecretDetection(bool resetAllowed = false, bool ignoreSafeMask = false)
    {
        var source = InputText ?? "";
        var trimmed = source.Trim();
        var routeUrl = ActiveRoute.BaseUrl;
        var resolvedFrom = ResolveSource("auto");
        var mayUseBasic = MayUseBasicRoute(source, trimmed, resolvedFrom);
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
        ClearInFlightRun();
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
            allowRouteRule: allowRouteRule,
            ownLanguages: LanguageCatalog.OwnLanguages(settings, historyStore.SnapshotEntries()));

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
            Usage.SetUsage(outcome.Entry, outcome.Usage, startedRoute);
            Status = DoneStatus(outcome, "VM_Translate_DoneSafely");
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
                Usage.SetUsage(new TokenUsage(TokenUsage.Estimate(session.MaskedText.Trim()), TokenUsage.Estimate(streamed), Estimated: true), startedRoute);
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
        ClearInFlightRun();
        shown = myRun; // ...and the panes
        OnPropertyChanged(nameof(IsStreamingToShown));
        var requestedSource = ResolveSource("auto");
        var mayUseBasic = MayUseBasicRoute(InputText ?? "", text, requestedSource);
        var allowRouteRule = manualTargetForText is null || !string.Equals(manualTargetForText, text, StringComparison.Ordinal);
        var preflight = TranslationRouteResolver.ResolvePreflight(
            settings,
            text,
            requestedSource,
            ResolveTarget(settings.TargetLang),
            isQuickTranslate: false,
            allowRouteRule: allowRouteRule,
            ownLanguages: LanguageCatalog.OwnLanguages(settings, historyStore.SnapshotEntries()));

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

        var lineageEntry = History.Current ?? lastLineageEntry;
        var translatingDraft = activeDraft;
        var translatingDraftSource = translatingDraft?.Source.Trim();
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
        var runMeta = HistoryRunMeta.From(startedRoute, settings.Options.Snapshot());
        var hasSessionOverride = HasSessionModelOverride;
        var resolvedFrom = from;
        if (saveToHistory)
        {
            inFlightSource = text;
            inFlightFrom = from;
            inFlightTo = to;
            inFlightLineageEntryId = lineageEntry is not null && historyStore.Contains(lineageEntry) ? lineageEntry.Id : "";
            inFlightRouteUrl = startedRoute.BaseUrl;
            inFlightMayUseBasic = mayUseBasic;
            inFlightDraft = translatingDraft;
            inFlightDraftSource = translatingDraftSource;
        }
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
                iso =>
                {
                    resolvedFrom = iso;
                    if (myRun == run && inFlightSource is not null) inFlightFrom = iso;
                    if (myRun == shown) SetDetectedLang(iso);
                },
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
                        if (myRun == run && inFlightSource is not null) inFlightTo = to;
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
                detectOnRouteOverride: hasSessionOverride,
                lineage: lineageEntry);
            if (disposed || myRun != run) return; // a clear or profile swap superseded this run; its result belongs to nobody
            var completedDraft = inFlightDraft ?? translatingDraft;
            var completedDraftSource = inFlightDraft is not null ? inFlightDraftSource : translatingDraftSource;
            ClearInFlightRun();
            if (saveToHistory)
            {
                RemoveTranslatedDraft(completedDraft, text, completedDraftSource);
                History.Refresh(); // the finished entry lands in the list even if the user moved on
            }
            if (myRun != shown)
            {
                ClearRestoredRunningStatusIfNeeded();
                return; // the panes show another entry now - leave them alone
            }
            if (saveToHistory) lastLineageEntry = outcome.Entry;
            History.Current = saveToHistory ? outcome.Entry : null;
            NotifyRevertState();
            // A fresh result is what the panes and the star now show, so a row picked before the run no longer keeps the focus.
            History.ClearSelectionCommand.Execute(null);
            UpdateStaleState("", showStatus: false);
            Status = DoneStatus(outcome, "VM_Translate_Done");
            Usage.SetUsage(outcome.Entry, outcome.Usage, startedRoute); // live run stays repricable from the footer flyout
            // cosmetic and slower than the translation: it lands beside the finished text, never on the status line
            if (saveToHistory)
            {
                _ = LoadTransliterationAsync(outcome.Entry, text, streamed, from, to, myRun, startedRoute, hasSessionOverride);
                _ = LoadAutoInsightsAsync(outcome.Entry, text, streamed, resolvedFrom, to, startedRoute);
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
            if (streamed.Trim().Length > 0 && saveToHistory &&
                coordinator.CommitCancelled(text, streamed, resolvedFrom, to, startedRoute, meta: runMeta, lineage: lineageEntry) is { } entry)
            {
                var cancelledDraft = inFlightDraft ?? translatingDraft;
                var cancelledDraftSource = inFlightDraft is not null ? inFlightDraftSource : translatingDraftSource;
                ClearInFlightRun();
                RemoveTranslatedDraft(cancelledDraft, text, cancelledDraftSource);
                History.Refresh(); // the partial is in the list even if the user moved on
                if (myRun != shown)
                {
                    ClearRestoredRunningStatusIfNeeded();
                    return;
                }
                lastLineageEntry = entry;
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
                    if (!saveToHistory)
                        Usage.SetUsage(TokenUsage.EstimatedFor(text, streamed), startedRoute); // no entry exists, so the footer keeps the bare estimate
                }
                Status = Loc.T("VM_Translate_Cancelled");
            }
        }
        catch (ChunkTranslationException chunkEx)
        {
            if (disposed || myRun != run) return;
            if (chunkEx.Entry is not null)
            {
                var chunkDraft = inFlightDraft ?? translatingDraft;
                var chunkDraftSource = inFlightDraft is not null ? inFlightDraftSource : translatingDraftSource;
                ClearInFlightRun();
                RemoveTranslatedDraft(chunkDraft, text, chunkDraftSource);
            }
            History.Refresh(); // the finished part is in the list even if the user moved on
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
            if (myRun == run)
            {
                ClearInFlightRun();
                IsBusy = false;
            }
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
            Status = History.Current is not null
                ? Loc.T("VM_Translate_RestoredFromHistory")
                : History.CurrentDraft is not null
                    ? Loc.T("VM_Translate_RestoredDraft")
                    : "";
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
        if (chunkEx.Entry is { } entry)
        {
            lastLineageEntry = entry;
            History.Current = entry;
            NotifyRevertState();
            History.ClearSelectionCommand.Execute(null);
            Usage.SetUsage(entry);
        }
        else if (chunkEx.BilledUsage is { } billed)
            Usage.SetUsage(billed, route);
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

    /// <summary>Romanises the shown sides of a finished translation and stores them on its entry; a failure
    /// leaves the panes as they are.</summary>
    async Task LoadTransliterationAsync(HistoryEntry entry, string source, string output, string from, string to, int myRun,
        ProviderRoute startedRoute, bool useRouteOverride)
    {
        if (!settings.WantsTransliteration(source)) return;
        try
        {
            await coordinator.TrackAsync(async () =>
            {
                var effectiveFrom = from == "auto" && detectedLang.Length > 0 ? detectedLang : from;
                // the request was paid even when a newer run has superseded this one
                var (translitSource, translitTarget) = await coordinator.TransliterationAsync(
                    settings.TransliterationOnSource ? source : "", output, effectiveFrom, to,
                    (usage, usedRoute) => { if (!disposed) AddUsage(entry, usage, usedRoute); },
                    routeOverride: startedRoute, useRouteOverride: useRouteOverride);
                if (disposed) return;
                History.SaveTransliteration(entry, translitSource, translitTarget);
                if (myRun != shown || !ReferenceEquals(History.Current, entry) || IsStale ||
                    !string.Equals((OutputText ?? "").Trim(), output.Trim(), StringComparison.Ordinal))
                    return; // the panes moved on, became stale, or output was edited
                TranslitSource = translitSource;
                TranslitTarget = translitTarget;
            });
        }
        catch
        {
            // the translation itself succeeded; never turn this into an error
        }
    }

    /// <summary>Stops the streaming run and the requests of the shown entry; whatever already arrived stays on screen.
    /// The requests of other entries go on.</summary>
    [RelayCommand]
    void Stop()
    {
        CancelRun();
        CancelRequests(runningRequests.FindAll(IsShown));
    }

    /// <summary>Quietly loads Word Insights beside a finished translation when AutoInsights is enabled
    /// and the source fits within <see cref="AppSettings.AutoInsightsMaxChars"/>. Never blocks toolbar
    /// actions or spins the footer progress bar unless the user explicitly opens Key nuances while it runs.</summary>
    async Task LoadAutoInsightsAsync(HistoryEntry entry, string source, string output, string from, string to,
        ProviderRoute startedRoute)
    {
        if (!settings.WantsAutoInsights(source) || !settings.HasProvider) return;
        if (string.IsNullOrWhiteSpace(output)) return;
        var autoRoute = settings.InsightsRoute(startedRoute);
        if (IsQuietAutoInsightsSecretBlocked(source, output, autoRoute)) return;
        var request = StartRequest(entry, isForInsights: true, isQuiet: true);
        var effectiveFrom = EffectiveFrom(from);
        var options = BuildInsightOptions(effectiveFrom, to);
        try
        {
            autoInsightsBusy = true;
            var fetched = await BilledAsync(entry, source, output, autoRoute,
                u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u, autoRoute, options, request.Token));
            if (disposed) return;
            EnsureOriginalPopulated(fetched);
            foreach (var item in fetched)
                if (item is not null) item.FromFullScan = true;
            var isShown = IsShown(request);
            // the user may have asked about single words and applied their variants meanwhile
            var currentOutput = isShown ? OutputText : entry.Output;
            var priorInsights = isShown ? ShownInsights() : entry.Insights;
            var combined = MergeFullScan(priorInsights, fetched, currentOutput, isRescan: false);
            // the scan may name a longer phrase for a looked up word; that lookup is paid too and may be in use now
            combined.AddRange(priorInsights.Where(i => !i.FromFullScan && !i.CanRevertWord && FindUpdated(combined, i) is null).ToList());
            if (settings.SaveExtras && !request.Dismissed)
                History.SaveInsights(entry, combined);
            if (!isShown || IsStale)
            {
                if (isShown && !request.IsQuiet)
                {
                    InsightsDescription = "";
                    if (Insights.Count == 0) InsightsVisible = false;
                    if (string.Equals(Status, Loc.T("VM_Translate_ReadingNuance"), StringComparison.Ordinal))
                        Status = "";
                }
                return;
            }
            hasFullInsightsScan = true;
            var pick = InsightPick;
            Insights = combined;
            SwitchPopoverTo(combined);
            // the new list resets the question which word to replace, but nobody has answered it yet
            if (pick is not null && FindUpdated(combined, pick.Insight) is { } asked) InsightPick = pick with { Insight = asked };
            SyncInsightsGlossaryState();
            if (!request.IsQuiet)
            {
                InsightsDescription = "";
                InsightsFailed = false;
                InsightsVisible = combined.Count > 0;
                Status = combined.Count == 0
                    ? Loc.T("VM_Translate_NoInsights")
                    : Loc.T("VM_Translate_InsightsCount", combined.Count);
            }
        }
        catch (OperationCanceledException)
        {
            if (!disposed && IsShown(request) && !request.IsQuiet)
            {
                InsightsDescription = "";
                if (Insights.Count == 0) InsightsVisible = false;
                Status = Loc.T("VM_Translate_InsightsCancelled");
            }
        }
        catch (Exception ex)
        {
            if (!disposed && IsShown(request) && !request.IsQuiet)
            {
                InsightsFailed = true;
                InsightsDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatInsightsCap"), ex, autoRoute);
                ReportProviderError(Loc.T("VM_Translate_InsightsFailed"), ex);
            }
        }
        finally
        {
            EndRequest(request);
            if (IsShown(request))
            {
                if (request.IsQuiet) autoInsightsBusy = false;
                else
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
        var wasApplying = applyInsightBusy;
        DismissShownRequest(isForInsights: true);
        applyInsightGen++;
        if (wasApplying) coordinator.CancelApplyInsight();
        insightsBusy = false;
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

    // ---- clear & new -----------------------------------------------------

    void RemoveTranslatedDraft(HistoryDraft? draft, string translatedSource, string? expectedDraftSource = null)
    {
        if (draft is null) return;
        var currentSource = draft.Source.Trim();
        var matchesTranslated = string.Equals(currentSource, translatedSource.Trim(), StringComparison.Ordinal);
        var matchesOriginal = expectedDraftSource is not null &&
                              string.Equals(currentSource, expectedDraftSource, StringComparison.Ordinal);
        if (!matchesTranslated && !matchesOriginal)
            return;
        historyStore.RemoveDraft(draft);
        if (ReferenceEquals(activeDraft, draft))
        {
            activeDraft = null;
            History.CurrentDraft = null;
            History.SelectDraftWithoutRestore(null);
        }
    }

    /// <summary>Saves untranslated source text to drafts and starts a clean workspace.</summary>
    [RelayCommand]
    void NewTranslation() => ResetWorkspace(saveDraft: true);

    [RelayCommand]
    void ClearAll() => NewTranslation();

    /// <summary>Empties the source and the translation it produced without creating a draft.</summary>
    [RelayCommand]
    void ClearInput() => ResetWorkspace(saveDraft: false);

    void ResetWorkspace(bool saveDraft)
    {
        CommitOutputEdit();
        var draftOutcome = DraftSaveOutcome.None;
        if (saveDraft)
        {
            draftOutcome = SaveCurrentDraftIfNeeded(allowDuringActiveRun: true);
            var bgOutcome = SaveInFlightBackgroundDraftIfNeeded(preserveDraft: activeDraft);
            if (draftOutcome == DraftSaveOutcome.None)
                draftOutcome = bgOutcome;
        }
        else if (activeDraft is { } discardingDraft)
        {
            historyStore.RemoveDraft(discardingDraft);
        }
        activeDraft = null;
        History.CurrentDraft = null;
        History.SelectDraftWithoutRestore(null);

        var wasRecording = Dictation.IsRecording;
        shown = ++run; // a chunk or a romanisation still in flight belongs to the cleared text
        ClearInFlightRun();
        CancelRun(silentDictation: true, silentSpeak: true);
        IsBusy = false;
        OnPropertyChanged(nameof(IsStreamingToShown));
        secretGuard.ClearCurrent();
        manualTargetForText = null;
        lastLineageEntry = null;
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
        Status = wasRecording
            ? Loc.T("VM_Dictation_RecordingDiscarded")
            : draftOutcome switch
            {
                DraftSaveOutcome.Saved => Loc.T("VM_Translate_SavedToDrafts"),
                DraftSaveOutcome.SavedMasked => Loc.T("VM_Translate_SavedToDraftsMasked"),
                DraftSaveOutcome.SkippedSecret => Loc.T("VM_Translate_DraftSkippedSecret"),
                _ => "",
            };
        KeyboardHost?.FocusInput();
    }

    /// <summary>Cancels everything, also the requests of the entries that are not shown.</summary>
    public void Cancel(bool speak = true, bool silentDictation = false, bool silentSpeak = false)
    {
        CancelRun(speak, silentDictation, silentSpeak);
        CancelRequests(runningRequests);
    }

    /// <summary>Cancels all but the requests for alternatives and insights.</summary>
    void CancelRun(bool speak = true, bool silentDictation = false, bool silentSpeak = false)
    {
        if (Dictation.IsRecording) Dictation.DiscardRecording(silent: silentDictation);
        Dictation.Cancel(silent: silentDictation);
        if (speak) Speak.Cancel(silent: silentSpeak);
        coordinator.Cancel();
    }

    /// <summary>Completes when no request is in flight - awaited after Cancel so a profile swap never disposes a running graph.</summary>
    public Task WhenIdleAsync() => coordinator.UntilIdleAsync();
}
