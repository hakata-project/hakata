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
    readonly SlotViewModel[] allSlots;
    readonly SlotViewModel[] chatSlots;

    internal SlotsViewModel(SettingsViewModel owner, AppSettings settings)
    {
        this.owner = owner;
        this.settings = settings;
        reasoningEffort = settings.ReasoningEffort;

        Basic = new SlotViewModel(this, owner, SlotViewModel.Kind.ChatTier, settings.BasicProvider, settings.BasicModel, settings.BasicEffort);
        Standard = new SlotViewModel(this, owner, SlotViewModel.Kind.ChatTier, settings.StandardProvider, settings.StandardModel, settings.StandardEffort);
        Best = new SlotViewModel(this, owner, SlotViewModel.Kind.ChatTier, settings.BestProvider, settings.BestModel, settings.BestEffort);
        QuickTranslate = new SlotViewModel(this, owner, SlotViewModel.Kind.QuickTranslate, settings.QuickTranslateProvider, settings.QuickTranslateModel, settings.QuickTranslateEffort);
        Insights = new SlotViewModel(this, owner, SlotViewModel.Kind.Insights, settings.InsightsProvider, settings.InsightsModel, settings.InsightsEffort);
        Speech = new SlotViewModel(this, owner, SlotViewModel.Kind.Speech, settings.SpeechProvider, settings.SpeechModel);
        Sound = new SlotViewModel(this, owner, SlotViewModel.Kind.Sound, settings.SoundProvider, settings.SoundModel);

        chatSlots = [Basic, Standard, Best, QuickTranslate, Insights];
        allSlots = [Basic, Standard, Best, QuickTranslate, Insights, Speech, Sound];

        WireSlot(Basic, "Basic", includeEffort: true);
        WireSlot(Standard, "Standard", includeEffort: true);
        WireSlot(Best, "Best", includeEffort: true);
        WireSlot(QuickTranslate, "QuickTranslate", includeEffort: true);
        WireSlot(Insights, "Insights", includeEffort: true);
        WireSlot(Speech, "Speech", includeEffort: false);
        WireSlot(Sound, "Sound", includeEffort: false);

        RefreshSlotProviders();
        RefreshProviderModels();
        RefreshEfforts(); // seeds the dropdowns: provider default first, then the stand-in vocabulary
        Loc.SubscribeWeak(this, static vm => vm.RefreshLocalized());
    }

    public SlotViewModel Basic { get; }
    public SlotViewModel Standard { get; }
    public SlotViewModel Best { get; }
    public SlotViewModel QuickTranslate { get; }
    public SlotViewModel Insights { get; }
    public SlotViewModel Speech { get; }
    public SlotViewModel Sound { get; }

    /// <summary>Chat tier slot that Quick Translate inherits when its dedicated provider/model is unset.</summary>
    internal SlotViewModel QuickTranslateFallbackSlot => owner.SelectedQuickTier.Value switch
    {
        QualityTier.Basic => Basic,
        QualityTier.Best => Best,
        _ => Standard,
    };

    internal void OnChatTierChanged(SlotViewModel tierSlot, bool isModel)
    {
        if (!isModel && ReferenceEquals(tierSlot, QuickTranslateFallbackSlot))
        {
            RefreshSlotProviders();
            QuickTranslate.RefreshProviderModels();
            QuickTranslate.RaiseTexts();
        }
    }

    internal void OnQuickTranslateFallbackChanged()
    {
        RefreshSlotProviders();
        QuickTranslate.RefreshProviderModels();
        RefreshEfforts();
        QuickTranslate.RaiseTexts();
    }

    void WireSlot(SlotViewModel slot, string prefix, bool includeEffort)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(SlotViewModel.Model)] = prefix + "Model",
            [nameof(SlotViewModel.Provider)] = prefix + "Provider",
            [nameof(SlotViewModel.ModelText)] = prefix + "ModelText",
            [nameof(SlotViewModel.ProviderChoice)] = prefix + "ProviderChoice",
            [nameof(SlotViewModel.ShowProvider)] = "Show" + prefix + "Provider",
        };
        if (includeEffort)
        {
            map[nameof(SlotViewModel.Effort)] = prefix + "Effort";
            map[nameof(SlotViewModel.EffortChoice)] = prefix + "EffortChoice";
            map[nameof(SlotViewModel.FallbackHint)] = prefix + "FallbackHint";
            map[nameof(SlotViewModel.RouteTip)] = prefix + "RouteTip";
        }
        slot.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && map.TryGetValue(name, out var target))
            {
                OnPropertyChanged(target);
                if (name == nameof(SlotViewModel.ShowProvider))
                    OnPropertyChanged(nameof(ShowModelsProviderHeader));
            }
        };
    }

    void RefreshLocalized()
    {
        RefreshSlotProviders();
        RaiseSlotTexts();
        EffortHint = Loc.T("SettingsVM_Slots_EffortHint");
        RefreshEffortLabels();
    }

    // ---- a slot: the provider and model one route sends, plus its reasoning effort ----
    public string? BasicModel { get => Basic.Model; set => Basic.Model = value; }
    public string? StandardModel { get => Standard.Model; set => Standard.Model = value; }
    public string? BestModel { get => Best.Model; set => Best.Model = value; }
    public string? QuickTranslateModel { get => QuickTranslate.Model; set => QuickTranslate.Model = value; }
    public string? InsightsModel { get => Insights.Model; set => Insights.Model = value; }
    public string? BasicProvider { get => Basic.Provider; set => Basic.Provider = value; }
    public string? StandardProvider { get => Standard.Provider; set => Standard.Provider = value; }
    public string? BestProvider { get => Best.Provider; set => Best.Provider = value; }
    public string? QuickTranslateProvider { get => QuickTranslate.Provider; set => QuickTranslate.Provider = value; }
    public string? InsightsProvider { get => Insights.Provider; set => Insights.Provider = value; }
    public string? SpeechProvider { get => Speech.Provider; set => Speech.Provider = value; }
    public string? SoundProvider { get => Sound.Provider; set => Sound.Provider = value; }
    public string? SpeechModel { get => Speech.Model; set => Speech.Model = value; }
    public string? SoundModel { get => Sound.Model; set => Sound.Model = value; }
    [ObservableProperty] private string? reasoningEffort;
    public string? BasicEffort { get => Basic.Effort; set => Basic.Effort = value; }
    public string? StandardEffort { get => Standard.Effort; set => Standard.Effort = value; }
    public string? BestEffort { get => Best.Effort; set => Best.Effort = value; }
    public string? QuickTranslateEffort { get => QuickTranslate.Effort; set => QuickTranslate.Effort = value; }
    public string? InsightsEffort { get => Insights.Effort; set => Insights.Effort = value; }
    [ObservableProperty] private string effortHint = "";

    /// <summary>
    /// One picker per slot, holding every provider's ids. An id that only one provider offers stays bare;
    /// an id two of them offer is written "provider · id". Picking one sets provider and model together.
    /// </summary>
    public BatchObservableCollection<string> BasicModels => Basic.Models;
    public BatchObservableCollection<string> StandardModels => Standard.Models;
    public BatchObservableCollection<string> BestModels => Best.Models;
    public BatchObservableCollection<string> QuickTranslateModels => QuickTranslate.Models;
    public BatchObservableCollection<string> SpeechModels => Speech.Models;
    public BatchObservableCollection<string> SoundModels => Sound.Models;

    /// <summary>Provider-scoped model lists used by the tier and speech pickers (always seeded locally even before /models loads).</summary>
    public BatchObservableCollection<string> BasicProviderModels => Basic.ProviderModels;
    public BatchObservableCollection<string> StandardProviderModels => Standard.ProviderModels;
    public BatchObservableCollection<string> BestProviderModels => Best.ProviderModels;
    public BatchObservableCollection<string> QuickTranslateProviderModels => QuickTranslate.ProviderModels;
    public BatchObservableCollection<string> SpeechProviderModels => Speech.ProviderModels;
    public BatchObservableCollection<string> SoundProviderModels => Sound.ProviderModels;

    // ---- callbacks from the providers tab ---------------------------------

    /// <summary>A row was added or removed: the pickers and effort lists read the list.</summary>
    internal void OnProvidersChanged()
    {
        RefreshSlotProviders();
        RefreshProviderModels();
        if (owner.Providers.HasLoadedAnyCatalog) RefreshSlotModels();
        ApplyPublishedPrices(reportStatus: false);
        RefreshEfforts();
        RaiseSlotTexts();
        owner.RefreshSoundVoices();
    }

    public bool ShowBasicProvider => Basic.ShowProvider;
    public bool ShowStandardProvider => Standard.ShowProvider;
    public bool ShowBestProvider => Best.ShowProvider;
    public bool ShowQuickTranslateProvider => QuickTranslate.ShowProvider;
    public bool ShowSpeechProvider => Speech.ShowProvider;
    public bool ShowSoundProvider => Sound.ShowProvider;
    public bool ShowModelsProviderHeader => ShowBasicProvider || ShowStandardProvider || ShowBestProvider;

    /// <summary>
    /// A row was renamed: the slots store names, not rows, so a rename has to carry them
    /// or they silently reroute.
    /// </summary>
    internal void OnProviderRenamed(string? oldName, string? newName)
    {
        var from = oldName?.Trim() ?? "";
        var to = newName?.Trim() ?? "";
        // Never rename from "" (which represents Default on every slot) or to "" (transient clear mid-edit).
        if (from.Length > 0 && to.Length > 0)
        {
            foreach (var slot in allSlots)
                slot.RenameProvider(from, to);
        }
        RefreshSlotProviders();
        RefreshProviderModels();
        RaiseSlotTexts();
    }

    /// <summary>A row was deleted: reset slots explicitly bound to it (and implicit default slots when primary is removed) so stale models don't leak to another provider.</summary>
    internal void OnProviderRemoved(string? removedName, bool wasPrimary = false)
    {
        var removed = removedName?.Trim() ?? "";
        if (removed.Length == 0 && !wasPrimary) return;
        foreach (var slot in allSlots)
            slot.ClearIfProvider(removed, clearImplicitDefault: wasPrimary);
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

    void RaiseSlotTexts()
    {
        foreach (var slot in allSlots) slot.RaiseTexts();
        OnPropertyChanged(nameof(FallbackModelHint));
    }

    public string BasicModelText { get => Basic.ModelText; set => Basic.ModelText = value; }
    public string StandardModelText { get => Standard.ModelText; set => Standard.ModelText = value; }
    public string BestModelText { get => Best.ModelText; set => Best.ModelText = value; }
    public string QuickTranslateModelText { get => QuickTranslate.ModelText; set => QuickTranslate.ModelText = value; }
    public string SpeechModelText { get => Speech.ModelText; set => Speech.ModelText = value; }
    public string SoundModelText { get => Sound.ModelText; set => Sound.ModelText = value; }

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

    public string BasicFallbackHint => Basic.FallbackHint;
    public string StandardFallbackHint => Standard.FallbackHint;
    public string BestFallbackHint => Best.FallbackHint;
    public string QuickTranslateFallbackHint => QuickTranslate.FallbackHint;

    public string BasicRouteTip => Basic.RouteTip;
    public string StandardRouteTip => Standard.RouteTip;
    public string BestRouteTip => Best.RouteTip;
    public string QuickTranslateRouteTip => QuickTranslate.RouteTip;
}
