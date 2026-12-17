using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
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
        if (!NeedTranslation("alternatives", out var source, out var output, out var from, out var to)) return;
        // the entry whose translation these describe: billed and stored on it even if the panes move on
        var entry = History.Current;
        var myGen = ++alternativesGen;
        AlternativesVisible = true;
        AlternativesFailed = false;
        Alternatives = [];
        AlternativesDescription = $"Asking for {settings.Options.AlternativesCount} alternatives…";
        var effectiveFrom = EffectiveFrom(from);
        await RunExtraAsync(entry, b => alternativesBusy = b, () => myGen == alternativesGen, async () =>
        {
            var (description, items) = await BilledAsync(entry, source, output, u => coordinator.AlternativesAsync(source, output, effectiveFrom, to, u));
            if (disposed) return;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (settings.SaveExtras && (!sameEntry || myGen == alternativesGen))
                History.SaveAlternatives(entry, description, items);
            if (!sameEntry || myGen != alternativesGen) return; // the panes show another entry or the card was closed
            AlternativesDescription = description;
            Alternatives = items;
            AlternativesVisible = items.Count > 0;
            Status = items.Count == 0 ? "No alternatives returned" : $"{items.Count} alternatives";
        },
        () =>
        {
            AlternativesDescription = "";
            AlternativesVisible = false;
            Status = "Alternatives cancelled";
        },
        ex =>
        {
            AlternativesFailed = true;
            AlternativesDescription = ProviderErrorMessage("Alternatives", ex);
            ReportProviderError("Alternatives failed", ex);
        });
    }

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task InsightsAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (!NeedTranslation("word insights", out var source, out var output, out var from, out var to)) return;
        // same as alternatives: the entry captured at the start owns the bill, not whatever is current later
        var entry = History.Current;
        var myGen = ++insightsGen;
        InsightsVisible = true;
        InsightsFailed = false;
        Insights = [];
        InsightsDescription = "Asking for word insights…";
        Status = "Reading the nuance…";
        var effectiveFrom = EffectiveFrom(from);
        await RunExtraAsync(entry, b => insightsBusy = b, () => myGen == insightsGen, async () =>
        {
            var insights = await BilledAsync(entry, source, output, u => coordinator.InsightsAsync(source, output, effectiveFrom, to, u));
            if (disposed) return;
            var sameEntry = ReferenceEquals(entry, History.Current);
            if (settings.SaveExtras && (!sameEntry || myGen == insightsGen))
                History.SaveInsights(entry, insights);
            if (!sameEntry || myGen != insightsGen) return; // the panes show another entry or the card was closed
            InsightsDescription = "";
            Insights = insights;
            InsightsVisible = insights.Count > 0;
            Status = insights.Count == 0 ? "No insights returned" : $"{insights.Count} words with variants";
        },
        () =>
        {
            InsightsDescription = "";
            InsightsVisible = false;
            Status = "Word insights cancelled";
        },
        ex =>
        {
            InsightsFailed = true;
            InsightsDescription = ProviderErrorMessage("Word insights", ex);
            ReportProviderError("Word insights failed", ex);
        });
    }

    [RelayCommand(CanExecute = nameof(ExtrasEnabled))]
    public async Task BackTranslateAsync()
    {
        if (IsBusy || IsExtraBusy) return;
        if (!NeedTranslation("back-translation", out var source, out var output, out var from, out var to)) return;
        var effectiveFrom = EffectiveFrom(from);
        var entry = History.Current;
        var myGen = ++backTranslationGen;
        BackTranslationVisible = true;
        BackTranslationFailed = false;
        BackTranslationText = "";
        BackTranslationDescription = "Back-translating…";
        Status = "Back-translating…";
        await RunExtraAsync(entry, b => backTranslationBusy = b, () => myGen == backTranslationGen, async () =>
        {
            var result = await BilledAsync(entry, source, output,
                u => coordinator.BackTranslateAsync(source, output, effectiveFrom, to, u));
            if (disposed || myGen != backTranslationGen) return;
            if (!ReferenceEquals(entry, History.Current)) return;
            var trimmed = result.Trim();
            BackTranslationDescription = "";
            BackTranslationText = trimmed;
            BackTranslationVisible = trimmed.Length > 0;
            Status = trimmed.Length > 0 ? "Back-translation ready" : "No back-translation returned";
        },
        () =>
        {
            BackTranslationDescription = "";
            BackTranslationVisible = false;
            Status = "Back-translation cancelled";
        },
        ex =>
        {
            BackTranslationFailed = true;
            BackTranslationDescription = ProviderErrorMessage("Back-translation", ex);
            ReportProviderError("Back-translation failed", ex);
        });
    }

    public async Task RunExtrasAsync()
    {
        await AlternativesAsync();
        await InsightsAsync();
    }

    /// <summary>Runs one extras request and bills it: the provider charges even when zero items come
    /// back, so a run that reports no usage is charged the estimate.</summary>
    async Task<T> BilledAsync<T>(HistoryEntry? entry, string source, string output, Func<Action<TokenUsage>, Task<T>> call)
    {
        TokenUsage? usage = null;
        var result = await call(u => usage = u);
        if (!disposed) AddUsage(entry, usage ?? TokenUsage.EstimatedFor(source, output));
        return result;
    }

    /// <summary>Replaces the current translation with the chosen whole-text alternative in one click.</summary>
    public bool ApplyAlternative(string text)
    {
        if (IsBusy || string.IsNullOrEmpty(text)) return false;
        ApplyOutputChange(History.Current, text);
        Status = "Applied alternative";
        return true;
    }

    /// <summary>Substitutes a word-insight variant locally when a selection or matching phrase exists.
    /// Does not append to the end of the text when no match is found.</summary>
    public int ApplyInsightVariant(WordInsight? insight, string text, int selectionStart, int selectionEnd)
    {
        if (IsBusy || string.IsNullOrEmpty(text)) return -1;
        if (!InsightMatcher.TryApplyVariant(OutputText ?? "", insight, text, selectionStart, selectionEnd, out var result))
        {
            Status = "Select the phrase to replace, then click Apply";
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
        if (IsBusy || IsExtraBusy || string.IsNullOrEmpty(text) || OutputText.Trim().Length == 0) return false;
        if (!settings.HasProvider) return ApplyInsightVariant(insight, text, 0, 0) >= 0;

        var source = InputText?.Trim() ?? "";
        var existing = OutputText;
        if (CheckExtrasSecretBlocked("Apply variant", source, existing)) return false;

        var entry = History.Current;
        var myGen = ++applyInsightGen;
        var from = EffectiveFrom(ResolveSource("auto"));
        var to = ResolveTarget(settings.TargetLang);
        var applied = false;
        Status = "Applying variant…";
        await RunExtraAsync(entry, b => applyInsightBusy = b, () => myGen == applyInsightGen, async () =>
        {
            var updated = await BilledAsync(entry, source, existing,
                u => coordinator.ApplyInsightAsync(source, existing, insight?.Word ?? "", insight?.Current ?? "", text, from, to, u));
            if (disposed || myGen != applyInsightGen) return;
            if (!ReferenceEquals(entry, History.Current)) return;
            if (string.IsNullOrWhiteSpace(updated))
            {
                applied = ApplyInsightVariant(insight, text, 0, 0) >= 0;
                return;
            }

            ApplyOutputChange(entry, updated.Trim());
            Status = "Applied variant";
            applied = true;
        },
        () => Status = "Variant apply cancelled",
        ex => ReportProviderError(ProviderErrorMessage("Apply variant", ex), ex));
        return applied;
    }

    string EffectiveFrom(string from) =>
        from == "auto" && detectedLang.Length > 0 ? detectedLang : from;

    bool CheckExtrasSecretBlocked(string what, string source, string output)
    {
        var routeUrl = settings.Route(settings.Tier).BaseUrl;
        if (!settings.ShouldProtectSecrets(isQuickTranslate: false, routeUrl))
            return false;

        RefreshSecretDetection();
        if (IsSecretBlocked)
        {
            Status = $"Extras paused ({what}) - possible {currentSecretDetection?.FormatSummary() ?? "secret"} detected.";
            IsError = false;
            return true;
        }

        if (!string.Equals(allowedSecretText, source.Trim(), StringComparison.Ordinal))
        {
            var outputDetection = SecretGuard.Detect(output, settings.BuildSecretGuardOptions());
            if (outputDetection is not null)
            {
                Status = $"Extras paused ({what}) - possible {outputDetection.FormatSummary()} detected in translation.";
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
            Status = $"{staleReason} - Ctrl+Enter to retranslate first";
            return false;
        }
        if (source.Length == 0 || output.Length == 0)
        {
            Status = "Translate first, then ask for " + what;
            return false;
        }
        if (CheckExtrasSecretBlocked(what, source, output))
            return false;
        return true;
    }
}
