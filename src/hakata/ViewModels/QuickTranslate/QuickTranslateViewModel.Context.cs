using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Material.Icons;

namespace Hakata.ViewModels;

/// <summary>The text the translated phrase belongs to, split out of <see cref="QuickTranslateViewModel"/>.
/// It lives as long as the popup and goes to the model with every translation.</summary>
public sealed partial class QuickTranslateViewModel
{
    /// <summary>A local model may have a window of only 4096 tokens for the context, the prompt and the answer together,
    /// and 1000 Japanese characters can take up to 900 of them.</summary>
    internal const int MaxContextChars = 3000;

    [ObservableProperty] private string contextText = "";
    [ObservableProperty] private bool isContextVisible;
    [ObservableProperty] private string contextNotice = "";
    [ObservableProperty] private string contextTranslation = "";
    [ObservableProperty] private bool isContextTranslationExpanded = true;
    [ObservableProperty] private bool isContextTranslating;
    [ObservableProperty] private string contextTranslationError = "";
    [ObservableProperty] private bool isContextCollapsed;

    /// <param name="Text">Empty when there was no context.</param>
    /// <param name="Source">The text that was moved from the source box into the context.</param>
    sealed record ContextSnapshot(
        string Text,
        string Iso,
        bool IsoConfident,
        string Translation,
        string? TranslationTarget,
        bool TranslationExpanded,
        string Source,
        string? PrevOutputContext = null,
        string? PrevLastTranslatedContext = null,
        string? AppendedOutputContext = null,
        string? AppendedSource = null);

    string contextIso = "";
    bool contextIsoConfident;
    bool settingContext;
    string lastTranslatedContext = "";
    string? pickedTargetIso;
    string? replaceableSource; // captured from another window, or its translation is already pasted or copied
    bool isSentReplyShown; // pasted or copied and not changed since
    bool autoPinnedForContext;
    int contextTranslateGen;
    string? contextTranslationTarget; // the language picked when the context was translated; null for an incomplete translation
    string? clearedContextSource; // the source text at the moment the context was cleared, until another text is translated
    string predictedTargetIso = "";
    bool predictedTargetIsReply;
    ContextSnapshot? previousContext;

    internal bool HasContext => !string.IsNullOrWhiteSpace(ContextText);
    public bool CanCollapseContext => HasContext;
    public bool ShowContextEditor => !IsContextCollapsed;
    public MaterialIconKind CollapseContextIcon => IsContextCollapsed ? MaterialIconKind.ChevronDown : MaterialIconKind.ChevronUp;
    public string CollapseContextTip => IsContextCollapsed
        ? Loc.T("Quick_ExpandContextRowTip")
        : Loc.T("Quick_CollapseContextRowTip");
    public string ContextCollapsedSummary => HasContext && IsContextCollapsed
        ? BuildContextCollapsedSummary(ContextText)
        : "";
    public bool ShowContextCollapsedSummary => HasContext && IsContextCollapsed;
    public bool ShowAddToContextButton => HasNonBlankSource || !IsContextVisible;
    public bool CanReplaceContext => HasContext && HasNonBlankSource;
    public bool CanAppendOutputToContext => HasContext && HasOutput && !IsBusy && !IsOutputStale && !IsReplyNotTranslated && !ContextEndsWith(OutputText);
    public bool CanUndoContext => previousContext is not null;
    public bool ShowContextMenuButton => HasContext || CanUndoContext;
    public bool ShowUndoContextInStatus => clearedContextSource is not null && CanUndoContext && !IsContextVisible && !HasStatusSettingsTab;
    public bool HasContextTranslation => !string.IsNullOrWhiteSpace(ContextTranslation);
    public bool ShowContextTranslationArea => !IsContextCollapsed && (ShowContextTranslationBody || IsContextTranslating);
    public bool ShowContextTranslationBody => HasContextTranslation && IsContextTranslationExpanded;
    /// <summary>One button at a time: it translates the context until there is a complete translation, then shows and hides that.</summary>
    public bool ShowTranslateContextButton => HasContext && !IsContextTranslating && !IsContextTranslationComplete;
    public bool ShowToggleContextTranslationButton => !IsContextTranslating && IsContextTranslationComplete && !IsContextCollapsed;
    public bool CanTranslateContextAgain => !IsContextTranslating && IsContextTranslationComplete && IsContextTranslationInAnotherLanguage;
    bool IsContextTranslationComplete => HasContextTranslation && contextTranslationTarget is not null;

    bool IsContextTranslationInAnotherLanguage
    {
        get
        {
            var target = EffectiveContextTranslationTargetIso();
            // The user picks the language of the context to write an answer, not to read the context in it.
            return !Languages.SameLanguageFamily(target, contextTranslationTarget) &&
                   !Languages.SameLanguageFamily(target, EffectiveContextIso);
        }
    }

    string EffectiveContextTranslationTargetIso()
    {
        var baseTarget = EffectivePreviewBaseTargetIso();
        if (!userPickedTargetManually && EffectiveContextIso is { Length: > 0 } ctxIso &&
            settings.ResolveLanguageRouteRule(ctxIso) is { Length: > 0 } ruledTarget &&
            FindByIso(TargetLanguages, ruledTarget) is not null)
        {
            return ruledTarget;
        }
        return baseTarget;
    }

    public MaterialIconKind TranslateContextIcon => HasContextTranslation ? MaterialIconKind.Refresh : MaterialIconKind.Translate;
    public bool ShowContextTranslatingPlaceholder => IsContextTranslating && !HasContextTranslation;
    public MaterialIconKind ToggleContextTranslationIcon => IsContextTranslationExpanded ? MaterialIconKind.ChevronUp : MaterialIconKind.ChevronDown;
    public string ToggleContextTranslationTip => IsContextTranslationExpanded
        ? Loc.T("Quick_HideContextTranslationTip")
        : Loc.T("Quick_ShowContextTranslationTip");
    public bool HasContextTranslationError => !string.IsNullOrEmpty(ContextTranslationError);

    /// <summary>Language of the context, falling back to an unsure guess when nothing was locked yet
    /// (e.g. short Han-only Chinese typed in the context box).</summary>
    string EffectiveContextIso => contextIso.Length > 0
        ? contextIso
        : (HasContext ? LocalLanguageDetector.Detect(ContextText)?.Iso ?? "" : "");

    public string ContextLanguageLabel => HasContext && EffectiveContextIso is { Length: > 0 } iso
        ? LanguageNames.Label(iso)
        : "";
    public bool HasContextLanguage => ContextLanguageLabel.Length > 0;

    public string TargetPreviewText => string.IsNullOrEmpty(predictedTargetIso)
        ? ""
        : predictedTargetIsReply
            ? Loc.T("Quick_TargetPreviewReply", LanguageNames.Label(predictedTargetIso))
            : Loc.T("Quick_TargetPreviewTo", LanguageNames.Label(predictedTargetIso));
    public bool HasTargetPreview => TargetPreviewText.Length > 0;

    void NotifyContextLanguageChanged()
    {
        OnPropertyChanged(nameof(ContextLanguageLabel));
        OnPropertyChanged(nameof(HasContextLanguage));
        OnPropertyChanged(nameof(SourcePlaceholder));
        OnPropertyChanged(nameof(CanTranslateContextAgain));
        RefreshTargetPreview();
    }

    string EffectivePreviewBaseTargetIso()
    {
        if (pickedTargetIso is { } picked && !Languages.SameLanguageFamily(picked, SourceSelected?.Iso))
            return picked;
        if (!userPickedTargetManually && ruleBaseTargetIso is { } ruledBase &&
            !Languages.SameLanguageFamily(ruledBase, SourceSelected?.Iso))
            return ruledBase;
        return TargetSelected?.Iso ?? QuickTranslatePresets.ResolveDefaultTargetIso(settings);
    }

    void RefreshTargetPreview()
    {
        var nextIso = "";
        var nextIsReply = false;
        var trimmed = (SourceText ?? "").Trim();
        if (HasContext && trimmed.Length > 0 && !IsBusy && !IsSecretBlocked && (IsReplyNotTranslated || !HasOutput))
        {
            var baseTargetIso = EffectivePreviewBaseTargetIso();
            var preflight = TranslationRouteResolver.ResolvePreflight(
                settings,
                trimmed,
                SourceSelected?.Iso ?? "auto",
                baseTargetIso,
                isQuickTranslate: true,
                allowRouteRule: !userPickedTargetManually,
                skipMismatch: skipMismatchOnce,
                rejectExplicitSameLanguageFirst: true,
                minLocalConfidence: MinLocalConfidence,
                canSelectTarget: iso => FindByIso(TargetLanguages, iso) is not null,
                resolveFallbackTarget: ResolveFallbackTarget,
                ownLanguages: OwnLanguages);

            if (!preflight.IsBlockedSameLanguage)
            {
                var currentTargetIso = TargetSelected?.Iso ?? "";
                var isReplyToContext = preflight.ChangeKind == RouteTargetChangeKind.FallbackSmartTarget &&
                                       EffectiveContextIso.Length > 0 &&
                                       Languages.SameLanguageFamily(preflight.To, EffectiveContextIso);
                var differsFromHeader = !string.Equals(preflight.To, currentTargetIso, StringComparison.OrdinalIgnoreCase);
                if (differsFromHeader || (isReplyToContext && RuleBadgeText.Length == 0))
                {
                    nextIso = preflight.To;
                    nextIsReply = isReplyToContext;
                }
            }
        }

        if (nextIso == predictedTargetIso && nextIsReply == predictedTargetIsReply)
            return;
        predictedTargetIso = nextIso;
        predictedTargetIsReply = nextIsReply;
        OnPropertyChanged(nameof(TargetPreviewText));
        OnPropertyChanged(nameof(HasTargetPreview));
        OnPropertyChanged(nameof(HasRuleBadge));
        OnPropertyChanged(nameof(HasDetectedOrRuleBadge));
    }

    partial void OnContextTranslationChanged(string value) => Notify(
        nameof(HasContextTranslation),
        nameof(ShowContextTranslationBody),
        nameof(ShowContextTranslationArea),
        nameof(ShowTranslateContextButton),
        nameof(TranslateContextIcon),
        nameof(ShowToggleContextTranslationButton),
        nameof(CanTranslateContextAgain),
        nameof(ShowContextTranslatingPlaceholder));

    partial void OnIsContextTranslationExpandedChanged(bool value) => Notify(
        nameof(ShowContextTranslationBody),
        nameof(ShowContextTranslationArea),
        nameof(ToggleContextTranslationIcon),
        nameof(ToggleContextTranslationTip));

    partial void OnIsContextTranslatingChanged(bool value) => Notify(
        nameof(ShowContextTranslationArea),
        nameof(ShowTranslateContextButton),
        nameof(ShowToggleContextTranslationButton),
        nameof(CanTranslateContextAgain),
        nameof(ShowContextTranslatingPlaceholder));

    partial void OnContextTranslationErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasContextTranslationError));

    partial void OnIsContextCollapsedChanged(bool value) => Notify(
        nameof(ShowContextEditor),
        nameof(ShowContextTranslationArea),
        nameof(ShowToggleContextTranslationButton),
        nameof(CollapseContextIcon),
        nameof(CollapseContextTip),
        nameof(ContextCollapsedSummary),
        nameof(ShowContextCollapsedSummary));

    partial void OnIsContextVisibleChanged(bool value) =>
        Notify(nameof(ShowAddToContextButton), nameof(ShowUndoContextInStatus));

    void SetPreviousContext(ContextSnapshot? snapshot)
    {
        previousContext = snapshot;
        Notify(nameof(CanUndoContext), nameof(ShowContextMenuButton), nameof(ShowUndoContextInStatus));
    }

    ContextSnapshot CaptureContextSnapshot(string movedSource = "") =>
        new(HasContext ? ContextText : "", contextIso, contextIsoConfident, ContextTranslation, contextTranslationTarget,
            IsContextTranslationExpanded, movedSource);

    bool ContextEndsWith(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return true;
        var ctx = ContextText.TrimEnd();
        return string.Equals(ctx, trimmed, StringComparison.Ordinal) ||
               ctx.EndsWith("\n" + trimmed, StringComparison.Ordinal);
    }

    static string BuildContextCollapsedSummary(string text)
    {
        const int maxLen = 140;
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, maxLen + 1));
        var prevSpace = true;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    if (sb.Length >= maxLen) break;
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (sb.Length >= maxLen) break;
            sb.Append(ch);
            prevSpace = false;
        }
        return sb.ToString().TrimEnd();
    }

    void ClearContextTranslationState()
    {
        contextTranslateGen++;
        coordinator.CancelContextTranslation();
        IsContextTranslating = false;
        contextTranslationTarget = null;
        ContextTranslation = "";
        ContextTranslationError = "";
        IsContextTranslationExpanded = true;
    }

    public string SourcePlaceholder
    {
        get
        {
            if (!HasContext) return FormatShortcut(Loc.T("Quick_SourcePlaceholder"));
            var iso = EffectiveContextIso;
            var answerIso = EffectivePreviewBaseTargetIso();
            var ruledTarget = !userPickedTargetManually ? settings.ResolveLanguageRouteRule(answerIso) : null;
            var ruledElsewhere = ruledTarget is { Length: > 0 } && !Languages.SameLanguageFamily(ruledTarget, iso);
            var answerGoesToContextLanguage = iso.Length > 0 && !userPickedTargetManually &&
                !Languages.SameLanguageFamily(iso, answerIso) &&
                !ruledElsewhere;
            return answerGoesToContextLanguage
                ? Loc.T("Quick_SourceAnswerPlaceholder", LanguageNames.Label(iso))
                : Loc.T("Quick_SourcePhrasePlaceholder");
        }
    }

    // Set when a translation starts and kept when it is stopped or fails halfway.
    string? outputSource;
    string outputContext = "";

    /// <summary>The text whose translation is running or shown, even an incomplete one; null when there is none.</summary>
    string? SentSource => IsBusy || HasOutput ? outputSource : lastTranslatedSource;

    /// <summary>The shown translation belongs to the text or the context before a change.</summary>
    bool IsOutputOfAnotherText => SentSource is { } sent &&
        ((SourceText ?? "").Trim() != sent || ContextText != outputContext);

    /// <summary>With a context nothing typed is sent by itself: the user translates it with Ctrl+Enter.
    /// Until then the old translation must not be pasted or copied.</summary>
    bool IsReplyNotTranslated => HasContext && IsOutputOfAnotherText;

    /// <summary>Says what the typed text waits for.</summary>
    void UpdateReplyPrompt(bool fromEdit = false)
    {
        var needsTranslation = IsReplyNotTranslated || (HasContext && SentSource is null);
        if (needsTranslation && !string.IsNullOrWhiteSpace(SourceText) && !IsBusy && !IsInserting && !IsSecretBlocked && !IsError)
        {
            if (!fromEdit && (Status == Loc.T("VM_Translate_Cancelled") || HasExplicitSkipStatus))
                return;
            SetStatusPrompt(StatusPromptKind.TranslateReply);
        }
        else if (activeStatusPrompt == StatusPromptKind.TranslateReply && lastTranslatedSource is not null) // a stopped translation is still incomplete
            Status = "";
    }

    bool IsTranslated(string source) =>
        string.Equals(source, lastTranslatedSource, StringComparison.Ordinal) &&
        string.Equals(ContextText, lastTranslatedContext, StringComparison.Ordinal);

    partial void OnContextTextChanged(string? oldValue, string newValue)
    {
        ClearContextTranslationState();
        if (!settingContext)
        {
            var oldTrimmed = (oldValue ?? "").Trim();
            var newTrimmed = (newValue ?? "").Trim();
            if (newTrimmed.Length == 0)
            {
                contextIso = "";
                contextIsoConfident = false;
            }
            else if (IsReplacedContext(oldTrimmed, newTrimmed))
            {
                // Pasting a whole new context (e.g. Ctrl+A, Ctrl+V) drops the previous language;
                // only confident detections lock here so an IME committing Han before Kana is not locked to Chinese.
                contextIso = DetectLocally(newTrimmed);
                contextIsoConfident = contextIso.Length > 0;
            }
            else if (!contextIsoConfident)
            {
                // An edit keeps a confident language, but an unsure guess refreshes until confident.
                var guess = LocalLanguageDetector.Detect(newTrimmed);
                contextIso = guess?.Iso ?? "";
                contextIsoConfident = guess is { Iso.Length: > 0, Confidence: >= MinLocalConfidence };
            }
        }
        PrepareReferenceText();
        if (!CanCollapseContext && IsContextCollapsed)
            IsContextCollapsed = false;
        Notify(
            nameof(ShowTranslateContextButton),
            nameof(CanCollapseContext),
            nameof(ShowContextMenuButton),
            nameof(ContextCollapsedSummary),
            nameof(ShowContextCollapsedSummary),
            nameof(AddToContextTip),
            nameof(CanReplaceContext),
            nameof(CanAppendOutputToContext));
        NotifyContextLanguageChanged();
        NotifyInsertAvailability();
        UpdateReplyPrompt(fromEdit: true);
        if (settingContext && ContextText.Length > MaxContextChars)
            ContextTailScrollRequested?.Invoke(this, EventArgs.Empty);
        if (suppressAutoRetranslate || disposed) return;

        CommitOutputEdit();
        lastEntry = null;
        ClearInsights();
        OnPropertyChanged(nameof(IsOutputStale));
        NotifyQuickInsightsCanExecute();
        CancelDebounce();
        var isStoppedOrFailed = !IsBusy && lastTranslatedSource is null;
        if (!HasContext && !string.IsNullOrWhiteSpace(SourceText) && !isStoppedOrFailed && !IsSecretBlocked)
            ScheduleDebouncedRetranslate(); // with a context everything waits for Ctrl+Enter
    }

    /// <summary>Empty when the hotkey is off or invalid.</summary>
    string ContextHotkeyLabel => settings.GlobalHotkeyEnabled &&
        GlobalHotkeyParser.TryParse(settings.ContextHotkey, out var parsed, out _) && parsed is not null
        ? GlobalHotkeyParser.FormatDisplay(parsed.Canonical)
        : "";

    public string ContextPlaceholder => ContextHotkeyLabel is { Length: > 0 } hotkey
        ? $"{Loc.T("Quick_ContextPlaceholder")}\n{Loc.T("Quick_ContextHotkeyHint", hotkey)}"
        : Loc.T("Quick_ContextPlaceholder");

    /// <summary>The translation is pasted or copied and the popup stays open for the next reply.</summary>
    void ShowReplySent(string statusKey)
    {
        Status = HasContext && ContextHotkeyLabel is { Length: > 0 } hotkey
            ? Loc.T("Quick_NextReplyStatus", Loc.T(statusKey), hotkey)
            : Loc.T(statusKey);
        IsError = false;
        isSentReplyShown = HasContext && !IsReplyNotTranslated;
        NotifyInsertAvailability();
    }

    /// <summary>True once after a reply is sent: the first click selects it, so that the next one is typed over it.</summary>
    internal bool TakeSentReplySelection()
    {
        var shouldSelect = isSentReplyShown && HasContext;
        isSentReplyShown = false;
        return shouldSelect;
    }

    /// <summary>An answer goes to the language of the context instead of the one the user picked, but only that one text.</summary>
    void RememberPickedTarget(string picked, string newTarget, bool hadContext, string contextIsoForRun)
    {
        if (userPickedTargetManually && hadContext && newTarget == contextIsoForRun)
            pickedTargetIso = picked;
    }

    void RestorePickedTarget()
    {
        // The user may have set the source to the picked language since, and a text is not translated into its own.
        if (pickedTargetIso is { } iso && !Languages.SameLanguageFamily(iso, SourceSelected?.Iso))
        {
            SetTargetSelection(iso);
            RuleBadgeText = "";
        }
        pickedTargetIso = null;
    }

    void RestoreRuleBaseTarget()
    {
        if (ruleBaseTargetIso is { } iso && !Languages.SameLanguageFamily(iso, SourceSelected?.Iso))
        {
            SetTargetSelection(iso);
            RuleBadgeText = "";
        }
        ruleBaseTargetIso = null;
    }

    [RelayCommand]
    void UseAsContext()
    {
        if (disposed) return;
        if (string.IsNullOrWhiteSpace(SourceText))
        {
            IsContextCollapsed = false;
            ShowContext();
            ContextFocusRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        var text = SourceText.Trim();
        SetPreviousContext(CaptureContextSnapshot(movedSource: text));
        var iso = EffectiveSwapSource();
        var hadPickedTarget = userPickedTargetManually;
        var preservedTranslation = !IsBusy && !IsError && !IsOutputStale && HasOutput &&
                                   string.Equals(text, lastTranslatedSource, StringComparison.Ordinal)
            ? OutputText.Trim()
            : "";
        var preservedTranslationTarget = preservedTranslation.Length > 0
            ? (!string.IsNullOrEmpty(lastEntry?.To) ? lastEntry.To : (TargetSelected?.Iso ?? lastTargetIso))
            : null;

        // Reset SourceSelected to auto before ClearSource so RestorePickedTarget is not blocked by the old locked source.
        suppressAutoRetranslate = true;
        try
        {
            SourceSelected = FindByIso(SourceLanguages, "auto") ?? SourceLanguages[0];
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        ClearSource();
        userPickedTargetManually = hadPickedTarget;
        IsContextCollapsed = false;
        SetContext(text, iso is "auto" ? "" : iso);
        ShowContext();
        if (preservedTranslation.Length > 0 && preservedTranslationTarget is { Length: > 0 })
        {
            contextTranslationTarget = preservedTranslationTarget;
            ContextTranslation = preservedTranslation;
            IsContextTranslationExpanded = true;
        }
        if (ContextText.Length > MaxContextChars)
            ContextTailScrollRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void AppendToContext()
    {
        if (disposed) return;
        if (!HasContext)
        {
            UseAsContext();
            return;
        }
        if (string.IsNullOrWhiteSpace(SourceText)) return;

        var text = SourceText.Trim();
        SetPreviousContext(CaptureContextSnapshot(movedSource: text));
        var hadPickedTarget = userPickedTargetManually;
        var freshOutput = !IsBusy && !IsError && !IsOutputStale && HasOutput &&
                          string.Equals(text, lastTranslatedSource, StringComparison.Ordinal)
            ? OutputText.Trim()
            : "";
        var freshOutputTarget = freshOutput.Length > 0
            ? (!string.IsNullOrEmpty(lastEntry?.To) ? lastEntry.To : (TargetSelected?.Iso ?? lastTargetIso))
            : null;
        var prevTranslation = ContextTranslation.Trim();
        var prevTranslationTarget = contextTranslationTarget;
        var prevExpanded = IsContextTranslationExpanded;
        var keepIso = contextIso;
        var keepConfident = contextIsoConfident;
        var combined = ContextText.TrimEnd() + "\n" + text;

        ClearSource();
        userPickedTargetManually = hadPickedTarget;
        IsContextCollapsed = false;
        settingContext = true;
        try
        {
            if (keepIso.Length > 0)
            {
                contextIso = keepIso;
                contextIsoConfident = keepConfident;
            }
            else
            {
                var guess = LocalLanguageDetector.Detect(combined);
                contextIso = guess?.Iso ?? "";
                contextIsoConfident = guess is { Confidence: >= MinLocalConfidence };
            }
            ContextText = combined;
        }
        finally
        {
            settingContext = false;
        }
        if (prevTranslation.Length > 0 && prevTranslationTarget is not null &&
            freshOutput.Length > 0 && freshOutputTarget is not null &&
            Languages.SameLanguageFamily(prevTranslationTarget, freshOutputTarget))
        {
            contextTranslationTarget = prevTranslationTarget;
            ContextTranslation = prevTranslation + "\n" + freshOutput;
            IsContextTranslationExpanded = prevExpanded;
        }
        ShowContext();
    }

    [RelayCommand]
    void AppendOutputToContext()
    {
        if (disposed || !CanAppendOutputToContext) return;
        var reply = OutputText.Trim();
        var src = (SourceText ?? "").Trim();
        var srcIso = EffectiveSwapSource();
        if (string.IsNullOrEmpty(srcIso) || srcIso == "auto")
            srcIso = !string.IsNullOrEmpty(lastEntry?.From) && lastEntry.From != "auto"
                ? lastEntry.From
                : LocalLanguageDetector.Detect(src)?.Iso ?? "";
        var prevTranslation = ContextTranslation.Trim();
        var prevTranslationTarget = contextTranslationTarget;
        var prevExpanded = IsContextTranslationExpanded;
        var keepIso = contextIso;
        var keepConfident = contextIsoConfident;
        var combined = ContextText.TrimEnd() + "\n" + reply;
        SetPreviousContext(CaptureContextSnapshot() with
        {
            PrevOutputContext = outputContext,
            PrevLastTranslatedContext = lastTranslatedContext,
            AppendedOutputContext = combined,
            AppendedSource = outputSource,
        });

        outputContext = combined;
        lastTranslatedContext = combined;
        settingContext = true;
        suppressAutoRetranslate = true;
        try
        {
            contextIso = keepIso;
            contextIsoConfident = keepConfident;
            ContextText = combined;
        }
        finally
        {
            suppressAutoRetranslate = false;
            settingContext = false;
        }
        if (prevTranslation.Length > 0 && prevTranslationTarget is not null &&
            src.Length > 0 && srcIso.Length > 0 &&
            Languages.SameLanguageFamily(prevTranslationTarget, srcIso))
        {
            contextTranslationTarget = prevTranslationTarget;
            ContextTranslation = prevTranslation + "\n" + src;
            IsContextTranslationExpanded = prevExpanded;
        }
        Status = Loc.T("Quick_AddedToContext");
        IsError = false;
        OnPropertyChanged(nameof(CanAppendOutputToContext));
        OnPropertyChanged(nameof(IsOutputStale));
        NotifyInsertAvailability();
    }

    [RelayCommand]
    void ToggleContextCollapsed()
    {
        if (disposed || !CanCollapseContext) return;
        IsContextCollapsed = !IsContextCollapsed;
        if (!IsContextCollapsed && ContextText.Length > MaxContextChars)
            ContextTailScrollRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void UndoContext()
    {
        if (disposed || previousContext is not { } snap) return;
        // A text typed since then stays.
        var returnsSource = snap.Source.Length > 0 && string.IsNullOrWhiteSpace(SourceText);
        if (snap.Text.Length == 0)
        {
            var holdsOnlyMovedText = !HasContext || ContextText.Trim() == snap.Source;
            ClearContext(); // can be undone too, unless the source box gets everything back
            if (returnsSource)
            {
                if (holdsOnlyMovedText) SetPreviousContext(null);
                Status = "";
                SourceText = snap.Source;
            }
            return;
        }

        SetPreviousContext(null);
        IsContextCollapsed = false;
        var isUndoingAppendedOutput = snap.AppendedOutputContext is { } appendedCtx &&
            string.Equals(outputContext, appendedCtx, StringComparison.Ordinal) &&
            string.Equals(outputSource, snap.AppendedSource, StringComparison.Ordinal);
        if (isUndoingAppendedOutput)
        {
            outputContext = snap.PrevOutputContext ?? "";
            lastTranslatedContext = snap.PrevLastTranslatedContext ?? "";
        }
        var wasCleared = activeStatusPrompt == StatusPromptKind.ContextCleared;
        settingContext = true;
        var prevSuppress = suppressAutoRetranslate;
        if (isUndoingAppendedOutput)
            suppressAutoRetranslate = true;
        var unchanged = string.Equals(ContextText, snap.Text, StringComparison.Ordinal);
        try
        {
            contextIso = snap.Iso;
            contextIsoConfident = snap.IsoConfident;
            ContextText = snap.Text;
        }
        finally
        {
            suppressAutoRetranslate = prevSuppress;
            settingContext = false;
        }
        if (isUndoingAppendedOutput)
            CancelDebounce();
        if (unchanged)
        {
            ClearContextTranslationState();
            PrepareReferenceText();
            OnPropertyChanged(nameof(ShowTranslateContextButton));
            NotifyContextLanguageChanged();
            NotifyInsertAvailability();
            UpdateReplyPrompt(fromEdit: true);
        }
        contextTranslationTarget = snap.TranslationTarget;
        ContextTranslation = snap.Translation;
        IsContextTranslationExpanded = snap.TranslationExpanded;
        if (returnsSource)
            SourceText = snap.Source;
        ShowContext();
        if (wasCleared)
        {
            Status = "";
            if (!string.IsNullOrWhiteSpace(SourceText))
                UpdateReplyPrompt(fromEdit: true);
        }
        OnPropertyChanged(nameof(IsOutputStale));
        OnPropertyChanged(nameof(CanAppendOutputToContext));
        NotifyInsertAvailability();
        RefreshTargetPreview();
        if (ContextText.Length > MaxContextChars)
            ContextTailScrollRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    void ToggleContextTranslation()
    {
        if (!disposed && HasContextTranslation)
            IsContextTranslationExpanded = !IsContextTranslationExpanded;
    }

    [RelayCommand]
    void CancelContextTranslation()
    {
        contextTranslateGen++;
        coordinator.CancelContextTranslation();
        IsContextTranslating = false;
    }

    [RelayCommand]
    public async Task<bool> TranslateContextAsync()
    {
        if (disposed || !HasContext) return false;
        IsContextCollapsed = false; // the translation is shown in the open row
        if (!settings.HasProvider)
        {
            ContextTranslationError = Loc.T("VM_Quick_NoProviderConfigured");
            return false;
        }

        var startedRoute = ActiveRoute;
        var hasExplicitOverride = sessionModelOverride is not null || IsQuickModelTier;
        var mayUseBasic = !hasExplicitOverride && Tier != QualityTier.Basic;
        var detectOnStartedRoute = hasExplicitOverride ||
            (mayUseBasic &&
             !settings.ShouldProtectSecrets(isQuickTranslate: true, startedRoute.BaseUrl) &&
             settings.ShouldProtectSecrets(isQuickTranslate: true, settings.Route(QualityTier.Basic).BaseUrl));
        var textToSend = PrepareReferenceText(includeBasicTier: mayUseBasic && !detectOnStartedRoute);
        if (textToSend.Length == 0)
        {
            ContextTranslationError = "";
            return false;
        }

        var baseTargetIso = EffectivePreviewBaseTargetIso();
        var preflight = TranslationRouteResolver.ResolvePreflight(
            settings,
            textToSend,
            from: "auto",
            to: baseTargetIso,
            isQuickTranslate: true,
            allowRouteRule: !userPickedTargetManually,
            minLocalConfidence: MinLocalConfidence,
            canSelectTarget: iso => FindByIso(TargetLanguages, iso) is not null,
            resolveFallbackTarget: (det, cur) => QuickTranslatePresets.ResolveFallbackTargetIso(det, cur, settings, history?.SnapshotEntries()),
            ownLanguages: OwnLanguages);

        if (!contextIsoConfident && preflight.LocalDetectedIso is { Length: > 0 } localIso && localIso != "auto")
        {
            contextIso = localIso;
            contextIsoConfident = true;
            NotifyContextLanguageChanged();
        }

        if (preflight.SameLanguageIso is { } sameIso)
        {
            ContextTranslationError = Loc.T("VM_Quick_AlreadyInLanguage", LanguageNames.Label(sameIso));
            return false;
        }

        var myGen = ++contextTranslateGen;
        ContextTranslationError = "";
        contextTranslationTarget = null;
        ContextTranslation = "";
        IsContextTranslationExpanded = true;
        IsContextTranslating = true;

        var options = SelectedPreset?.Options ?? PresetChoices[0].Options;
        if (options.ReferenceText.Length > 0)
            options = options.WithReferenceText("");

        try
        {
            var outcome = await coordinator.TranslateContextAsync(
                textToSend,
                preflight.From,
                preflight.To,
                Tier,
                partial =>
                {
                    if (myGen == contextTranslateGen && !disposed)
                        ContextTranslation = partial;
                },
                lang =>
                {
                    if (myGen == contextTranslateGen && !disposed && !contextIsoConfident &&
                        !string.IsNullOrWhiteSpace(lang) && lang != "auto")
                    {
                        contextIso = lang;
                        contextIsoConfident = true;
                        NotifyContextLanguageChanged();
                    }
                },
                detected => TranslationRouteResolver.ResolveTargetOrThrow(
                    settings,
                    detected,
                    preflight.To,
                    preflight.MismatchedFrom,
                    isQuickTranslate: true,
                    allowRouteRule: !userPickedTargetManually,
                    canSelectTarget: iso => FindByIso(TargetLanguages, iso) is not null,
                    resolveFallbackTarget: (det, cur) => QuickTranslatePresets.ResolveFallbackTargetIso(det, cur, settings, history?.SnapshotEntries())).Target,
                optionsOverride: options,
                routeOverride: startedRoute,
                detectOnRouteOverride: detectOnStartedRoute);

            if (myGen != contextTranslateGen || disposed) return false;
            ContextTranslation = outcome.Output;
            if (outcome.Truncated)
                ContextTranslationError = Loc.T("VM_Quick_DoneTruncated", outcome.Elapsed.TotalSeconds);
            else if (outcome.IsTooShort)
                ContextTranslationError = Loc.T("VM_Quick_TooShort");
            else if (!string.IsNullOrWhiteSpace(outcome.Output))
                contextTranslationTarget = outcome.TargetIso.Length > 0 ? outcome.TargetIso : preflight.To;
            return !string.IsNullOrWhiteSpace(outcome.Output);
        }
        catch (SameLanguageException ex)
        {
            if (myGen == contextTranslateGen && !disposed)
                ContextTranslationError = Loc.T("VM_Quick_AlreadyInLanguage", LanguageNames.Label(ex.Iso));
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (myGen == contextTranslateGen && !disposed)
            {
                ContextTranslationError = ProviderErrors.StatusMessage(
                    ex, Loc.T("VM_Quick_TranslationFailed"), ProviderErrors.SafeUrl(() => startedRoute.BaseUrl));
            }
            return false;
        }
        finally
        {
            if (myGen == contextTranslateGen && !disposed)
                IsContextTranslating = false;
        }
    }

    /// <summary>The text captured by the context hotkey. A reply the user has typed but not pasted stays.
    /// With no text captured the user can paste one into the context box.</summary>
    internal void LoadContext(string text, IntPtr targetWindow, bool preserveSession)
    {
        if (disposed) return;
        var hasText = !string.IsNullOrWhiteSpace(text);
        var source = (SourceText ?? "").Trim();
        if (preserveSession && (!hasText || (source.Length > 0 && source != replaceableSource)))
            TargetWindow = targetWindow;
        else
            LoadTrigger("", targetWindow, preserveSession);
        if (hasText)
        {
            var trimmed = text.Trim();
            if (HasContext && !string.Equals(ContextText.Trim(), trimmed, StringComparison.Ordinal))
                SetPreviousContext(CaptureContextSnapshot());
            IsContextCollapsed = false;
            SetContext(trimmed, iso: "");
        }
        ShowContext();
        if (!HasContext)
            ContextFocusRequested?.Invoke(this, EventArgs.Empty);
        else
            SourceFocusRequested?.Invoke(this, EventArgs.Empty);
        if (!hasText && HasContext && source.Length > 0 && source == replaceableSource)
        {
            isSentReplyShown = false;
            SourceSelectAllRequested?.Invoke(this, EventArgs.Empty); // the next reply is typed over the previous one
        }
    }

    /// <param name="iso">Empty when unknown: then even an unsure guess is taken, because without one
    /// an answer goes to the fallback language, which is right less often.</param>
    void SetContext(string text, string iso)
    {
        suppressAutoRetranslate = true;
        try
        {
            // The next text may be in another language, e.g. an answer to this one.
            SourceSelected = FindByIso(SourceLanguages, "auto") ?? SourceLanguages[0];
        }
        finally
        {
            suppressAutoRetranslate = false;
        }
        settingContext = true;
        var unchanged = string.Equals(ContextText, text, StringComparison.Ordinal);
        try
        {
            if (iso.Length > 0)
            {
                contextIso = iso;
                contextIsoConfident = true;
            }
            else
            {
                var guess = LocalLanguageDetector.Detect(text);
                contextIso = guess?.Iso ?? "";
                contextIsoConfident = guess is { Confidence: >= MinLocalConfidence };
            }
            ContextText = text;
        }
        finally
        {
            settingContext = false;
        }
        if (unchanged)
        {
            // CommunityToolkit skips OnContextTextChanged when assigning an identical string.
            ClearContextTranslationState();
            PrepareReferenceText();
            OnPropertyChanged(nameof(ShowTranslateContextButton));
            NotifyContextLanguageChanged();
            NotifyInsertAvailability();
            UpdateReplyPrompt(fromEdit: true);
        }
    }

    void ShowContext()
    {
        IsContextVisible = true;
        if (!IsPinned)
        {
            autoPinnedForContext = true;
            IsPinned = true; // the context is gone once the popup closes, and an unpinned one closes on the first click elsewhere
        }
        if (string.IsNullOrWhiteSpace(SourceText))
            SetStatusPrompt(StatusPromptKind.EnterText);
    }

    [RelayCommand]
    void ClearContext()
    {
        if (disposed) return;
        var hadContext = HasContext;
        if (hadContext)
        {
            clearedContextSource = (SourceText ?? "").Trim();
            SetPreviousContext(CaptureContextSnapshot());
        }
        ClearContextTranslationState();
        IsContextVisible = false;
        IsContextCollapsed = false;
        ContextText = "";
        if (!IsBusy)
        {
            RestorePickedTarget();
            if (!userPickedTargetManually)
                RestoreRuleBaseTarget();
        }
        if (autoPinnedForContext)
        {
            autoPinnedForContext = false;
            IsPinned = false;
        }
        if (hadContext && string.IsNullOrWhiteSpace(SourceText))
        {
            SetStatusPrompt(StatusPromptKind.ContextCleared);
            IsError = false;
        }
    }

    internal void CopyContextFrom(QuickTranslateViewModel other)
    {
        settingContext = true;
        try
        {
            contextIso = other.contextIso;
            contextIsoConfident = other.contextIsoConfident;
            ContextText = other.ContextText;
            IsContextVisible = other.IsContextVisible;
            contextTranslationTarget = other.contextTranslationTarget;
            ContextTranslation = other.ContextTranslation;
            IsContextTranslationExpanded = other.IsContextTranslationExpanded;
        }
        finally
        {
            settingContext = false;
        }
    }

    /// <summary>The context as the model gets it. <see cref="ContextNotice"/> says when it gets less than the user sees.</summary>
    string PrepareReferenceText(bool includeBasicTier = false) =>
        PrepareReferenceTextForRoute(ActiveRoute.BaseUrl, includeBasicTier, updateNotice: true);

    internal bool WillSendContext =>
        HasContext && PrepareReferenceTextForRoute(ActiveRoute.BaseUrl, updateNotice: false).Length > 0;

    internal string PrepareReferenceTextForRoute(string? routeBaseUrl, bool includeBasicTier = false, bool updateNotice = false)
    {
        if (updateNotice) ContextNotice = "";
        var text = ContextText.Trim();
        var maskedCount = 0;
        IReadOnlyList<int> maskStarts = [];
        var protectSecrets = settings.ShouldProtectSecrets(isQuickTranslate: true, routeBaseUrl) ||
            (includeBasicTier && settings.ShouldProtectSecrets(isQuickTranslate: true, settings.Route(QualityTier.Basic).BaseUrl));
        if (protectSecrets)
        {
            var options = settings.BuildSecretGuardOptions();
            if (SecretGuard.Detect(text, options) is { } detection)
            {
                if (!detection.CanMask)
                {
                    if (updateNotice) ContextNotice = Loc.T("VM_Quick_ContextNotChecked");
                    return "";
                }
                (text, maskStarts) = SecretGuard.MaskWithLocations(text, detection, options);
                maskedCount = detection.Count;
            }
        }
        var truncated = text.Length > MaxContextChars;
        if (truncated)
        {
            var (tail, retained) = TailPreservingMasks(text, maskStarts, MaxContextChars);
            if (maskStarts.Count > 0)
                maskedCount = retained == maskStarts.Count ? maskedCount : retained;
            text = tail;
        }
        if (updateNotice)
        {
            ContextNotice = (maskedCount > 0, truncated) switch
            {
                (true, true) => $"{Loc.T("VM_Quick_ContextSecretsMasked", maskedCount)} {Loc.T("VM_Quick_ContextTooLong", MaxContextChars)}",
                (true, false) => Loc.T("VM_Quick_ContextSecretsMasked", maskedCount),
                (false, true) => Loc.T("VM_Quick_ContextTooLong", MaxContextChars),
                _ => "",
            };
        }
        return text;
    }

    /// <summary>A text already in the target language is most likely an answer, so it goes to the language of the context.</summary>
    string? ResolveFallbackTarget(string detected, string currentTo) =>
        ResolveFallbackTargetForContext(detected, currentTo, HasContext, EffectiveContextIso);

    string? ResolveFallbackTargetForContext(string detected, string currentTo, bool hadContext, string iso) =>
        hadContext &&
        iso.Length > 0 &&
        !Languages.SameLanguageFamily(iso, detected) &&
        FindByIso(TargetLanguages, iso) is not null
            ? iso
            : QuickTranslatePresets.ResolveFallbackTargetIso(detected, currentTo, settings, history?.SnapshotEntries());

    internal static (string Tail, int RetainedMasks) TailPreservingMasks(
        string text, IReadOnlyList<int> maskStarts, int maxChars)
    {
        var cut = TextChunker.TailStart(text, maxChars);
        var retained = 0;
        if (maskStarts.Count > 0)
        {
            var maskLen = SecretGuard.MaskText.Length;
            foreach (var start in maskStarts)
            {
                if (start < cut && cut < start + maskLen)
                {
                    cut = start + maskLen;
                    while (cut < text.Length && char.IsWhiteSpace(text[cut]))
                        cut++;
                    break;
                }
            }
            foreach (var start in maskStarts)
            {
                if (start >= cut)
                    retained++;
            }
        }
        return (cut == 0 ? text : text[cut..], retained);
    }

    internal static bool IsReplacedContext(string oldTrimmed, string newTrimmed)
    {
        if (oldTrimmed.Length == 0 || newTrimmed.Length == 0) return true;
        var shorter = Math.Min(oldTrimmed.Length, newTrimmed.Length);
        var prefix = 0;
        while (prefix < shorter && oldTrimmed[prefix] == newTrimmed[prefix])
            prefix++;
        var suffix = 0;
        var remaining = shorter - prefix;
        while (suffix < remaining &&
               oldTrimmed[oldTrimmed.Length - 1 - suffix] == newTrimmed[newTrimmed.Length - 1 - suffix])
            suffix++;
        var shared = prefix + suffix;
        return shared == 0 || shared * 2 < shorter;
    }

    // the preview and the run get the same set, so that the preview does not promise another target;
    // a snapshot, because a finished translation can enter the history meanwhile
    IReadOnlySet<string> OwnLanguages => LanguageCatalog.OwnLanguages(settings, history?.SnapshotEntries());

    static string DetectLocally(string text) =>
        LocalLanguageDetector.Detect(text) is { Confidence: >= MinLocalConfidence } found ? found.Iso : "";
}
