using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Language selection, swapping, resolution, and active glossary matching,
/// split out of <see cref="TranslateViewModel"/>.</summary>
public sealed partial class TranslateViewModel
{
    // ---- languages -------------------------------------------------------

    bool CanLockDetected =>
        detectedLang.Length > 0 &&
        detectedLang != "auto" &&
        ResolveSource("auto") == "auto" &&
        SourceLanguages.Any(l => l.Iso == detectedLang);

    [RelayCommand(CanExecute = nameof(CanLockDetected))]
    void LockDetected()
    {
        if (!CanLockDetected) return;
        var iso = detectedLang;
        var to = ResolveTarget(settings.TargetLang);
        SetDetectedLang("");
        SetLanguages(iso, to);
        settings.SourceLang = iso;
        Status = $"Source set to {LanguageNames.Label(iso)}";
    }

    string EffectiveSwapSource()
    {
        var from = ResolveSource("auto");
        if (from == "auto" && detectedLang.Length > 0)
            return detectedLang;
        return from;
    }

    bool CanSwap
    {
        get
        {
            var from = EffectiveSwapSource();
            return from != "auto" && TargetLanguages.Any(l => l.Iso == from);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSwap))]
    void Swap()
    {
        var from = EffectiveSwapSource();
        var to = ResolveTarget(settings.TargetLang);
        if (from == "auto" || !TargetLanguages.Any(l => l.Iso == from)) return;
        SetDetectedLang("");
        SetLanguages(to, from);
    }

    string ResolveSource(string fallback) =>
        LanguageCatalog.Resolve(SourceLanguages, SourceText, SourceSelected, fallback);

    string ResolveTarget(string fallback) =>
        LanguageCatalog.Resolve(TargetLanguages, TargetText, TargetSelected, fallback);

    void SetLanguages(string from, string to)
    {
        syncingLanguages = true;
        try
        {
            SourceSelected = SourceLanguages.FirstOrDefault(l => l.Iso == from);
            SourceText = LanguageNames.Label(from);
            TargetSelected = TargetLanguages.FirstOrDefault(l => l.Iso == to);
            TargetText = LanguageNames.Label(to);
            lastSourceIso = from;
            lastTargetIso = to;
        }
        finally
        {
            syncingLanguages = false;
        }
        OnLanguageInputChanged();
    }

    public int ActiveGlossaryCount
    {
        get
        {
            var from = ResolveSource(settings.SourceLang);
            var to = ResolveTarget(settings.TargetLang);
            return settings.Options.Glossary.Count(g => g.Matches(from, to));
        }
    }

    public bool HasActiveGlossary => ActiveGlossaryCount > 0;

    public string ActiveGlossaryLabel => ActiveGlossaryCount == 1 ? "Glossary · 1" : $"Glossary · {ActiveGlossaryCount}";

    public void RefreshGlossary()
    {
        OnPropertyChanged(nameof(ActiveGlossaryCount));
        OnPropertyChanged(nameof(HasActiveGlossary));
        OnPropertyChanged(nameof(ActiveGlossaryLabel));
    }

    partial void OnSourceTextChanged(string? value)
    {
        if (!syncingLanguages) OnLanguageInputChanged();
    }

    partial void OnTargetTextChanged(string? value)
    {
        if (!syncingLanguages) OnLanguageInputChanged();
    }

    partial void OnSourceSelectedChanged(LangItem? value)
    {
        if (syncingLanguages) return;
        if (value is { Iso: not "auto" and not "url" })
        {
            var currentTarget = ResolveTarget(settings.TargetLang);
            if (string.Equals(value.Iso, currentTarget, StringComparison.OrdinalIgnoreCase) &&
                lastSourceIso is not ("auto" or "url") &&
                !string.Equals(lastSourceIso, value.Iso, StringComparison.OrdinalIgnoreCase) &&
                TargetLanguages.Any(l => string.Equals(l.Iso, lastSourceIso, StringComparison.OrdinalIgnoreCase)))
            {
                var nextTarget = lastSourceIso;
                SetTargetOnly(nextTarget);
                lastSourceIso = value.Iso;
                lastTargetIso = nextTarget;
                OnLanguageInputChanged();
                return;
            }
            lastSourceIso = value.Iso;
        }
        else if (value is not null)
        {
            lastSourceIso = value.Iso;
        }
        OnLanguageInputChanged();
    }

    partial void OnTargetSelectedChanged(LangItem? value)
    {
        if (syncingLanguages) return;
        if (value is not null)
        {
            var currentSource = ResolveSource(settings.SourceLang);
            if (currentSource is not ("auto" or "url") &&
                string.Equals(value.Iso, currentSource, StringComparison.OrdinalIgnoreCase) &&
                lastTargetIso is not ("auto" or "url") &&
                !string.Equals(lastTargetIso, value.Iso, StringComparison.OrdinalIgnoreCase) &&
                SourceLanguages.Any(l => string.Equals(l.Iso, lastTargetIso, StringComparison.OrdinalIgnoreCase)))
            {
                var nextSource = lastTargetIso;
                SetSourceOnly(nextSource);
                lastSourceIso = nextSource;
                lastTargetIso = value.Iso;
                OnLanguageInputChanged();
                return;
            }
            lastTargetIso = value.Iso;
        }
        OnLanguageInputChanged();
    }

    void SetSourceOnly(string from)
    {
        syncingLanguages = true;
        try
        {
            SourceSelected = SourceLanguages.FirstOrDefault(l => l.Iso == from);
            SourceText = LanguageNames.Label(from);
        }
        finally
        {
            syncingLanguages = false;
        }
    }

    void SetTargetOnly(string to)
    {
        syncingLanguages = true;
        try
        {
            TargetSelected = TargetLanguages.FirstOrDefault(l => l.Iso == to);
            TargetText = LanguageNames.Label(to);
        }
        finally
        {
            syncingLanguages = false;
        }
    }

    void OnLanguageInputChanged()
    {
        LanguageHint = "";
        LanguageHintIsWarn = false;
        SwapCommand.NotifyCanExecuteChanged();
        LockDetectedCommand.NotifyCanExecuteChanged();
        RefreshGlossary();
    }

    /// <summary>Explains a typed language that matched nothing, instead of silently falling back.</summary>
    string LanguageHintFor()
    {
        var parts = new List<string>();
        if (UnknownLanguage(SourceText, SourceLanguages, SourceSelected) is { } source)
            parts.Add($"\u201c{source}\u201d is not a known language \u2014 detection will be used.");
        if (UnknownLanguage(TargetText, TargetLanguages, TargetSelected) is { } target)
            parts.Add($"\u201c{target}\u201d is not a known language \u2014 the previous target stays.");
        return string.Join(" ", parts);
    }

    static string? UnknownLanguage(string? typed, IReadOnlyList<LangItem> items, LangItem? selected)
    {
        var text = typed?.Trim() ?? "";
        if (text.Length == 0 || selected is not null) return null;
        return LanguageCatalog.Find(items, text) is null ? text : null;
    }
}
