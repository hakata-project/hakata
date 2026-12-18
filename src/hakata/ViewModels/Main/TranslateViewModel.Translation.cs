using System;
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
    sealed class SameLanguageException(string iso) : Exception
    {
        public string Iso { get; } = iso;
    }

    /// <summary>
    /// The provider bills speech too. The amount joins the entry the panel is showing; a dictation made
    /// before any translation rides on the next entry instead of vanishing.
    /// </summary>
    void AddCost(double cost)
    {
        if (cost <= 0) return;
        if (History.AddCost(cost) && History.Current is { } current) Usage.SetUsage(current);
        else coordinator.AddPendingCost(cost);
    }

    /// <summary>Speech is billed to the entry that was current when the render started; an entry that
    /// vanished meanwhile (or none at all) lets the amount ride the next one.</summary>
    void AddCost(HistoryEntry? entry, double cost)
    {
        if (cost <= 0) return;
        if (entry is null || !History.AddCost(entry, cost)) coordinator.AddPendingCost(cost);
        else if (ReferenceEquals(entry, History.Current)) Usage.SetUsage(entry);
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
            if (ReferenceEquals(entry, History.Current)) Usage.SetUsage(entry);
            return;
        }
        coordinator.AddPendingUsage(usage, route);
    }

    void ReportProviderError(string status, Exception ex) =>
        statusSink.ReportProviderError(status, ex);

    string ProviderErrorMessage(string what, Exception ex) =>
        ProviderErrors.StatusMessage(ex, what, settings.Route(Chrome.Tier).BaseUrl);

    // ---- history ---------------------------------------------------------

    void Restore(HistoryEntry entry)
    {
        CommitOutputEdit();
        // a selection switch must not kill a speak render or a translation in flight: both finish and
        // land on the entry they started for, they just stop repainting the panes from here on
        if (Dictation.IsRecording) Dictation.DiscardRecording();
        Dictation.Cancel();
        shown++; // chunks still arriving belong to the replaced view
        History.Current = entry;
        // shownSource first: assigning InputText before it would read as an edit and flicker IsStale
        shownSource = entry.Source.Trim();
        InputText = entry.Source;
        SetOutputSystem(entry.Output);
        outputDirty = false;
        SetLanguages(entry.From, entry.To);
        ResetResult();
        // extras stored on the entry come back with it, no new request needed
        AlternativesDescription = entry.AlternativesDescription;
        Alternatives = entry.Alternatives;
        AlternativesVisible = Alternatives.Count > 0;
        Insights = entry.Insights;
        InsightsVisible = Insights.Count > 0;
        Usage.SetUsage(entry); // the footer re-renders the entry's own frozen usage, not the live prices
        // the romanisation was paid for once: restoring the entry brings it back with the text
        TranslitSource = entry.TranslitSource;
        TranslitTarget = entry.TranslitTarget;
        IsStale = false; // the restored output matches the restored source (shownSource set above)
        OnPropertyChanged(nameof(CanRevertOutput));
        OnPropertyChanged(nameof(VersionDiffVisible));
        OnPropertyChanged(nameof(OriginalOutputText));
        RevertOutputCommand.NotifyCanExecuteChanged();
        ToggleVersionDiffCommand.NotifyCanExecuteChanged();
        Status = Loc.T("VM_Translate_RestoredFromHistory");
    }

    internal void LoadFromQuickTranslate(string source, string fromIso, string toIso, HistoryEntry? entry)
    {
        if (entry is not null)
        {
            Restore(entry);
            return;
        }

        CommitOutputEdit();
        if (Dictation.IsRecording) Dictation.DiscardRecording();
        Dictation.Cancel();
        shown++;
        History.Current = null;
        shownSource = "";
        SetOutputSystem("");
        outputDirty = false;
        SetLanguages(fromIso, toIso);
        InputText = source;
        ResetResult();
        IsStale = false;
        Status = "";
    }

    /// <summary>A fresh translation (or a restored one) starts with empty side panels.</summary>
    void ResetResult()
    {
        alternativesGen++;
        insightsGen++;
        backTranslationGen++;
        applyInsightGen++;
        alternativesBusy = false;
        insightsBusy = false;
        backTranslationBusy = false;
        applyInsightBusy = false;
        UpdateExtraBusy();
        Alternatives = [];
        AlternativesVisible = false;
        AlternativesFailed = false;
        AlternativesDescription = "";
        Insights = [];
        InsightsVisible = false;
        InsightsFailed = false;
        InsightsDescription = "";
        ClearBackTranslationState();
        ShowVersionDiff = false;
        SetDetectedLang("");
        TranslitSource = "";
        TranslitTarget = "";
        IsError = false;
    }

    void ClearBackTranslationState()
    {
        backTranslationGen++;
        backTranslationBusy = false;
        UpdateExtraBusy();
        BackTranslationVisible = false;
        BackTranslationText = "";
        BackTranslationFailed = false;
        BackTranslationDescription = "";
    }

    // ---- secret protection -----------------------------------------------

    static string SecretPausedStatus => Loc.T("VM_Translate_SecretPaused");

    internal void RefreshSecretDetection(bool resetAllowed = false)
    {
        if (resetAllowed)
            allowedSecretText = null;
        var source = InputText ?? "";
        var trimmed = source.Trim();
        var routeUrl = settings.Route(Chrome.Tier).BaseUrl;
        var resolvedFrom = ResolveSource("auto");
        var mayUseBasic = Chrome.Tier != QualityTier.Basic &&
            (resolvedFrom == "auto" ||
             LocalLanguageDetector.CheckScriptAndDetect(trimmed, resolvedFrom, out _) ||
             settings.WantsTransliteration(source));
        var protect = mayUseBasic
            ? settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl, settings.Route(QualityTier.Basic).BaseUrl)
            : settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl);
        if (!protect || trimmed.Length == 0)
        {
            allowedSecretText = null;
            currentSecretDetection = null;
            lastScannedInput = source;
            lastScannedProtected = protect;
            lastScannedLevel = settings.SecretProtectionLevel;
            lastScannedDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
            return;
        }

        var options = settings.BuildSecretGuardOptions();
        SecretDetection? detection;
        if (lastScannedProtected &&
            lastScannedLevel == options.Level &&
            string.Equals(lastScannedInput, source, StringComparison.Ordinal))
        {
            detection = lastScannedDetection;
        }
        else
        {
            detection = SecretGuard.Detect(source, options);
            lastScannedInput = source;
            lastScannedProtected = true;
            lastScannedLevel = options.Level;
            lastScannedDetection = detection;
        }

        if (detection is null)
        {
            allowedSecretText = null;
            currentSecretDetection = null;
            HasSecretWarning = false;
            SecretWarningText = "";
            IsSecretBlocked = false;
            CanMaskSecret = false;
            return;
        }

        var allowed = string.Equals(allowedSecretText, trimmed, StringComparison.Ordinal);
        if (!allowed)
            allowedSecretText = null;

        var hasSurroundingText = SecretGuard.HasTranslatableTextOutsideSpans(source, detection);
        currentSecretDetection = detection;
        HasSecretWarning = true;
        IsSecretBlocked = !allowed;
        CanMaskSecret = !allowed && detection.CanMask && hasSurroundingText;

        if (detection.IsIncomplete && detection.Spans is not { Count: > 0 })
        {
            SecretWarningText = allowed
                ? Loc.T("VM_Translate_SecretIncompleteAllowed")
                : Loc.T("VM_Translate_SecretIncompleteBlocked");
            return;
        }

        var label = detection.FormatSummary();
        SecretWarningText = allowed
            ? Loc.T("VM_Translate_SecretDetectedAllowed", label)
            : hasSurroundingText
                ? Loc.T("VM_Translate_SecretDetectedBlocked", label)
                : Loc.T("VM_Translate_SecretDetectedOnly", label);
    }

    [RelayCommand(CanExecute = nameof(CanRunSecretAction))]
    Task MaskAndTranslateAsync()
    {
        if (disposed || !CanRunSecretAction) return Task.CompletedTask;
        var source = InputText ?? "";
        if (string.IsNullOrWhiteSpace(source)) return Task.CompletedTask;

        var masked = SecretGuard.Mask(source, currentSecretDetection, settings.BuildSecretGuardOptions());
        allowedSecretText = null;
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

        RefreshSecretDetection();
        if (currentSecretDetection is not { CanMask: true })
            return;

        var session = SecretGuard.MaskForRoundTrip(source, currentSecretDetection, settings.BuildSecretGuardOptions());
        if (session.Entries.Count == 0 || !session.HasTranslatableText)
        {
            Status = Loc.T("VM_Translate_OnlySecrets");
            IsError = false;
            return;
        }

        var myRun = ++run;
        shown = myRun;
        var from = ResolveSource("auto");
        var to = ResolveTarget(settings.TargetLang);
        if (from != "auto" && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            Status = Loc.T("VM_Translate_SameLanguage", LanguageNames.Label(from));
            return;
        }

        CommitOutputEdit();
        History.Current = null;
        SetOutputSystem("");
        outputDirty = false;
        ResetResult();
        NotifyRevertState();
        IsStale = false;
        shownSource = source.Trim();

        try
        {
            IsBusy = true;
            Status = Loc.T("VM_Translate_TranslatingSafely");
            var outcome = await coordinator.TranslateAsync(
                session.MaskedText.Trim(), from, to, Chrome.Tier,
                soFar => { if (myRun == shown) SetOutputSystem(session.Restore(soFar)); },
                iso => { if (myRun == shown) SetDetectedLang(iso); },
                (current, total) => { if (myRun == shown && total > 1) Status = Loc.T("VM_Translate_TranslatingSafelyChunk", current, total); },
                saveToHistory: false);
            if (disposed || myRun != run || myRun != shown) return;
            SetOutputSystem(session.Restore(outcome.Entry.Output));
            History.Current = null;
            Usage.SetUsage(outcome.Entry);
            Status = Loc.T("VM_Translate_DoneSafely", outcome.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            if (!disposed && myRun == run && myRun == shown) Status = Loc.T("VM_Translate_Cancelled");
        }
        catch (Exception ex)
        {
            if (!disposed && myRun == run && myRun == shown)
                ReportProviderError(ProviderErrorMessage(Loc.T("VM_Translate_WhatTranslation"), ex), ex);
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
        allowedSecretText = trimmed;
        RefreshSecretDetection();
        return TranslateAsync();
    }

    // ---- translation -----------------------------------------------------

    [RelayCommand]
    public async Task TranslateAsync()
    {
        var text = InputText?.Trim() ?? "";
        if (text.Length == 0)
        {
            Status = Loc.T("VM_Translate_NothingToTranslate");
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
        var from = ResolveSource("auto");
        var to = ResolveTarget(settings.TargetLang);
        string? mismatchedFrom = null;
        string? flipHint = null;
        var allowRouteRule = manualTargetForText is null || !string.Equals(manualTargetForText, text, StringComparison.Ordinal);
        var targetChosenByRule = false;
        LanguageDetectionResult? localDet = null;
        if (from != "auto")
        {
            if (LocalLanguageDetector.CheckScriptAndDetect(text, from, out localDet))
            {
                mismatchedFrom = from;
                from = "auto";
                SetLanguages("auto", to);
            }
        }
        else
        {
            localDet = LocalLanguageDetector.Detect(text);
        }

        string? localDetectedIso = null;
        if (from == "auto" && localDet is { Confidence: >= 0.80 })
        {
            from = localDet.Iso;
            localDetectedIso = localDet.Iso;
            if (allowRouteRule && settings.ResolveLanguageRouteRule(localDet.Iso, isQuickTranslate: false) is { } ruledTarget)
            {
                targetChosenByRule = true;
                if (!string.Equals(to, ruledTarget, StringComparison.OrdinalIgnoreCase))
                {
                    to = ruledTarget;
                    SetLanguages("auto", to);
                    flipHint = Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(localDet.Iso), LanguageNames.Label(to));
                }
            }
            else if (string.Equals(localDet.Iso, to, StringComparison.OrdinalIgnoreCase))
            {
                if (mismatchedFrom is not null && !string.Equals(mismatchedFrom, localDet.Iso, StringComparison.OrdinalIgnoreCase))
                {
                    to = mismatchedFrom;
                    SetLanguages("auto", to);
                    flipHint = Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(localDet.Iso), LanguageNames.Label(to));
                }
                else
                {
                    SetDetectedLang(localDet.Iso);
                    LanguageHint = Loc.T("VM_Translate_AlreadyInLanguageHint", LanguageNames.Label(localDet.Iso));
                    LanguageHintIsWarn = false;
                    IsError = false;
                    Status = Loc.T("VM_Translate_AlreadyInLanguageStatus", LanguageNames.Label(localDet.Iso));
                    return;
                }
            }
        }
        else if (from != "auto" && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            LanguageHint = Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(from));
            LanguageHintIsWarn = false;
            IsError = false;
            Status = Loc.T("VM_Translate_SameLanguageHint", LanguageNames.Label(from));
            return;
        }

        settings.SourceLang = mismatchedFrom is not null || localDetectedIso is not null ? "auto" : from;
        if (!targetChosenByRule)
            settings.TargetLang = to;
        var hint = LanguageHintFor();
        LanguageHint = flipHint is not null
            ? (hint.Length > 0 ? $"{flipHint} {hint}" : flipHint)
            : hint;
        LanguageHintIsWarn = hint.Length > 0;

        CommitOutputEdit();
        History.Current = null;
        SetOutputSystem("");
        outputDirty = false;
        ResetResult();
        NotifyRevertState();
        if (localDetectedIso is not null)
            SetDetectedLang(localDetectedIso);
        IsStale = false;
        shownSource = text; // the run's source: edits away from it go stale, edits back clear it
        // the run's own partial text: the pane may have changed hands while streaming
        var streamed = "";
        try
        {
            IsBusy = true;
            Status = Loc.T("VM_Translate_Translating");
            var saveToHistory = !HasSecretWarning;
            var outcome = await coordinator.TranslateAsync(text, from, to, Chrome.Tier,
                soFar => { streamed = soFar; if (myRun == shown) SetOutputSystem(soFar); },
                iso => { if (myRun == shown) SetDetectedLang(iso); },
                (current, total) => { if (myRun == shown && total > 1) Status = Loc.T("VM_Translate_TranslatingChunk", current, total); },
                resolveTarget: detectedIso =>
                {
                    if (allowRouteRule && settings.ResolveLanguageRouteRule(detectedIso, isQuickTranslate: false) is { } ruledTarget)
                    {
                        targetChosenByRule = true;
                        if (!string.Equals(to, ruledTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            to = ruledTarget;
                            SetLanguages("auto", to);
                            LanguageHint = Loc.T("VM_Translate_RuleRouted", LanguageNames.Label(detectedIso), LanguageNames.Label(to));
                            LanguageHintIsWarn = false;
                        }
                        return to;
                    }
                    if (!string.Equals(detectedIso, to, StringComparison.OrdinalIgnoreCase))
                        return to;
                    if (mismatchedFrom is null || string.Equals(mismatchedFrom, detectedIso, StringComparison.OrdinalIgnoreCase))
                        throw new SameLanguageException(detectedIso);
                    to = mismatchedFrom;
                    SetLanguages("auto", to);
                    settings.TargetLang = to;
                    LanguageHint = Loc.T("VM_Translate_FlippedTarget", LanguageNames.Label(detectedIso), LanguageNames.Label(to));
                    LanguageHintIsWarn = false;
                    return to;
                },
                saveToHistory: saveToHistory);
            if (disposed || myRun != run) return; // a clear or profile swap superseded this run; its result belongs to nobody
            if (saveToHistory) History.Refresh(); // the finished entry lands in the list even if the user moved on
            if (myRun != shown) return; // the panes show another entry now - leave them alone
            History.Current = saveToHistory ? outcome.Entry : null;
            NotifyRevertState();
            // A fresh result is what the panes and the star now show, so a row picked before the run no longer keeps the focus.
            History.SelectedEntry = null;
            History.SetSelection([]);
            Status = outcome.Truncated
                ? Loc.T("VM_Translate_DoneTruncated", outcome.Elapsed.TotalSeconds)
                : Loc.T("VM_Translate_Done", outcome.Elapsed.TotalSeconds);
            Usage.SetUsage(outcome.Entry); // the entry is authoritative: it already includes detect usage
            // cosmetic and slower than the translation: it lands beside the finished text, never on the status line
            if (saveToHistory)
                _ = LoadTransliterationAsync(outcome.Entry, text, streamed, from, to, myRun);
        }
        catch (SameLanguageException ex)
        {
            if (disposed || myRun != run || myRun != shown) return;
            IsError = false;
            Status = Loc.T("VM_Translate_AlreadyInLanguageStatus", LanguageNames.Label(ex.Iso));
        }
        catch (OperationCanceledException)
        {
            if (disposed || myRun != run) return;
            var usage = new TokenUsage(TokenUsage.Estimate(text), TokenUsage.Estimate(streamed), Estimated: true);
            if (streamed.Trim().Length > 0 && !HasSecretWarning)
            {
                var entry = coordinator.Commit(text, streamed, from, to, usage);
                History.Refresh(); // the partial is in the list even if the user moved on
                if (myRun != shown) return;
                History.Current = entry;
                OnPropertyChanged(nameof(CanRevertOutput));
                RevertOutputCommand.NotifyCanExecuteChanged();
                // The kept partial is the new current entry, so the previous list selection no longer matches the panes.
                History.SelectedEntry = null;
                History.SetSelection([]);
                Usage.SetUsage(entry);
                Status = Loc.T("VM_Translate_CancelledPartial");
            }
            else
            {
                if (myRun != shown) return;
                Usage.SetUsage(usage); // no entry exists, so the footer keeps the bare estimate
                Status = Loc.T("VM_Translate_Cancelled");
            }
        }
        catch (Exception ex)
        {
            if (disposed || myRun != run) return; // a superseded run's failure belongs to nobody
            if (myRun != shown) return; // the panes show another entry; its failure is not theirs to show
            // a status line that names the fix; the raw provider detail stays on the tooltip
            ReportProviderError(ProviderErrorMessage(Loc.T("VM_Translate_WhatTranslation"), ex), ex);
            isTranslationError = true;
            OnPropertyChanged(nameof(CanRetry));
        }
        finally
        {
            if (myRun == run) IsBusy = false;
        }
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
    async Task LoadTransliterationAsync(HistoryEntry entry, string source, string output, string from, string to, int myRun)
    {
        if (!settings.WantsTransliteration(source)) return;
        try
        {
            TokenUsage? usage = null;
            var effectiveFrom = from == "auto" && detectedLang.Length > 0 ? detectedLang : from;
            var basicRoute = settings.Route(QualityTier.Basic);
            var (translitSource, translitTarget) = await coordinator.TransliterationAsync(source, output, effectiveFrom, to, u => usage = u);
            if (disposed) return;
            // the request was paid even when a newer run has superseded this one
            AddUsage(entry, usage ?? TokenUsage.EstimatedFor(source, output), basicRoute);
            if (myRun != shown) return; // the panes show another entry; its transliteration is not theirs to show
            var romanisedSource = settings.TransliterationOnSource ? translitSource : "";
            TranslitSource = romanisedSource;
            TranslitTarget = translitTarget;
            History.SaveTransliteration(entry, romanisedSource, translitTarget);
        }
        catch
        {
            // the translation itself succeeded; never turn this into an error
        }
    }

    /// <summary>Stops the streaming run; whatever already arrived stays on screen.</summary>
    [RelayCommand]
    void Stop() => Cancel();

    /// <summary>Closing a panel dismisses it for good: hidden, and dropped from the entry so a
    /// restore does not bring it back.</summary>
    [RelayCommand]
    void CloseAlternatives()
    {
        alternativesGen++;
        var wasBusy = alternativesBusy;
        alternativesBusy = false;
        UpdateExtraBusy();
        AlternativesVisible = false;
        AlternativesFailed = false;
        Alternatives = [];
        AlternativesDescription = "";
        History.SaveAlternatives(History.Current, "", []);
        if (wasBusy) Status = Loc.T("VM_Translate_AlternativesCancelled");
    }

    [RelayCommand]
    void CloseInsights()
    {
        insightsGen++;
        var wasBusy = insightsBusy;
        insightsBusy = false;
        UpdateExtraBusy();
        InsightsVisible = false;
        Insights = [];
        InsightsFailed = false;
        InsightsDescription = "";
        History.SaveInsights(History.Current, []);
        if (wasBusy) Status = Loc.T("VM_Translate_InsightsCancelled");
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
        Cancel();
        shown = ++run; // a chunk or a romanisation still in flight belongs to the cleared text
        IsBusy = false;
        allowedSecretText = null;
        currentSecretDetection = null;
        manualTargetForText = null;
        History.Current = null;
        InputText = "";
        SetOutputSystem("");
        outputDirty = false;
        ResetResult();
        NotifyRevertState();
        shownSource = "";
        IsStale = false;
    }

    [RelayCommand]
    void ClearAll()
    {
        ClearInput();
        Status = "";
        Usage.Reset();
    }

    public void Cancel(bool speak = true)
    {
        if (Dictation.IsRecording) Dictation.DiscardRecording();
        Dictation.Cancel();
        if (speak) Speak.Cancel();
        coordinator.Cancel();
    }

    /// <summary>Completes when no request is in flight - awaited after Cancel so a profile swap never disposes a running graph.</summary>
    public Task WhenIdleAsync() => coordinator.UntilIdleAsync();
}
