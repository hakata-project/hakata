using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

public sealed partial class SlotsViewModel
{
    /// <summary>One row of a provider dropdown; empty <see cref="Value"/> follows the first provider.</summary>
    public sealed record ProviderChoice(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public ObservableCollection<ProviderChoice> BasicProviders => Basic.Providers;
    public ObservableCollection<ProviderChoice> StandardProviders => Standard.Providers;
    public ObservableCollection<ProviderChoice> BestProviders => Best.Providers;
    public ObservableCollection<ProviderChoice> QuickTranslateProviders => QuickTranslate.Providers;
    public ObservableCollection<ProviderChoice> SpeechProviders => Speech.Providers;
    public ObservableCollection<ProviderChoice> SoundProviders => Sound.Providers;

    internal static T FindChoice<T>(ObservableCollection<T> choices, Func<T, bool> match) =>
        choices.FirstOrDefault(match) ?? choices[0];

    internal void RefreshSlotProviders()
    {
        var first = owner.Providers.Rows.FirstOrDefault();
        var defaultLabel = first is null
            ? Loc.T("SettingsVM_Slots_DefaultProvider")
            : Loc.T("SettingsVM_Slots_DefaultProviderNamed", first.Label);
        var baseChoices = new List<ProviderChoice>(owner.Providers.Rows.Count + 1) { new("", defaultLabel) };
        foreach (var row in owner.Providers.Rows)
            baseChoices.Add(new ProviderChoice(row.Label, row.Label));

        var qtRow = owner.Providers.Row(QuickTranslateFallbackSlot.Provider);
        var qtDefaultLabel = qtRow is null
            ? Loc.T("SettingsVM_Slots_DefaultProvider")
            : Loc.T("SettingsVM_Slots_DefaultProviderNamed", qtRow.Label);
        List<ProviderChoice> qtChoices;
        if (string.Equals(qtDefaultLabel, defaultLabel, StringComparison.Ordinal))
        {
            qtChoices = baseChoices;
        }
        else
        {
            qtChoices = new List<ProviderChoice>(owner.Providers.Rows.Count + 1) { new("", qtDefaultLabel) };
            foreach (var row in owner.Providers.Rows)
                qtChoices.Add(new ProviderChoice(row.Label, row.Label));
        }

        // without a model of their own, insights take both from the translation instead of the first provider
        List<ProviderChoice> insightsChoices = string.IsNullOrWhiteSpace(Insights.Model)
            ? [new("", Loc.T("SettingsVM_Slots_InsightsFallbackHint")), .. baseChoices.Skip(1)]
            : baseChoices;

        foreach (var slot in allSlots)
            slot.RefreshProviders(
                ReferenceEquals(slot, QuickTranslate) ? qtChoices
                : ReferenceEquals(slot, Insights) ? insightsChoices
                : baseChoices);
    }

    public ProviderChoice BasicProviderChoice { get => Basic.ProviderChoice; set => Basic.ProviderChoice = value; }
    public ProviderChoice StandardProviderChoice { get => Standard.ProviderChoice; set => Standard.ProviderChoice = value; }
    public ProviderChoice BestProviderChoice { get => Best.ProviderChoice; set => Best.ProviderChoice = value; }
    public ProviderChoice QuickTranslateProviderChoice { get => QuickTranslate.ProviderChoice; set => QuickTranslate.ProviderChoice = value; }
    public ProviderChoice SpeechProviderChoice { get => Speech.ProviderChoice; set => Speech.ProviderChoice = value; }
    public ProviderChoice SoundProviderChoice { get => Sound.ProviderChoice; set => Sound.ProviderChoice = value; }

    void RefreshProviderModels()
    {
        foreach (var slot in allSlots)
            slot.RefreshProviderModels();
    }

    /// <summary>The stashed published price for the tier route the dialog shows; Save applies it.</summary>
    internal bool HasPublishedPrices { get; private set; }
    internal double PublishedInput { get; private set; }
    internal double PublishedOutput { get; private set; }

    /// <summary>
    /// Reads the published price for the model the dialog's current tier route sends to into a
    /// dialog-local stash; <see cref="SettingsViewModel"/>.Save applies it, so Cancel leaves the
    /// live prices untouched.
    /// </summary>
    internal void ApplyPublishedPrices(bool reportStatus = true)
    {
        HasPublishedPrices = false;
        // the tier's own provider, not simply the first: prices belong to the model actually sent
        var (providerName, model) = settings.Tier switch
        {
            QualityTier.Basic => (Basic.Provider, Basic.Model),
            QualityTier.Best => (Best.Provider, Best.Model),
            _ => (Standard.Provider, Standard.Model),
        };
        var row = owner.Providers.Row(providerName);
        if (row is null) return;
        // the model the tier actually sends: the slot's own, else the row's default model
        var id = SlotRouting.SentModel(model, row.Model);
        if (CatalogApi.PublishedPriceFor(row.ChatCatalog, id) is not { } price)
        {
            if (reportStatus && !row.IsLocalEndpoint && row.ChatCatalog.Count > 0 &&
                !row.CatalogPublishesPrices && !row.HasManualPriceFor(id))
            {
                var pricingUrl = ProviderPresetCatalog.FindByBaseUrl(row.BaseUrl)?.PricingUrl;
                var message = !string.IsNullOrEmpty(pricingUrl)
                    ? Loc.T("SettingsVM_Slots_NoPublishedPricesUrl", row.Label, pricingUrl)
                    : Loc.T("SettingsVM_Slots_NoPublishedPrices", row.Label);
                owner.Providers.AppendStatus(" " + message);
            }
            return;
        }
        (PublishedInput, PublishedOutput, HasPublishedPrices) = (price.Input, price.Output, true);
        if (reportStatus)
            owner.Providers.AppendStatus(" " + Loc.T("SettingsVM_Slots_PricesFromListing", price.Input, price.Output));
    }

    /// <summary>Rebuilds the slot pickers from the fresh listings, then the slot labels.</summary>
    void RefreshSlotModels()
    {
        // the chat tiers share the chat ids, speech and sound have their own
        var chatIds = owner.Providers.Labels(owner.Providers.ChatIds).ToList();
        foreach (var slot in chatSlots)
            slot.RefreshModels(chatIds);
        Speech.RefreshModels(owner.Providers.Labels(owner.Providers.SpeechIds).ToList());
        Sound.RefreshModels(owner.Providers.Labels(owner.Providers.SoundIds).ToList());

        // nothing chosen yet: the first sound model that declares voices is the useful default
        var sound = owner.Providers.Row(Sound.Provider)?.SoundCatalog ?? Array.Empty<ModelListing>();
        if (string.IsNullOrWhiteSpace(Sound.Model) && sound.Count > 0)
            Sound.Model = (sound.FirstOrDefault(m => m.Voices is { Count: > 0 }) ?? sound[0]).Id;
        RaiseSlotTexts();
    }
}
