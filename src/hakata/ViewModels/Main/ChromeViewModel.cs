using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>The chrome around the translation run: quality tier, panels, theme, and the tone options.
/// Owned by <see cref="TranslateViewModel"/>; the parent is reached through the owner callbacks.</summary>
public sealed partial class ChromeViewModel : Observable
{
    readonly SettingsService settingsService;
    readonly Action<string> setStatus;
    readonly Action refreshProvider;
    readonly IThemeApplier? themeApplier;
    readonly Func<bool>? isOverridden;
    readonly Action? onTierSelected;

    AppSettings settings => settingsService.Settings;

    /// <summary>Raised only when one of the five option values really changed - a preset apply writes the
    /// settings directly and must not look like a hand edit (or the preset would instantly read modified).</summary>
    public event Action? OptionsEdited;

    QualityTier tier;

    public ChromeViewModel(SettingsService settingsService, Action<string> setStatus, Action refreshProviderLabel,
        IThemeApplier? themeApplier = null, Func<bool>? isOverridden = null, Action? onTierSelected = null)
    {
        this.settingsService = settingsService;
        this.setStatus = setStatus;
        this.refreshProvider = refreshProviderLabel;
        this.themeApplier = themeApplier;
        this.isOverridden = isOverridden;
        this.onTierSelected = onTierSelected;
        tier = settings.Tier;
        optionsVisible = settings.OptionsVisible;
        sidebarVisible = settings.SidebarVisible;
        sidebarWidth = settings.SidebarWidth;
        themeApplier?.Apply(settings.Theme);
        themeIcon = ThemeIconFor(settings.Theme);

        Loc.BindProperties(this, nameof(SettingsTip));
    }

    public QualityTier Tier
    {
        get => tier;
        private set
        {
            if (!SetProperty(ref tier, value)) return;
            Persist(s => s.Tier = value);
        }
    }

    bool HasOverride => isOverridden?.Invoke() == true;

    public bool IsBasicTier => !HasOverride && tier == QualityTier.Basic;
    public bool IsStandardTier => !HasOverride && tier == QualityTier.Standard;
    public bool IsBestTier => !HasOverride && tier == QualityTier.Best;

    [RelayCommand] void SelectBasicTier() => SelectTier(QualityTier.Basic);
    [RelayCommand] void SelectStandardTier() => SelectTier(QualityTier.Standard);
    [RelayCommand] void SelectBestTier() => SelectTier(QualityTier.Best);

    internal void NotifyTierSelection()
    {
        OnPropertyChanged(nameof(IsBasicTier));
        OnPropertyChanged(nameof(IsStandardTier));
        OnPropertyChanged(nameof(IsBestTier));
    }

    void SelectTier(QualityTier value)
    {
        onTierSelected?.Invoke();
        Tier = value;
        // A toggle button writes IsChecked locally when clicked, so republish even if the tier did not change.
        NotifyTierSelection();
        refreshProvider(); // the label names the model the tier will actually send
    }

    [RelayCommand]
    void ToggleSidebar() => SidebarVisible = !SidebarVisible;

    partial void OnSidebarVisibleChanged(bool value) => Persist(s => s.SidebarVisible = value);

    // saved when the window closes: this fires on every frame of a splitter drag
    partial void OnSidebarWidthChanged(double value) => settings.SidebarWidth = value;

    partial void OnOptionsVisibleChanged(bool value) => Persist(s => s.OptionsVisible = value);

    // live chrome state is saved as it changes; a locked file reports instead of killing the toggle
    void Persist(Action<AppSettings> apply) =>
        settingsService.TryMutate(apply, Loc.T("VM_Chrome_CouldNotSaveSettings"), setStatus);

    public ThemeMode Theme => settings.Theme;

    [RelayCommand]
    void ToggleTheme()
    {
        var next = NextTheme(settings.Theme);
        Persist(s => s.Theme = next);
        SyncTheme();
    }

    /// <summary>Re-applies the stored theme and refreshes the header icon (e.g. after Settings → Display changed it).</summary>
    public void SyncTheme()
    {
        themeApplier?.Apply(settings.Theme);
        ThemeIcon = ThemeIconFor(settings.Theme);
        OnPropertyChanged(nameof(Theme));
    }

    static ThemeMode NextTheme(ThemeMode theme) => theme switch
    {
        ThemeMode.Light => ThemeMode.Dark,
        ThemeMode.Dark => ThemeMode.System,
        _ => ThemeMode.Light,
    };

    static MaterialIconKind ThemeIconFor(ThemeMode theme) => theme switch
    {
        ThemeMode.Dark => MaterialIconKind.WhiteBalanceSunny,
        ThemeMode.System => MaterialIconKind.BrightnessAuto,
        _ => MaterialIconKind.WeatherNight,
    };

    // Options persist as they change: the index in the combo box is the enum value. A no-op write
    // raises nothing, so re-setting the current value cannot mark the selected preset modified.
    public static IReadOnlyList<LocChoice> GenderChoices { get; } =
    [
        new("Options_Gender_Unspecified"),
        new("Options_Gender_Male"),
        new("Options_Gender_Female"),
    ];

    void SetOption(bool unchanged, int value, Action<AppSettings> apply)
    {
        if (value < 0 || unchanged) return;
        Persist(apply);
        OptionsEdited?.Invoke();
    }

    void ApplyToneIndex(string index, Action<int> set, string propertyName)
    {
        if (int.TryParse(index, out var i)) set(i);
        OnPropertyChanged(propertyName);
    }

    public int FormalityIndex
    {
        get => (int)settings.Options.Formality;
        set => SetOption(settings.Options.Formality == (Formality)value, value, s => s.Options.Formality = (Formality)value);
    }

    public int ComplexityIndex
    {
        get => (int)settings.Options.Complexity;
        set => SetOption(settings.Options.Complexity == (Complexity)value, value, s => s.Options.Complexity = (Complexity)value);
    }

    public int StyleIndex
    {
        get => (int)settings.Options.Style;
        set => SetOption(settings.Options.Style == (Style)value, value, s => s.Options.Style = (Style)value);
    }

    // The tone options are three pills each, so the index is set by command and the pills re-read it.
    [RelayCommand]
    void SetFormality(string index) => ApplyToneIndex(index, i => FormalityIndex = i, nameof(FormalityIndex));

    [RelayCommand]
    void SetComplexity(string index) => ApplyToneIndex(index, i => ComplexityIndex = i, nameof(ComplexityIndex));

    [RelayCommand]
    void SetStyle(string index) => ApplyToneIndex(index, i => StyleIndex = i, nameof(StyleIndex));

    public bool IsSpeakerUnspecified => SpeakerIndex == 0;
    public bool IsAddresseeUnspecified => AddresseeIndex == 0;

    public int SpeakerIndex
    {
        get => (int)settings.Options.SpeakerGender;
        set
        {
            var previous = (int)settings.Options.SpeakerGender;
            SetOption(previous == value, value, s => s.Options.SpeakerGender = (Gender)value);
            if (value >= 0 && previous != value)
            {
                OnPropertyChanged(nameof(SpeakerIndex));
                OnPropertyChanged(nameof(IsSpeakerUnspecified));
            }
        }
    }

    public int AddresseeIndex
    {
        get => (int)settings.Options.AddresseeGender;
        set
        {
            var previous = (int)settings.Options.AddresseeGender;
            SetOption(previous == value, value, s => s.Options.AddresseeGender = (Gender)value);
            if (value >= 0 && previous != value)
            {
                OnPropertyChanged(nameof(AddresseeIndex));
                OnPropertyChanged(nameof(IsAddresseeUnspecified));
            }
        }
    }

    /// <summary>Resets all tone and audience options back to their defaults without firing per-option edits.</summary>
    internal bool ResetOptions()
    {
        var o = settings.Options;
        if (o.Formality == Formality.Default &&
            o.Complexity == Complexity.Standard &&
            o.Style == Style.Natural &&
            o.SpeakerGender == Gender.Unknown &&
            o.AddresseeGender == Gender.Unknown)
            return false;

        Persist(s =>
        {
            s.Options.Formality = Formality.Default;
            s.Options.Complexity = Complexity.Standard;
            s.Options.Style = Style.Natural;
            s.Options.SpeakerGender = Gender.Unknown;
            s.Options.AddresseeGender = Gender.Unknown;
        });
        RefreshOptions();
        return true;
    }

    /// <summary>Republishes the five option indices so the combos repaint after a preset applied them.</summary>
    internal void RefreshOptions()
    {
        OnPropertyChanged(nameof(FormalityIndex));
        OnPropertyChanged(nameof(ComplexityIndex));
        OnPropertyChanged(nameof(StyleIndex));
        OnPropertyChanged(nameof(SpeakerIndex));
        OnPropertyChanged(nameof(AddresseeIndex));
        OnPropertyChanged(nameof(IsSpeakerUnspecified));
        OnPropertyChanged(nameof(IsAddresseeUnspecified));
    }

    [ObservableProperty] private bool optionsVisible;
    [ObservableProperty] private bool sidebarVisible;
    [ObservableProperty] private double sidebarWidth;
    [ObservableProperty] private MaterialIconKind themeIcon;

    /// <summary>The release a background check found, as "1.3.0"; empty when this build is current.
    /// The header button is the only surface - a startup check must not open a window.</summary>
    [ObservableProperty] private string availableUpdate = "";

    public bool HasUpdate => AvailableUpdate.Length > 0;
    public MaterialIconKind SettingsIcon => HasUpdate ? MaterialIconKind.Update : MaterialIconKind.Cog;

    public string SettingsTip => HasUpdate
        ? Loc.T("VM_Chrome_SettingsTipUpdate", AvailableUpdate)
        : Loc.T("VM_Chrome_SettingsTipDefault");

    partial void OnAvailableUpdateChanged(string value)
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(SettingsIcon));
        OnPropertyChanged(nameof(SettingsTip));
    }

    /// <summary>A background check found a newer release: light the settings button.</summary>
    internal void ShowUpdate(string tag) => AvailableUpdate = tag;
}
