using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// One routing slot (provider, model, reasoning effort, and their pickers/hints) on <see cref="SlotsViewModel"/>.
/// </summary>
public sealed partial class SlotViewModel : Observable
{
    internal enum Kind { ChatTier, QuickTranslate, Insights, Speech, Sound }

    readonly SlotsViewModel slots;
    readonly SettingsViewModel settings;
    readonly Kind kind;

    internal SlotViewModel(
        SlotsViewModel slots,
        SettingsViewModel settings,
        Kind kind,
        string? initialProvider,
        string? initialModel,
        string? initialEffort = null)
    {
        this.slots = slots;
        this.settings = settings;
        this.kind = kind;
        provider = initialProvider;
        model = initialModel;
        effort = initialEffort ?? "";
    }

    [ObservableProperty] private string? provider;
    [ObservableProperty] private string? model;
    [ObservableProperty] private string? effort;

    /// <summary>Provider dropdown entries for this slot; empty value follows the first provider.</summary>
    public ObservableCollection<SlotsViewModel.ProviderChoice> Providers { get; } = [];

    /// <summary>Cross-provider picker holding every provider's ids (prefixed only on collisions).</summary>
    public BatchObservableCollection<string> Models { get; } = [];

    /// <summary>Provider-scoped model list used by the tier and speech pickers.</summary>
    public BatchObservableCollection<string> ProviderModels { get; } = [];

    /// <summary>Reasoning effort dropdown entries for this slot (chat tiers, Quick Translate and insights).</summary>
    public ObservableCollection<SlotsViewModel.EffortChoice> Efforts { get; } = [];

    bool IsChat => kind is Kind.ChatTier or Kind.QuickTranslate or Kind.Insights;

    /// <summary>Effective provider name: Quick Translate inherits its fallback tier's provider when unset.</summary>
    internal string? EffectiveProviderName =>
        kind == Kind.QuickTranslate && string.IsNullOrWhiteSpace(Provider)
            ? slots.QuickTranslateFallbackSlot.Provider
            : Provider;

    Func<ProviderRow, IReadOnlyList<string>> ModelIdSelector => kind switch
    {
        Kind.Speech => settings.Providers.SpeechIds,
        Kind.Sound => settings.Providers.SoundIds,
        _ => settings.Providers.ChatIds,
    };

    /// <summary>What this slot shows: the id alone when one provider offers it, "provider · id" when several do.</summary>
    public string ModelText
    {
        get
        {
            var holders = Model?.Trim() is { Length: > 0 } id && !string.IsNullOrWhiteSpace(Provider)
                ? settings.Providers.Holders(ModelIdSelector, id)
                : 0;
            return SlotRouting.FormatSlotText(Provider, Model, holders);
        }
        set
        {
            var idSelector = ModelIdSelector;
            var providers = settings.Providers.Rows.Select(r => (r.Label, Models: idSelector(r))).ToList();
            var (nextProvider, nextModel) = SlotRouting.SplitSlotText(Provider, value, providers);
            // Update provider then model, matching the historical setter order.
            (Provider, Model) = (nextProvider, nextModel);
        }
    }

    /// <summary>True when this slot names a provider that no longer exists in the provider list.</summary>
    public bool IsProviderMissing =>
        Provider?.Trim() is { Length: > 0 } name && settings.Providers.RowExact(name) is null;

    /// <summary>Keep the provider picker visible when multiple providers exist OR this slot references a missing provider.</summary>
    public bool ShowProvider => settings.Providers.HasMultipleProviders || IsProviderMissing;

    /// <summary>Selected provider item matching <see cref="Provider"/>.</summary>
    public SlotsViewModel.ProviderChoice ProviderChoice
    {
        get
        {
            if (Providers.Count == 0) return new SlotsViewModel.ProviderChoice("", "");
            var wanted = Provider?.Trim() ?? "";
            return SlotsViewModel.FindChoice(Providers, c => ProviderConfig.SameName(c.Value, wanted));
        }
        set { if (value is not null) Provider = value.Value; }
    }

    /// <summary>Selected reasoning effort item matching <see cref="Effort"/>.</summary>
    public SlotsViewModel.EffortChoice EffortChoice
    {
        get
        {
            if (Efforts.Count == 0) return new SlotsViewModel.EffortChoice("");
            var wanted = Effort?.Trim() ?? "";
            return SlotsViewModel.FindChoice(Efforts, c => string.Equals(c.Value, wanted, StringComparison.OrdinalIgnoreCase));
        }
        set { if (IsChat && value is not null) Effort = value.Value; }
    }

    /// <summary>Placeholder for this slot's model box: names the resolved provider default (or Quick Translate fallback).</summary>
    public string FallbackHint
    {
        get
        {
            if (!IsChat) return "";
            if (kind == Kind.QuickTranslate && string.IsNullOrWhiteSpace(Provider))
                return Loc.T("SettingsVM_Slots_QuickFallbackHint");
            if (kind == Kind.Insights && string.IsNullOrWhiteSpace(Provider))
                return Loc.T("SettingsVM_Slots_InsightsFallbackHint");
            return TierFallbackHint(Provider);
        }
    }

    /// <summary>Tooltip naming the effective provider and model this slot sends to.</summary>
    public string RouteTip
    {
        get
        {
            if (!IsChat) return "";
            if (string.IsNullOrWhiteSpace(Provider) && string.IsNullOrWhiteSpace(Model))
            {
                if (kind == Kind.QuickTranslate) return Loc.T("SettingsVM_Slots_QuickFallbackTip");
                if (kind == Kind.Insights) return Loc.T("SettingsVM_Slots_InsightsFallbackTip");
            }
            return TierRouteTip(EffectiveProviderName, Model);
        }
    }

    string TierFallbackHint(string? providerName)
    {
        if (IsProviderMissing) return Loc.T("SettingsVM_Slots_MissingProvider", Provider!.Trim());
        var row = settings.Providers.Row(providerName);
        if (row is null) return Loc.T("SettingsVM_Slots_NoProviderYet");
        return row.Model?.Trim() is { Length: > 0 } m
            ? Loc.T("SettingsVM_Slots_DefaultModelHint", m)
            : Loc.T("SettingsVM_Slots_NoDefaultModelSet");
    }

    string TierRouteTip(string? providerName, string? modelId)
    {
        if (IsProviderMissing) return Loc.T("SettingsVM_Slots_MissingProvider", Provider!.Trim());
        var row = settings.Providers.Row(providerName);
        if (row is null) return Loc.T("SettingsVM_Slots_AddProviderFirst");
        var effective = SlotRouting.SentModel(modelId, row.Model).Trim();
        return effective.Length > 0
            ? Loc.T("SettingsVM_Slots_SendsToModel", row.Label, effective)
            : Loc.T("SettingsVM_Slots_SendsToNoModel", row.Label);
    }

    internal void RenameProvider(string from, string to)
    {
        if (ProviderConfig.SameName(Provider, from)) Provider = to;
    }

    internal void ClearIfProvider(string removedName, bool clearImplicitDefault = false)
    {
        var matchesExplicit = removedName.Length > 0 && ProviderConfig.SameName(Provider, removedName);
        var matchesImplicit = clearImplicitDefault && string.IsNullOrWhiteSpace(Provider);
        if (!matchesExplicit && !matchesImplicit) return;
        Provider = "";
        Model = "";
        if (IsChat) Effort = "";
    }

    internal void RefreshProviders(IReadOnlyList<SlotsViewModel.ProviderChoice> baseChoices)
    {
        var name = Provider?.Trim() ?? "";
        IReadOnlyList<SlotsViewModel.ProviderChoice> wanted;
        if (name.Length > 0 && !baseChoices.Any(p => ProviderConfig.SameName(p.Value, name)))
        {
            var copy = new List<SlotsViewModel.ProviderChoice>(baseChoices.Count + 1);
            copy.AddRange(baseChoices);
            copy.Add(new SlotsViewModel.ProviderChoice(name, Loc.T("SettingsVM_Slots_MissingProvider", name)));
            wanted = copy;
        }
        else
        {
            wanted = baseChoices;
        }

        CollectionSync.ReplaceIfChanged(Providers, wanted);
        Notify(nameof(ProviderChoice), nameof(IsProviderMissing), nameof(ShowProvider));
        if (IsChat) Notify(nameof(FallbackHint), nameof(RouteTip));
    }

    internal void RefreshProviderModels()
    {
        var row = settings.Providers.Row(EffectiveProviderName);
        IEnumerable<string> wanted = row is null
            ? Array.Empty<string>()
            : kind switch
            {
                Kind.Speech => ProviderRow.ParseIds(settings.Providers.SpeechIds(row)),
                Kind.Sound => settings.Providers.SoundIds(row),
                _ => ProviderRow.ParseIds(new[] { row.Model }.Concat(row.AllChatIds)),
            };
        ProvidersViewModel.Fill(ProviderModels, wanted);
    }

    internal void RefreshModels(IReadOnlyList<string> labels) =>
        ProvidersViewModel.Fill(Models, labels);

    internal void RefreshEfforts(SlotsViewModel.EffortSupport support)
    {
        if (!IsChat) return;
        SlotsViewModel.FillEfforts(Efforts, support, Effort);
        OnPropertyChanged(nameof(EffortChoice));
    }

    internal void RefreshEffortLabels()
    {
        if (!IsChat) return;
        SlotsViewModel.RebuildEffortItems(Efforts);
        OnPropertyChanged(nameof(EffortChoice));
    }

    internal void RaiseTexts()
    {
        OnPropertyChanged(nameof(ModelText));
        if (IsChat) Notify(nameof(FallbackHint), nameof(RouteTip));
    }

    // A slot that moved to another provider shows it in the label and, for speech, in the URL hint;
    // the efforts follow too, so a tier never keeps offering what the old provider published - and
    // switching the speech or sound model switches the voices it declares.
    void OnSlotChanged(bool isModel)
    {
        OnPropertyChanged(nameof(ModelText));
        if (!isModel)
        {
            RefreshProviderModels();
            Notify(nameof(ProviderChoice), nameof(IsProviderMissing), nameof(ShowProvider));
        }
        switch (kind)
        {
            case Kind.ChatTier:
                slots.ApplyPublishedPrices(reportStatus: false);
                slots.RefreshEfforts();
                Notify(nameof(FallbackHint), nameof(RouteTip));
                slots.OnChatTierChanged(this, isModel);
                break;
            case Kind.QuickTranslate:
                slots.RefreshEfforts();
                Notify(nameof(FallbackHint), nameof(RouteTip));
                break;
            case Kind.Insights:
                if (isModel) slots.RefreshSlotProviders(); // names the empty provider after what it means
                slots.RefreshEfforts();
                Notify(nameof(FallbackHint), nameof(RouteTip));
                break;
            case Kind.Speech:
                if (!isModel) settings.OnSpeechProviderChanged();
                break;
            case Kind.Sound:
                if (!isModel) settings.OnSoundProviderChanged();
                settings.RefreshSoundVoices();
                break;
        }
    }

    partial void OnModelChanged(string? value) => OnSlotChanged(isModel: true);
    partial void OnProviderChanged(string? value) => OnSlotChanged(isModel: false);
    partial void OnEffortChanged(string? value)
    {
        if (IsChat) OnPropertyChanged(nameof(EffortChoice));
    }
}
