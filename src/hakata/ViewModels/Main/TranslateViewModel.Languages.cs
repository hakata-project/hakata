using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>Language selection, swapping, resolution, and active glossary matching,
/// split out of <see cref="TranslateViewModel"/>.</summary>
public sealed partial class TranslateViewModel
{
    // ---- languages -------------------------------------------------------

    bool CanSwap => ResolveSource("auto") != "auto";

    [RelayCommand(CanExecute = nameof(CanSwap))]
    void Swap()
    {
        var from = ResolveSource(settings.SourceLang);
        var to = ResolveTarget(settings.TargetLang);
        if (from == "auto") return; // nothing to swap into the source slot
        SetLanguages(to, from);
    }

    string ResolveSource(string fallback) =>
        LanguageCatalog.Resolve(SourceLanguages, SourceText, SourceSelected, fallback);

    string ResolveTarget(string fallback) =>
        LanguageCatalog.Resolve(TargetLanguages, TargetText, TargetSelected, fallback);

    void SetLanguages(string from, string to)
    {
        SourceSelected = SourceLanguages.FirstOrDefault(l => l.Iso == from);
        SourceText = LanguageNames.Label(from);
        TargetSelected = TargetLanguages.FirstOrDefault(l => l.Iso == to);
        TargetText = LanguageNames.Label(to);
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

    partial void OnSourceTextChanged(string? value) => OnLanguageInputChanged();
    partial void OnTargetTextChanged(string? value) => OnLanguageInputChanged();
    partial void OnSourceSelectedChanged(LangItem? value) => OnLanguageInputChanged();
    partial void OnTargetSelectedChanged(LangItem? value) => OnLanguageInputChanged();

    void OnLanguageInputChanged()
    {
        LanguageHint = "";
        SwapCommand.NotifyCanExecuteChanged();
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
