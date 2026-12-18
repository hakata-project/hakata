using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Services;

namespace Hakata.ViewModels;

public sealed partial class SlotsViewModel
{
    /// <summary>One row of an effort dropdown. The empty value is the provider default, which sends no parameter.</summary>
    public sealed record EffortChoice(string Value)
    {
        public string Label => Value.Length == 0 ? Loc.T("SettingsVM_Slots_ProviderDefault") : Value;
        public override string ToString() => Label;
    }

    /// <summary>Effort values for the shared "all tiers" choice and one list per tier, each from its own model.</summary>
    public ObservableCollection<EffortChoice> EffortChoices { get; } = [];
    public ObservableCollection<EffortChoice> BasicEfforts { get; } = [];
    public ObservableCollection<EffortChoice> StandardEfforts { get; } = [];
    public ObservableCollection<EffortChoice> BestEfforts { get; } = [];
    public ObservableCollection<EffortChoice> QuickTranslateEfforts { get; } = [];

    static readonly string[] FallbackEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    /// <summary>The entry a provider's own listing has for a model id, or null when it published none.</summary>
    static ModelListing? Listing(ProviderRow row, string? modelId)
    {
        var id = modelId?.Trim() ?? "";
        if (id.Length == 0) return null;
        return row.ChatCatalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What one provider publishes about efforts for one model: the list, and whether it takes ours.</summary>
    readonly record struct EffortSupport(IReadOnlyList<string> Declared, bool Accepted)
    {
        public static EffortSupport Unknown { get; } = new([], true);
    }

    /// <summary>The model a slot actually sends: its own pick, else the provider row's default.</summary>
    static string SentModel(string? own, ProviderRow row) =>
        SlotRouting.SentModel(own, row.Model);

    /// <summary>
    /// What the provider behind a slot says about the model that slot sends to. A published parameter list
    /// without reasoning_effort means the model ignores our parameter, so no effort is offered there; a
    /// provider that publishes nothing keeps the common vocabulary, since the gateway may still take it.
    /// </summary>
    EffortSupport EffortsFor(string? providerName, string? model)
    {
        var row = owner.Providers.Row(providerName);
        if (row is null) return EffortSupport.Unknown;
        var id = SentModel(model, row);
        if (Listing(row, id) is not { } listing) return EffortSupport.Unknown;
        var declared = listing.Efforts is { Count: > 0 } efforts ? (IReadOnlyList<string>)efforts : [];
        var accepted = listing.Parameters is not { Count: > 0 } ||
                       listing.Parameters.Contains("reasoning_effort", StringComparer.OrdinalIgnoreCase);
        return new EffortSupport(declared, accepted);
    }

    /// <summary>Builds one effort dropdown: the provider default first, then what that model accepts.</summary>
    static void FillEfforts(ObservableCollection<EffortChoice> target, EffortSupport support, string? stored)
    {
        var wanted = support.Accepted
            ? SlotRouting.BuildEffortValues(support.Declared, stored, FallbackEfforts)
            : SlotRouting.BuildEffortValues(null, stored, []);

        if (target.Select(c => c.Value).SequenceEqual(wanted)) return;
        target.Clear();
        foreach (var effort in wanted) target.Add(new EffortChoice(effort));
    }

    /// <summary>
    /// Fills the four effort dropdowns. Basic, Standard and Best each read the listing of the provider and
    /// model they route to, so a tier never offers an effort its own provider does not accept; the shared
    /// "all tiers" list is the union of every provider's published lists, so a value one provider declares stays pickable everywhere.
    /// </summary>
    void RefreshEfforts()
    {
        var basic = EffortsFor(BasicProvider, BasicModel);
        var standard = EffortsFor(StandardProvider, StandardModel);
        var best = EffortsFor(BestProvider, BestModel);
        var quick = EffortsFor(QuickTranslateProvider, QuickTranslateModel);
        var shared = new EffortSupport(
            basic.Declared.Concat(standard.Declared).Concat(best.Declared).Concat(quick.Declared)
                .Concat(owner.Providers.Rows.SelectMany(r => EffortsFor(r.Name, r.Model).Declared))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            basic.Accepted || standard.Accepted || best.Accepted || quick.Accepted);

        FillEfforts(EffortChoices, shared, ReasoningEffort);
        FillEfforts(BasicEfforts, basic, BasicEffort);
        FillEfforts(StandardEfforts, standard, StandardEffort);
        FillEfforts(BestEfforts, best, BestEffort);
        FillEfforts(QuickTranslateEfforts, quick, QuickTranslateEffort);

        // the whole explanation lives in the tooltip beside the label: the dialog stays a form
        EffortHint = Loc.T("SettingsVM_Slots_EffortHint");
        RaiseEffortChoices();
    }

    void RefreshEffortLabels()
    {
        foreach (var target in new[] { EffortChoices, BasicEfforts, StandardEfforts, BestEfforts, QuickTranslateEfforts })
        {
            if (target.Count == 0) continue;
            var items = target.ToList();
            target.Clear();
            foreach (var item in items) target.Add(item);
        }
        RaiseEffortChoices();
    }

    /// <summary>Rebuilds the items, so every dropdown repoints at the choice that matches its stored string.</summary>
    void RaiseEffortChoices() =>
        Notify(nameof(ReasoningEffortChoice), nameof(BasicEffortChoice), nameof(StandardEffortChoice),
            nameof(BestEffortChoice), nameof(QuickTranslateEffortChoice));

    static EffortChoice FindEffort(ObservableCollection<EffortChoice> choices, string? value)
    {
        var wanted = value?.Trim() ?? "";
        return FindChoice(choices, c => string.Equals(c.Value, wanted, StringComparison.OrdinalIgnoreCase));
    }

    // A ComboBox nulls its SelectedItem while the item list is rebuilt; that is not a user choice,
    // so the setters ignore null and keep the stored string.
    public EffortChoice ReasoningEffortChoice
    {
        get => FindEffort(EffortChoices, ReasoningEffort);
        set { if (value is not null) ReasoningEffort = value.Value; }
    }

    public EffortChoice BasicEffortChoice
    {
        get => FindEffort(BasicEfforts, BasicEffort);
        set { if (value is not null) BasicEffort = value.Value; }
    }

    public EffortChoice StandardEffortChoice
    {
        get => FindEffort(StandardEfforts, StandardEffort);
        set { if (value is not null) StandardEffort = value.Value; }
    }

    public EffortChoice BestEffortChoice
    {
        get => FindEffort(BestEfforts, BestEffort);
        set { if (value is not null) BestEffort = value.Value; }
    }

    public EffortChoice QuickTranslateEffortChoice
    {
        get => FindEffort(QuickTranslateEfforts, QuickTranslateEffort);
        set { if (value is not null) QuickTranslateEffort = value.Value; }
    }

    partial void OnReasoningEffortChanged(string? value) => OnPropertyChanged(nameof(ReasoningEffortChoice));
    partial void OnBasicEffortChanged(string? value) => OnPropertyChanged(nameof(BasicEffortChoice));
    partial void OnStandardEffortChanged(string? value) => OnPropertyChanged(nameof(StandardEffortChoice));
    partial void OnBestEffortChanged(string? value) => OnPropertyChanged(nameof(BestEffortChoice));
    partial void OnQuickTranslateEffortChanged(string? value) => OnPropertyChanged(nameof(QuickTranslateEffortChoice));
}
