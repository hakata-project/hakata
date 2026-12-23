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

/// <summary>Alternative translations: requesting them, choosing one, and the word insights each wording keeps.</summary>
public partial class TranslateViewModel
{
    /// <summary>What the card lists: the original translation, then the alternatives.</summary>
    [ObservableProperty] private List<Alternative> alternativeRows = [];

    /// <summary>What the model said about the style of the source. The card shows it when it has no other message.</summary>
    string alternativesStyle = "";

    List<InsightVersion> insightVersions = [];

    /// <summary>The first translation for when it is not in the history: the text holds a secret or the entry was deleted.</summary>
    string unsavedOriginal = "";

    public bool CanAskMoreAlternatives => Alternatives.Count > 0 && !AlternativesFailed;

    public string AlternativesTip => Alternatives.Count > 0
        ? Loc.T("Workspace_AlternativesTipReady", Alternatives.Count)
        : MoreAlternativesTip;

    public string MoreAlternativesTip => Loc.T("Workspace_AlternativesTip", settings.Options.AlternativesCount);

    /// <summary>The first translation of the text shown, before any edit.</summary>
    public string OriginalTranslation => OriginalOutputText.Length > 0 ? OriginalOutputText : History.Current?.Output ?? unsavedOriginal;

    partial void OnAlternativesChanged(List<Alternative> value)
    {
        var original = OriginalTranslation;
        OnPropertyChanged(nameof(OriginalTranslation));
        AlternativeRows = value.Count > 0 && original.Length > 0
            ? [new Alternative { Text = original, IsOriginal = true }, .. value]
            : value;
        SyncShownAlternative();
        OnPropertyChanged(nameof(CanAskMoreAlternatives));
        OnPropertyChanged(nameof(AlternativesTip));
    }

    partial void OnAlternativesFailedChanged(bool value) => OnPropertyChanged(nameof(CanAskMoreAlternatives));

    void SyncShownAlternative()
    {
        foreach (var row in AlternativeRows)
            row.IsActive = string.Equals(row.Text.Trim(), OutputText.Trim(), StringComparison.Ordinal);
    }

    /// <summary>Shows or hides the card. A request is sent only when there are no alternatives yet.</summary>
    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task AlternativesAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (Alternatives.Count == 0) await RequestAlternativesAsync();
        else if (AlternativesVisible) CloseAlternatives();
        else AlternativesVisible = true;
    }

    /// <summary>Adds new alternatives to the ones shown. Also repeats a failed request.</summary>
    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task MoreAlternativesAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        await RequestAlternativesAsync();
    }

    async Task RequestAlternativesAsync()
    {
        if (!NeedTranslation(Loc.T("VM_Translate_ExtrasWhatAlternatives"), ActiveRoute, out var source, out var output, out var from, out var to)) return;
        // the entry whose translation these describe: billed and stored on it even if the panes move on
        var entry = History.Current;
        if (unsavedOriginal.Length == 0) // kept also for an entry in the history: it may get deleted
            unsavedOriginal = AlternativeRows.Find(row => row.IsOriginal)?.Text ?? (OriginalTranslation.Length > 0 ? OriginalTranslation : output);
        var request = new ExtraRequest(entry, ++alternativesGen);
        activeAlternativesRequest = request;
        var known = Alternatives;
        var knownStyle = alternativesStyle;
        AlternativesVisible = true;
        AlternativesFailed = false;
        AlternativesDescription = Loc.T("VM_Translate_AskingAlternatives", settings.Options.AlternativesCount);
        var effectiveFrom = EffectiveFrom(from);
        var liveRoute = ActiveRoute;
        var routeOverride = HasSessionModelOverride ? liveRoute : null;
        var knownTexts = AlternativeRows.Select(row => row.Text.Trim()).Append(output).ToHashSet(StringComparer.Ordinal);
        var options = new AlternativeRequestOptions(
            Prompts.ResolveInsightExplanationLanguage(settings.InsightsExplanationLanguage, effectiveFrom, to, Loc.Instance.CurrentCode),
            [.. knownTexts.Where(text => text != output)]);
        await RunExtraAsync(request, b => alternativesBusy = b, () => request.Gen == alternativesGen, async () =>
        {
            var (description, items) = await BilledAsync(entry, source, output, liveRoute,
                u => coordinator.AlternativesAsync(source, output, effectiveFrom, to, u, routeOverride, options));
            if (disposed) return;
            var added = items.Where(item => knownTexts.Add(item.Text.Trim())).ToList();
            List<Alternative> all = [.. known, .. added];
            var style = known.Count == 0 ? description : knownStyle;
            if (added.Count > 0 && settings.SaveExtras && !request.Dismissed)
                History.SaveAlternatives(entry, style, all);
            if (request.Gen != alternativesGen) return; // the panes show another entry or the card was closed
            alternativesStyle = style;
            AlternativesDescription = style;
            if (added.Count > 0) Alternatives = all;
            AlternativesVisible = all.Count > 0;
            Status = added.Count == 0
                ? Loc.T("VM_Translate_NoAlternatives")
                : Loc.T("VM_Translate_AlternativesCount", all.Count);
        },
        () =>
        {
            AlternativesDescription = alternativesStyle;
            AlternativesVisible = known.Count > 0;
            Status = Loc.T("VM_Translate_AlternativesCancelled");
        },
        ex =>
        {
            AlternativesFailed = true;
            AlternativesDescription = ProviderErrorMessage(Loc.T("VM_Translate_WhatAlternativesCap"), ex, liveRoute);
            ReportProviderError(Loc.T("VM_Translate_AlternativesFailed"), ex);
        });
    }

    /// <summary>Hides the alternatives card but keeps its alternatives; cancels an in-flight request.</summary>
    [RelayCommand]
    void CloseAlternatives()
    {
        var wasBusy = alternativesBusy;
        if (wasBusy && activeAlternativesRequest is { } request) request.Dismissed = true;
        alternativesGen++;
        if (wasBusy) coordinator.CancelAlternatives();
        alternativesBusy = false;
        UpdateExtraBusy();
        AlternativesVisible = false;
        AlternativesFailed = false;
        AlternativesDescription = alternativesStyle;
        if (wasBusy) Status = Loc.T("VM_Translate_AlternativesCancelled");
    }

    void ShowAlternatives(string style, List<Alternative> items)
    {
        alternativesStyle = style;
        AlternativesDescription = style;
        AlternativesFailed = false;
        Alternatives = items;
        AlternativesVisible = items.Count > 0;
    }

    /// <summary>Puts the chosen row of the card into the translation.</summary>
    public void ApplyAlternativeRow(Alternative row)
    {
        if (!CanApplyAlternative || row.IsActive) return;
        if (row.IsOriginal && CanRevertOutput) RevertOutput();
        else ApplyAlternative(row.Text);
    }

    /// <summary>Replaces the current translation with the chosen whole-text alternative. Ctrl+Z brings the previous one back.</summary>
    public bool ApplyAlternative(string text)
    {
        if (!CanApplyAlternative || string.IsNullOrEmpty(text) || text == OutputText) return false;
        CancelInsightRequests();
        var before = OutputText;
        var isSameWording = FindInsightVersion(text) is { IsShown: true };
        SwitchInsightVersion(before, text);
        ApplyOutputChange(History.Current, text, isUndoable: true);
        FollowManualInsightEdits(isSameWording ? before : "", text); // the words of another wording tell nothing about this one
        SaveShownInsights(History.Current);
        NotifyInsightIndicatorsChanged();
        Status = Loc.T("VM_Translate_AppliedAlternative");
        return true;
    }

    /// <summary>Must run before the translation changes from one wording to another: puts the insights of the old one away
    /// and shows those the new one had.</summary>
    void SwitchInsightVersion(string before, string after)
    {
        InsightTracker.OnReplacing(LoadedInsights(), before); // for undo
        var next = FindInsightVersion(after);
        if (next is { IsShown: true }) return;

        var shown = insightVersions.Find(v => v.IsShown);
        if (shown is null)
        {
            shown = new InsightVersion();
            RememberText(shown, OriginalTranslation);
            insightVersions.Add(shown);
        }
        if (next is null)
        {
            next = new InsightVersion();
            insightVersions.Add(next);
        }
        RememberText(shown, before);
        RememberText(next, after);

        shown.IsShown = false;
        shown.Insights = Insights;
        shown.HasFullScan = hasFullInsightsScan;
        next.IsShown = true;
        Insights = next.Insights;
        hasFullInsightsScan = next.HasFullScan;
        next.Insights = [];

        InsightsVisible = false;
        InsightsFailed = false;
        InsightsDescription = "";
        PopoverInsight = null;
        SyncInsightsGlossaryState();
    }

    /// <summary>Undo and redo of an applied alternative bring back the insights of that wording.</summary>
    void FollowInsightVersion(string before, string after)
    {
        if (FindInsightVersion(after) is not { IsShown: false }) return;
        CancelInsightRequests();
        SwitchInsightVersion(before, after);
        NotifyInsightIndicatorsChanged();
    }

    InsightVersion? FindInsightVersion(string text)
    {
        var matches = insightVersions.FindAll(v => v.Texts.Contains(text));
        return matches.Find(v => v.IsShown) ?? matches.FirstOrDefault();
    }

    static void RememberText(InsightVersion version, string text)
    {
        if (text.Length > 0 && !version.Texts.Contains(text)) version.Texts.Add(text);
    }

    /// <summary>The insights of the wording on screen. After an undo the entry still holds those of the other wording.</summary>
    List<WordInsight> ShownInsights() =>
        Insights.Count > 0 || insightVersions.Count > 0 ? Insights : History.Current?.Insights ?? [];

    /// <summary>With saving off, insights that are already in the history still have to follow the translation.</summary>
    bool KeepsInsights(HistoryEntry entry) =>
        settings.SaveExtras || entry.InsightsJson.Length > 0 || entry.InsightVersionsJson.Length > 0;

    void SaveInsightsWithVersions(HistoryEntry? entry, List<WordInsight> insights) =>
        History.SaveInsightVersions(entry, insights, insightVersions);

    void SaveShownInsights(HistoryEntry? entry)
    {
        if (entry is not null && KeepsInsights(entry) && (Insights.Count > 0 || insightVersions.Count > 0))
            SaveInsightsWithVersions(entry, Insights);
    }

    /// <summary>Stops requests about the words of a translation that is about to be replaced.</summary>
    void CancelInsightRequests()
    {
        var wasInsights = insightsBusy || autoInsightsBusy;
        var wasApplying = applyInsightBusy;
        if (insightsBusy) Status = Loc.T("VM_Translate_InsightsCancelled");
        else if (wasApplying) Status = Loc.T("VM_Translate_VariantApplyCancelled");
        if (wasInsights && activeInsightsRequest is { } request) request.Dismissed = true;
        insightsGen++;
        applyInsightGen++;
        if (wasInsights) coordinator.CancelInsights();
        if (wasApplying) coordinator.CancelApplyInsight();
        insightsBusy = false;
        autoInsightsBusy = false;
        applyInsightBusy = false;
        ClearActiveApplyingAlt();
        PopoverBusy = false;
        PopoverStatus = "";
        PopoverFailed = false;
        if (wasInsights)
        {
            InsightsDescription = "";
            InsightsFailed = false;
            if (Insights.Count == 0) InsightsVisible = false;
        }
        UpdateExtraBusy();
    }
}
