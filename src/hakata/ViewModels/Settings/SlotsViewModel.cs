using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The models tab: the per-slot routing (provider and model per tier, speech, sound) and the reasoning
/// efforts. The provider list lives in <see cref="ProvidersViewModel"/>; the dialog, speech fields and
/// saving stay with <see cref="SettingsViewModel"/>, reached through the owner.
/// </summary>
public sealed partial class SlotsViewModel : Observable
{
    readonly SettingsViewModel owner;
    readonly AppSettings settings;

    internal SlotsViewModel(SettingsViewModel owner, AppSettings settings)
    {
        this.owner = owner;
        this.settings = settings;
        basicModel = settings.BasicModel;
        standardModel = settings.StandardModel;
        bestModel = settings.BestModel;
        quickTranslateModel = settings.QuickTranslateModel;
        basicProvider = settings.BasicProvider;
        standardProvider = settings.StandardProvider;
        bestProvider = settings.BestProvider;
        quickTranslateProvider = settings.QuickTranslateProvider;
        speechProvider = settings.SpeechProvider;
        soundProvider = settings.SoundProvider;
        speechModel = settings.SpeechModel;
        soundModel = settings.SoundModel;
        reasoningEffort = settings.ReasoningEffort;
        basicEffort = settings.BasicEffort;
        standardEffort = settings.StandardEffort;
        bestEffort = settings.BestEffort;
        quickTranslateEffort = settings.QuickTranslateEffort;
        RefreshSlotProviders();
        RefreshProviderModels();
        RefreshEfforts(); // seeds the dropdowns: provider default first, then the stand-in vocabulary
        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
    }

    void RefreshLocalized()
    {
        RefreshSlotProviders();
        RaiseSlotTexts();
        EffortHint = Loc.T("SettingsVM_Slots_EffortHint");
        RefreshEffortLabels();
    }

    // ---- a slot: the provider and model one route sends, plus its reasoning effort ----
    [ObservableProperty] private string? basicModel;
    [ObservableProperty] private string? standardModel;
    [ObservableProperty] private string? bestModel;
    [ObservableProperty] private string? quickTranslateModel;
    [ObservableProperty] private string? basicProvider;
    [ObservableProperty] private string? standardProvider;
    [ObservableProperty] private string? bestProvider;
    [ObservableProperty] private string? quickTranslateProvider;
    [ObservableProperty] private string? speechProvider;
    [ObservableProperty] private string? soundProvider;
    [ObservableProperty] private string? speechModel;
    [ObservableProperty] private string? soundModel;
    [ObservableProperty] private string? reasoningEffort;
    [ObservableProperty] private string? basicEffort;
    [ObservableProperty] private string? standardEffort;
    [ObservableProperty] private string? bestEffort;
    [ObservableProperty] private string? quickTranslateEffort;
    [ObservableProperty] private string effortHint = "";

    /// <summary>
    /// One picker per slot, holding every provider's ids. An id that only one provider offers stays bare;
    /// an id two of them offer is written "provider · id". Picking one sets provider and model together.
    /// </summary>
    public BatchObservableCollection<string> BasicModels { get; } = [];
    public BatchObservableCollection<string> StandardModels { get; } = [];
    public BatchObservableCollection<string> BestModels { get; } = [];
    public BatchObservableCollection<string> QuickTranslateModels { get; } = [];
    public BatchObservableCollection<string> SpeechModels { get; } = [];
    public BatchObservableCollection<string> SoundModels { get; } = [];

    /// <summary>Provider-scoped model lists used by the tier and speech pickers (always seeded locally even before /models loads).</summary>
    public BatchObservableCollection<string> BasicProviderModels { get; } = [];
    public BatchObservableCollection<string> StandardProviderModels { get; } = [];
    public BatchObservableCollection<string> BestProviderModels { get; } = [];
    public BatchObservableCollection<string> QuickTranslateProviderModels { get; } = [];
    public BatchObservableCollection<string> SpeechProviderModels { get; } = [];
    public BatchObservableCollection<string> SoundProviderModels { get; } = [];

    // ---- callbacks from the providers tab ---------------------------------

    /// <summary>A row was added or removed: the pickers and effort lists read the list.</summary>
    internal void OnProvidersChanged()
    {
        RefreshSlotProviders();
        RefreshProviderModels();
        if (owner.Providers.HasLoadedAnyCatalog) RefreshSlotModels();
        RefreshEfforts();
        RaiseSlotTexts();
        owner.RefreshSoundVoices();
    }

    /// <summary>
    /// A row was renamed: the slots store names, not rows, so a rename has to carry them
    /// or they silently reroute.
    /// </summary>
    internal void OnProviderRenamed(string? oldName, string? newName)
    {
        if (oldName is not null)
        {
            var from = oldName.Trim();
            var to = newName?.Trim() ?? "";
            if (ProviderConfig.SameName(BasicProvider, from)) BasicProvider = to;
            if (ProviderConfig.SameName(StandardProvider, from)) StandardProvider = to;
            if (ProviderConfig.SameName(BestProvider, from)) BestProvider = to;
            if (ProviderConfig.SameName(QuickTranslateProvider, from)) QuickTranslateProvider = to;
            if (ProviderConfig.SameName(SpeechProvider, from)) SpeechProvider = to;
            if (ProviderConfig.SameName(SoundProvider, from)) SoundProvider = to;
        }
        RefreshSlotProviders();
        RefreshProviderModels();
        RaiseSlotTexts();
    }

    /// <summary>A row's default model changed: the efforts and prices read the model a slot sends to.</summary>
    internal void OnDefaultModelChanged()
    {
        RefreshProviderModels();
        RefreshEfforts();
        ApplyPublishedPrices(reportStatus: false);
        RaiseSlotTexts(); // the tier placeholder reads the provider's default model
    }

    /// <summary>The listings answered: rebuild the slot pickers, then prices and efforts.</summary>
    internal void OnCatalogsLoaded(bool reportStatus = true)
    {
        RefreshSlotProviders();
        RefreshSlotModels();
        RefreshProviderModels();
        ApplyPublishedPrices(reportStatus); // appends its note after the status, so the cost chip in the main window is explained
        RefreshEfforts();
    }

    /// <summary>A row's extra-models line changed: the pickers widen, the slot labels follow.</summary>
    internal void OnExtraModelsChanged()
    {
        RefreshSlotModels();
        RefreshProviderModels();
        RaiseSlotTexts();
    }

    // ---- slot fields -----------------------------------------------------

    /// <summary>What a slot shows: the id alone when one provider offers it, "provider · id" when several do.</summary>
    string SlotText(string? provider, string? model, Func<ProviderRow, IReadOnlyList<string>> kind) =>
        SlotRouting.FormatSlotText(provider, model,
            model?.Trim() is { Length: > 0 } id && !string.IsNullOrWhiteSpace(provider)
                ? owner.Providers.Holders(kind, id)
                : 0);

    /// <summary>
    /// Reads a slot field back into a provider and a model. "provider · id" routes to that provider, a listed
    /// id goes to the provider that lists it (the slot's own one wins a tie), and an id no listing has stays
    /// on the provider the slot already had, so a hand-typed id is never rerouted by accident.
    /// </summary>
    (string Provider, string Model) Split(string? currentProvider, string? text, Func<ProviderRow, IReadOnlyList<string>> kind) =>
        SlotRouting.SplitSlotText(
            currentProvider,
            text,
            owner.Providers.Rows.Select(r => (r.Label, Models: kind(r))).ToList());

    void RaiseSlotTexts() => Notify(nameof(BasicModelText), nameof(StandardModelText), nameof(BestModelText),
        nameof(QuickTranslateModelText), nameof(SpeechModelText), nameof(SoundModelText), nameof(FallbackModelHint),
        nameof(BasicFallbackHint), nameof(StandardFallbackHint), nameof(BestFallbackHint), nameof(QuickTranslateFallbackHint),
        nameof(BasicRouteTip), nameof(StandardRouteTip), nameof(BestRouteTip), nameof(QuickTranslateRouteTip));

    /// <summary>Keys the slots; chat tiers and Quick Translate share the chat ids, speech and sound have their own.</summary>
    enum SlotTier { Basic, Standard, Best, QuickTranslate, Speech, Sound }

    string Text(SlotTier tier) => tier switch
    {
        SlotTier.Basic => SlotText(BasicProvider, BasicModel, owner.Providers.ChatIds),
        SlotTier.Standard => SlotText(StandardProvider, StandardModel, owner.Providers.ChatIds),
        SlotTier.Best => SlotText(BestProvider, BestModel, owner.Providers.ChatIds),
        SlotTier.QuickTranslate => SlotText(QuickTranslateProvider, QuickTranslateModel, owner.Providers.ChatIds),
        SlotTier.Speech => SlotText(SpeechProvider, SpeechModel, owner.Providers.SpeechIds),
        _ => SlotText(SoundProvider, SoundModel, owner.Providers.SoundIds),
    };

    /// <summary>Reads the edited text back into the tier's provider and model, in that order, exactly as the per-tier setters did.</summary>
    void SetText(SlotTier tier, string? value)
    {
        var (provider, model) = Split(ProviderOf(tier), value, KindOf(tier));
        switch (tier)
        {
            case SlotTier.Basic: (BasicProvider, BasicModel) = (provider, model); break;
            case SlotTier.Standard: (StandardProvider, StandardModel) = (provider, model); break;
            case SlotTier.Best: (BestProvider, BestModel) = (provider, model); break;
            case SlotTier.QuickTranslate: (QuickTranslateProvider, QuickTranslateModel) = (provider, model); break;
            case SlotTier.Speech: (SpeechProvider, SpeechModel) = (provider, model); break;
            default: (SoundProvider, SoundModel) = (provider, model); break;
        }
    }

    string? ProviderOf(SlotTier tier) => tier switch
    {
        SlotTier.Basic => BasicProvider,
        SlotTier.Standard => StandardProvider,
        SlotTier.Best => BestProvider,
        SlotTier.QuickTranslate => QuickTranslateProvider,
        SlotTier.Speech => SpeechProvider,
        _ => SoundProvider,
    };

    Func<ProviderRow, IReadOnlyList<string>> KindOf(SlotTier tier) => tier switch
    {
        SlotTier.Speech => owner.Providers.SpeechIds,
        SlotTier.Sound => owner.Providers.SoundIds,
        _ => owner.Providers.ChatIds,
    };

    public string BasicModelText { get => Text(SlotTier.Basic); set => SetText(SlotTier.Basic, value); }
    public string StandardModelText { get => Text(SlotTier.Standard); set => SetText(SlotTier.Standard, value); }
    public string BestModelText { get => Text(SlotTier.Best); set => SetText(SlotTier.Best, value); }
    public string QuickTranslateModelText { get => Text(SlotTier.QuickTranslate); set => SetText(SlotTier.QuickTranslate, value); }
    public string SpeechModelText { get => Text(SlotTier.Speech); set => SetText(SlotTier.Speech, value); }
    public string SoundModelText { get => Text(SlotTier.Sound); set => SetText(SlotTier.Sound, value); }

    /// <summary>Greyed text of an empty tier field: one placeholder for all three boxes, the first provider's default model.</summary>
    public string FallbackModelHint
    {
        get
        {
            var row = owner.Providers.Rows.FirstOrDefault();
            if (row is null) return Loc.T("SettingsVM_Slots_NoProviderYet");
            return row.Model?.Trim() is { Length: > 0 } model
                ? ProvidersViewModel.Label(row.Label, model)
                : Loc.T("SettingsVM_Slots_NoModelSet");
        }
    }

    /// <summary>Placeholder for a single tier's model box: names that tier's resolved provider default.</summary>
    string TierFallbackHint(string? providerName)
    {
        var row = owner.Providers.Row(providerName);
        if (row is null) return Loc.T("SettingsVM_Slots_NoProviderYet");
        return row.Model?.Trim() is { Length: > 0 } model
            ? Loc.T("SettingsVM_Slots_DefaultModelHint", model)
            : Loc.T("SettingsVM_Slots_NoDefaultModelSet");
    }

    string TierRouteTip(string? providerName, string? model)
    {
        var row = owner.Providers.Row(providerName);
        if (row is null) return Loc.T("SettingsVM_Slots_AddProviderFirst");
        var effective = SentModel(model, row).Trim();
        return effective.Length > 0
            ? Loc.T("SettingsVM_Slots_SendsToModel", row.Label, effective)
            : Loc.T("SettingsVM_Slots_SendsToNoModel", row.Label);
    }

    public string BasicFallbackHint => TierFallbackHint(BasicProvider);
    public string StandardFallbackHint => TierFallbackHint(StandardProvider);
    public string BestFallbackHint => TierFallbackHint(BestProvider);
    public string QuickTranslateFallbackHint => !string.IsNullOrWhiteSpace(QuickTranslateProvider)
        ? TierFallbackHint(QuickTranslateProvider)
        : Loc.T("SettingsVM_Slots_QuickFallbackHint");

    public string BasicRouteTip => TierRouteTip(BasicProvider, BasicModel);
    public string StandardRouteTip => TierRouteTip(StandardProvider, StandardModel);
    public string BestRouteTip => TierRouteTip(BestProvider, BestModel);
    public string QuickTranslateRouteTip =>
        !string.IsNullOrWhiteSpace(QuickTranslateProvider) || !string.IsNullOrWhiteSpace(QuickTranslateModel)
            ? TierRouteTip(QuickTranslateProvider, QuickTranslateModel)
            : Loc.T("SettingsVM_Slots_QuickFallbackTip");

    // a slot that moved to another provider shows it in the label and, for speech, in the URL hint;
    // the efforts follow too, so a tier never keeps offering what the old provider published - and
    // switching the speech or sound model switches the voices it declares
    void OnSlotChanged(SlotTier tier, bool isModel)
    {
        OnPropertyChanged(tier switch
        {
            SlotTier.Basic => nameof(BasicModelText),
            SlotTier.Standard => nameof(StandardModelText),
            SlotTier.Best => nameof(BestModelText),
            SlotTier.QuickTranslate => nameof(QuickTranslateModelText),
            SlotTier.Speech => nameof(SpeechModelText),
            _ => nameof(SoundModelText),
        });
        if (!isModel)
        {
            RefreshProviderModels();
            RaiseProviderChoices();
        }
        switch (tier)
        {
            case SlotTier.Basic or SlotTier.Standard or SlotTier.Best or SlotTier.QuickTranslate:
                RefreshEfforts();
                Notify(nameof(BasicFallbackHint), nameof(StandardFallbackHint), nameof(BestFallbackHint), nameof(QuickTranslateFallbackHint),
                    nameof(BasicRouteTip), nameof(StandardRouteTip), nameof(BestRouteTip), nameof(QuickTranslateRouteTip));
                break;
            case SlotTier.Speech:
                if (!isModel) owner.OnSpeechProviderChanged();
                break;
            default: // Sound
                if (!isModel) owner.OnSoundProviderChanged();
                owner.RefreshSoundVoices();
                break;
        }
    }

    partial void OnBasicModelChanged(string? value) => OnSlotChanged(SlotTier.Basic, isModel: true);
    partial void OnStandardModelChanged(string? value) => OnSlotChanged(SlotTier.Standard, isModel: true);
    partial void OnBestModelChanged(string? value) => OnSlotChanged(SlotTier.Best, isModel: true);
    partial void OnQuickTranslateModelChanged(string? value) => OnSlotChanged(SlotTier.QuickTranslate, isModel: true);
    partial void OnSpeechModelChanged(string? value) => OnSlotChanged(SlotTier.Speech, isModel: true);
    partial void OnSoundModelChanged(string? value) => OnSlotChanged(SlotTier.Sound, isModel: true);
    partial void OnBasicProviderChanged(string? value) => OnSlotChanged(SlotTier.Basic, isModel: false);
    partial void OnStandardProviderChanged(string? value) => OnSlotChanged(SlotTier.Standard, isModel: false);
    partial void OnBestProviderChanged(string? value) => OnSlotChanged(SlotTier.Best, isModel: false);
    partial void OnQuickTranslateProviderChanged(string? value) => OnSlotChanged(SlotTier.QuickTranslate, isModel: false);
    partial void OnSpeechProviderChanged(string? value) => OnSlotChanged(SlotTier.Speech, isModel: false);
    partial void OnSoundProviderChanged(string? value) => OnSlotChanged(SlotTier.Sound, isModel: false);
}
