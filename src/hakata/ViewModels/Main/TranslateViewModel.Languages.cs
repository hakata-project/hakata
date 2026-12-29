using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Material.Icons;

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
        SourceLanguages.Any(l => string.Equals(l.Iso, detectedLang, StringComparison.OrdinalIgnoreCase));

    [RelayCommand(CanExecute = nameof(CanLockDetected))]
    void LockDetected()
    {
        if (!CanLockDetected) return;
        var iso = detectedLang;
        SetDetectedLang("");
        SetSourceOnly(iso);
        lastSourceIso = iso;
        shownLanguages = shownLanguages with { Source = iso.ToLowerInvariant() };
        settings.SourceLang = iso;
        OnLanguageInputChanged(markStale: false);
        UpdateStaleState("VM_Translate_StaleLanguagesChanged", showStatus: false);
        Status = Loc.T("VM_Translate_SourceSetTo", LanguageNames.Label(iso));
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
            return from != "auto" && TargetLanguages.Any(l => string.Equals(l.Iso, from, StringComparison.OrdinalIgnoreCase));
        }
    }

    [RelayCommand(CanExecute = nameof(CanSwap))]
    void Swap()
    {
        var from = EffectiveSwapSource();
        var to = ResolveTarget(settings.TargetLang);
        if (from == "auto" || !TargetLanguages.Any(l => string.Equals(l.Iso, from, StringComparison.OrdinalIgnoreCase))) return;
        SetDetectedLang("");
        var trimmedInput = (InputText ?? "").Trim();
        manualTargetForText = trimmedInput.Length > 0 ? trimmedInput : null;
        SetLanguages(to, from, markStale: true);
    }

    string ResolveSource(string fallback) =>
        LanguageCatalog.Resolve(SourceLanguages, SourceText, SourceSelected, fallback);

    string ResolveTarget(string fallback) =>
        LanguageCatalog.Resolve(TargetLanguages, TargetText, TargetSelected, fallback);

    void SetLanguages(string from, string to, bool markStale = false)
    {
        syncingLanguages = true;
        try
        {
            SourceSelected = SourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, from, StringComparison.OrdinalIgnoreCase));
            SourceText = LanguageNames.Label(from);
            TargetSelected = TargetLanguages.FirstOrDefault(l => string.Equals(l.Iso, to, StringComparison.OrdinalIgnoreCase));
            TargetText = LanguageNames.Label(to);
            lastSourceIso = from;
            lastTargetIso = to;
        }
        finally
        {
            syncingLanguages = false;
        }
        if (!markStale)
            shownLanguages = CurrentLanguageSnapshot();
        OnLanguageInputChanged(markStale);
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

    public string ActiveGlossaryLabel => ActiveGlossaryCount == 1
        ? Loc.T("VM_Translate_GlossaryOne")
        : Loc.T("VM_Translate_GlossaryCount", ActiveGlossaryCount);

    public void RefreshGlossary()
    {
        OnPropertyChanged(nameof(ActiveGlossaryCount));
        OnPropertyChanged(nameof(HasActiveGlossary));
        OnPropertyChanged(nameof(ActiveGlossaryLabel));
        SyncInsightsGlossaryState();
    }

    partial void OnSourceTextChanged(string? value)
    {
        if (!syncingLanguages) OnLanguageInputChanged();
    }

    partial void OnTargetTextChanged(string? value)
    {
        if (syncingLanguages) return;
        if (ConcreteTargetIso() is { } typedIso &&
            !string.Equals(typedIso, lastTargetIso, StringComparison.OrdinalIgnoreCase))
        {
            var trimmedInput = (InputText ?? "").Trim();
            manualTargetForText = trimmedInput.Length > 0 ? trimmedInput : null;
        }
        OnLanguageInputChanged();
    }

    partial void OnSourceSelectedChanged(LangItem? value)
    {
        if (syncingLanguages) return;
        if (value is not null)
        {
            syncingLanguages = true;
            try { SourceText = value.DisplayName; }
            finally { syncingLanguages = false; }
        }
        if (value is { Iso: not "auto" })
        {
            SetDetectedLang("");
            var currentTarget = ResolveTarget(settings.TargetLang);
            if (string.Equals(value.Iso, currentTarget, StringComparison.OrdinalIgnoreCase) &&
                lastSourceIso != "auto" &&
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
            var trimmedInput = (InputText ?? "").Trim();
            manualTargetForText = trimmedInput.Length > 0 ? trimmedInput : null;
            syncingLanguages = true;
            try { TargetText = value.DisplayName; }
            finally { syncingLanguages = false; }

            var currentSource = ResolveSource(settings.SourceLang);
            if (currentSource != "auto" &&
                string.Equals(value.Iso, currentSource, StringComparison.OrdinalIgnoreCase) &&
                lastTargetIso != "auto" &&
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
            SourceSelected = SourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, from, StringComparison.OrdinalIgnoreCase));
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
            TargetSelected = TargetLanguages.FirstOrDefault(l => string.Equals(l.Iso, to, StringComparison.OrdinalIgnoreCase));
            TargetText = LanguageNames.Label(to);
        }
        finally
        {
            syncingLanguages = false;
        }
    }

    string? ConcreteSourceIso() => ConcreteIso(SourceSelected, SourceText, SourceLanguages);

    string? ConcreteTargetIso() => ConcreteIso(TargetSelected, TargetText, TargetLanguages);

    static string? ConcreteIso(LangItem? selected, string? text, IReadOnlyList<LangItem> items)
    {
        if (selected is not null) return Languages.CanonicalIso(selected.Iso);
        return LanguageCatalog.Find(items, text) is { } match
            ? Languages.CanonicalIso(match.Iso)
            : null;
    }

    bool IsFavoriteIso(string? iso) =>
        iso is not null &&
        settings.FavoriteLanguages.Any(f => string.Equals(f, iso, StringComparison.OrdinalIgnoreCase));

    public bool CanFavoriteSource => ConcreteSourceIso() is not null;
    public bool IsSourceFavorite => IsFavoriteIso(ConcreteSourceIso());
    public MaterialIconKind SourceFavoriteIcon => IsSourceFavorite ? MaterialIconKind.Star : MaterialIconKind.StarOutline;
    public string SourceFavoriteTip => FavoriteTipFor(ConcreteSourceIso(), IsSourceFavorite);

    public bool CanFavoriteTarget => ConcreteTargetIso() is not null;
    public bool IsTargetFavorite => IsFavoriteIso(ConcreteTargetIso());
    public MaterialIconKind TargetFavoriteIcon => IsTargetFavorite ? MaterialIconKind.Star : MaterialIconKind.StarOutline;
    public string TargetFavoriteTip => FavoriteTipFor(ConcreteTargetIso(), IsTargetFavorite);

    static string FavoriteTipFor(string? iso, bool isFavorite)
    {
        if (iso is null) return Loc.T("VM_Translate_FavoriteLanguageTip");
        var name = LanguageNames.Label(iso);
        return isFavorite
            ? Loc.T("VM_Translate_RemoveFavoriteLanguageTip", name)
            : Loc.T("VM_Translate_AddFavoriteLanguageTip", name);
    }

    [RelayCommand(CanExecute = nameof(CanFavoriteSource))]
    void ToggleSourceFavorite() => ToggleFavoriteLanguage(ConcreteSourceIso());

    [RelayCommand(CanExecute = nameof(CanFavoriteTarget))]
    void ToggleTargetFavorite() => ToggleFavoriteLanguage(ConcreteTargetIso());

    [RelayCommand]
    void ToggleFavoriteIso(string? iso) => ToggleFavoriteLanguage(Languages.CanonicalIso(iso));

    void ToggleFavoriteLanguage(string? iso)
    {
        if (iso is null) return;
        var added = settingsService.ToggleFavoriteLanguage(iso, msg => statusSink.Error(msg), out var saveFailed);
        if (added is null || saveFailed) return;
        statusSink.Info(added.Value
            ? Loc.T("VM_Translate_AddedFavoriteLanguage", LanguageNames.Label(iso))
            : Loc.T("VM_Translate_RemovedFavoriteLanguage", LanguageNames.Label(iso)));
    }

    void OnFavoriteLanguagesChanged()
    {
        if (disposed) return;
        UiThread.PostOrRun(() =>
        {
            if (!disposed) RefreshLanguageCatalogs();
        });
    }

    public void RefreshLanguageCatalogs()
    {
        var hadSourceSelected = SourceSelected is not null;
        var prevSourceIso = SourceSelected?.Iso;
        var prevSourceText = SourceText;
        var hadTargetSelected = TargetSelected is not null;
        var prevTargetIso = TargetSelected?.Iso;
        var prevTargetText = TargetText;

        var snapshot = historyStore.SnapshotEntries();
        SourceLanguages = LanguageCatalog.Build(snapshot, includeAuto: true, settings.FavoriteLanguages);
        TargetLanguages = LanguageCatalog.Build(snapshot, includeAuto: false, settings.FavoriteLanguages);
        OnPropertyChanged(nameof(SourceLanguages));
        OnPropertyChanged(nameof(TargetLanguages));

        syncingLanguages = true;
        try
        {
            SourceSelected = hadSourceSelected && prevSourceIso is not null
                ? SourceLanguages.FirstOrDefault(l => string.Equals(l.Iso, prevSourceIso, StringComparison.OrdinalIgnoreCase))
                : null;
            SourceText = prevSourceText;
            TargetSelected = hadTargetSelected && prevTargetIso is not null
                ? TargetLanguages.FirstOrDefault(l => string.Equals(l.Iso, prevTargetIso, StringComparison.OrdinalIgnoreCase))
                : null;
            TargetText = prevTargetText;
        }
        finally
        {
            syncingLanguages = false;
        }

        NotifyFavoriteLanguagesChanged();
    }

    void NotifyFavoriteLanguagesChanged()
    {
        OnPropertyChanged(nameof(CanFavoriteSource));
        OnPropertyChanged(nameof(IsSourceFavorite));
        OnPropertyChanged(nameof(SourceFavoriteIcon));
        OnPropertyChanged(nameof(SourceFavoriteTip));
        OnPropertyChanged(nameof(CanFavoriteTarget));
        OnPropertyChanged(nameof(IsTargetFavorite));
        OnPropertyChanged(nameof(TargetFavoriteIcon));
        OnPropertyChanged(nameof(TargetFavoriteTip));
        ToggleSourceFavoriteCommand.NotifyCanExecuteChanged();
        ToggleTargetFavoriteCommand.NotifyCanExecuteChanged();
    }

    void OnLanguageInputChanged(bool markStale = true)
    {
        LanguageHint = "";
        LanguageHintIsWarn = false;
        SwapCommand.NotifyCanExecuteChanged();
        LockDetectedCommand.NotifyCanExecuteChanged();
        RefreshGlossary();
        NotifyFavoriteLanguagesChanged();
        if (markStale)
            UpdateStaleState("VM_Translate_StaleLanguagesChanged");
        RefreshSecretDetection();
    }

    /// <summary>Explains a typed language that matched nothing, instead of silently falling back.</summary>
    string LanguageHintFor()
    {
        var parts = new List<string>();
        if (UnknownLanguage(SourceText, SourceLanguages, SourceSelected) is { } source)
            parts.Add(Loc.T("VM_Translate_UnknownSourceLanguage", source));
        if (UnknownLanguage(TargetText, TargetLanguages, TargetSelected) is { } target)
            parts.Add(Loc.T("VM_Translate_UnknownTargetLanguage", target));
        return string.Join(" ", parts);
    }

    static string? UnknownLanguage(string? typed, IReadOnlyList<LangItem> items, LangItem? selected)
    {
        var text = typed?.Trim() ?? "";
        if (text.Length == 0 || selected is not null) return null;
        return LanguageCatalog.Find(items, text) is null ? text : null;
    }
}
