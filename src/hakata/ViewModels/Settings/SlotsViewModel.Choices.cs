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

    public ObservableCollection<ProviderChoice> BasicProviders { get; } = [];
    public ObservableCollection<ProviderChoice> StandardProviders { get; } = [];
    public ObservableCollection<ProviderChoice> BestProviders { get; } = [];
    public ObservableCollection<ProviderChoice> QuickTranslateProviders { get; } = [];
    public ObservableCollection<ProviderChoice> SpeechProviders { get; } = [];
    public ObservableCollection<ProviderChoice> SoundProviders { get; } = [];

    static T FindChoice<T>(ObservableCollection<T> choices, Func<T, bool> match) =>
        choices.FirstOrDefault(match) ?? choices[0];

    void FillProviders(ObservableCollection<ProviderChoice> target, string? stored)
    {
        var first = owner.Providers.Rows.FirstOrDefault();
        var defaultLabel = first is null
            ? Loc.T("SettingsVM_Slots_DefaultProvider")
            : Loc.T("SettingsVM_Slots_DefaultProviderNamed", first.Label);
        var wanted = new List<ProviderChoice> { new("", defaultLabel) };
        foreach (var row in owner.Providers.Rows)
            wanted.Add(new ProviderChoice(row.Label, row.Label));
        var name = stored?.Trim() ?? "";
        if (name.Length > 0 && !wanted.Any(p => ProviderConfig.SameName(p.Value, name)))
            wanted.Add(new ProviderChoice(name, Loc.T("SettingsVM_Slots_MissingProvider", name)));

        CollectionSync.ReplaceIfChanged(target, wanted);
    }

    void RefreshSlotProviders()
    {
        FillProviders(BasicProviders, BasicProvider);
        FillProviders(StandardProviders, StandardProvider);
        FillProviders(BestProviders, BestProvider);
        FillProviders(QuickTranslateProviders, QuickTranslateProvider);
        FillProviders(SpeechProviders, SpeechProvider);
        FillProviders(SoundProviders, SoundProvider);
        RaiseProviderChoices();
    }

    void RaiseProviderChoices() => Notify(
        nameof(BasicProviderChoice), nameof(StandardProviderChoice), nameof(BestProviderChoice),
        nameof(QuickTranslateProviderChoice), nameof(SpeechProviderChoice), nameof(SoundProviderChoice));

    static ProviderChoice FindProvider(ObservableCollection<ProviderChoice> choices, string? value)
    {
        var wanted = value?.Trim() ?? "";
        return FindChoice(choices, c => ProviderConfig.SameName(c.Value, wanted));
    }

    public ProviderChoice BasicProviderChoice
    {
        get => FindProvider(BasicProviders, BasicProvider);
        set { if (value is not null) BasicProvider = value.Value; }
    }

    public ProviderChoice StandardProviderChoice
    {
        get => FindProvider(StandardProviders, StandardProvider);
        set { if (value is not null) StandardProvider = value.Value; }
    }

    public ProviderChoice BestProviderChoice
    {
        get => FindProvider(BestProviders, BestProvider);
        set { if (value is not null) BestProvider = value.Value; }
    }

    public ProviderChoice QuickTranslateProviderChoice
    {
        get => FindProvider(QuickTranslateProviders, QuickTranslateProvider);
        set { if (value is not null) QuickTranslateProvider = value.Value; }
    }

    public ProviderChoice SpeechProviderChoice
    {
        get => FindProvider(SpeechProviders, SpeechProvider);
        set { if (value is not null) SpeechProvider = value.Value; }
    }

    public ProviderChoice SoundProviderChoice
    {
        get => FindProvider(SoundProviders, SoundProvider);
        set { if (value is not null) SoundProvider = value.Value; }
    }

    void RefreshProviderModels()
    {
        ProvidersViewModel.Fill(BasicProviderModels, ChatModelsFor(BasicProvider));
        ProvidersViewModel.Fill(StandardProviderModels, ChatModelsFor(StandardProvider));
        ProvidersViewModel.Fill(BestProviderModels, ChatModelsFor(BestProvider));
        ProvidersViewModel.Fill(QuickTranslateProviderModels, ChatModelsFor(QuickTranslateProvider));
        ProvidersViewModel.Fill(SpeechProviderModels, SpeechModelsFor(SpeechProvider));
        ProvidersViewModel.Fill(SoundProviderModels, SoundModelsFor(SoundProvider));
    }

    List<string> ChatModelsFor(string? providerName)
    {
        var row = owner.Providers.Row(providerName);
        if (row is null) return [];
        return ProviderRow.ParseIds(new[] { row.Model }.Concat(row.AllChatIds));
    }

    List<string> SpeechModelsFor(string? providerName)
    {
        var row = owner.Providers.Row(providerName);
        return row is not null ? ProviderRow.ParseIds(owner.Providers.SpeechIds(row)) : [];
    }

    List<string> SoundModelsFor(string? providerName)
    {
        var row = owner.Providers.Row(providerName);
        return row is not null ? owner.Providers.SoundIds(row).ToList() : [];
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
    void ApplyPublishedPrices(bool reportStatus = true)
    {
        HasPublishedPrices = false;
        // the tier's own provider, not simply the first: prices belong to the model actually sent
        var (providerName, model) = settings.Tier switch
        {
            QualityTier.Basic => (BasicProvider, BasicModel),
            QualityTier.Best => (BestProvider, BestModel),
            _ => (StandardProvider, StandardModel),
        };
        var row = owner.Providers.Row(providerName);
        if (row is null) return;
        // the model the tier actually sends: the slot's own, else the row's default model
        var id = SentModel(model, row);
        if (CatalogApi.PublishedPriceFor(row.ChatCatalog, id) is not { } price) return;
        (PublishedInput, PublishedOutput, HasPublishedPrices) = (price.Input, price.Output, true);
        if (reportStatus)
            owner.Providers.AppendStatus(" " + Loc.T("SettingsVM_Slots_PricesFromListing", price.Input, price.Output));
    }

    /// <summary>Rebuilds the slot pickers from the fresh listings, then the slot labels.</summary>
    void RefreshSlotModels()
    {
        // the three chat tiers share the chat ids, speech and sound have their own
        var chatIds = owner.Providers.Labels(owner.Providers.ChatIds).ToList();
        foreach (var picker in new[] { BasicModels, StandardModels, BestModels, QuickTranslateModels })
            ProvidersViewModel.Fill(picker, chatIds);
        ProvidersViewModel.Fill(SpeechModels, owner.Providers.Labels(owner.Providers.SpeechIds));
        ProvidersViewModel.Fill(SoundModels, owner.Providers.Labels(owner.Providers.SoundIds));

        // nothing chosen yet: the first sound model that declares voices is the useful default
        var sound = owner.Providers.Row(SoundProvider)?.SoundCatalog ?? Array.Empty<ModelListing>();
        if (string.IsNullOrWhiteSpace(SoundModel) && sound.Count > 0)
            SoundModel = (sound.FirstOrDefault(m => m.Voices is { Count: > 0 }) ?? sound[0]).Id;
        RaiseSlotTexts();
    }
}
