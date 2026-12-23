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
    public ObservableCollection<EffortChoice> BasicEfforts => Basic.Efforts;
    public ObservableCollection<EffortChoice> StandardEfforts => Standard.Efforts;
    public ObservableCollection<EffortChoice> BestEfforts => Best.Efforts;
    public ObservableCollection<EffortChoice> QuickTranslateEfforts => QuickTranslate.Efforts;

    static readonly string[] FallbackEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    /// <summary>The entry a provider's own listing has for a model id, or null when it published none.</summary>
    static ModelListing? Listing(ProviderRow row, string? modelId)
    {
        var id = modelId?.Trim() ?? "";
        if (id.Length == 0) return null;
        return row.ChatCatalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What one provider publishes about efforts for one model: the list, and whether it takes ours.</summary>
    internal readonly record struct EffortSupport(IReadOnlyList<string> Declared, bool Accepted)
    {
        public static EffortSupport Unknown { get; } = new([], true);
    }

    /// <summary>
    /// What the provider behind a slot says about the model that slot sends to. A published parameter list
    /// without reasoning_effort means the model ignores our parameter, so no effort is offered there; a
    /// provider that publishes nothing keeps the common vocabulary, since the gateway may still take it.
    /// </summary>
    EffortSupport EffortsFor(string? providerName, string? model)
    {
        var row = owner.Providers.Row(providerName);
        if (row is null) return EffortSupport.Unknown;
        var id = SlotRouting.SentModel(model, row.Model);
        if (Listing(row, id) is not { } listing) return EffortSupport.Unknown;
        var declared = listing.Efforts is { Count: > 0 } efforts ? (IReadOnlyList<string>)efforts : [];
        var accepted = listing.Parameters is not { Count: > 0 } ||
                       listing.Parameters.Contains("reasoning_effort", StringComparer.OrdinalIgnoreCase);
        return new EffortSupport(declared, accepted);
    }

    /// <summary>Builds one effort dropdown: the provider default first, then what that model accepts.</summary>
    internal static void FillEfforts(ObservableCollection<EffortChoice> target, EffortSupport support, string? stored)
    {
        var wanted = support.Accepted
            ? SlotRouting.BuildEffortValues(support.Declared, stored, FallbackEfforts)
            : SlotRouting.BuildEffortValues(null, stored, []);

        if (target.Select(c => c.Value).SequenceEqual(wanted)) return;
        target.Clear();
        foreach (var effort in wanted) target.Add(new EffortChoice(effort));
    }

    /// <summary>
    /// Fills the effort dropdowns. Basic, Standard, Best, Quick Translate and insights each read the listing of the
    /// provider and model they route to, so a tier never offers an effort its own provider does not accept; the
    /// shared "all tiers" list is the union of every provider's published lists, so a value one provider declares
    /// stays pickable everywhere.
    /// </summary>
    internal void RefreshEfforts()
    {
        var basic = EffortsFor(Basic.Provider, Basic.Model);
        var standard = EffortsFor(Standard.Provider, Standard.Model);
        var best = EffortsFor(Best.Provider, Best.Model);
        var quickModel = string.IsNullOrWhiteSpace(QuickTranslate.Provider) && string.IsNullOrWhiteSpace(QuickTranslate.Model)
            ? QuickTranslateFallbackSlot.Model
            : QuickTranslate.Model;
        var quick = EffortsFor(QuickTranslate.EffectiveProviderName, quickModel);
        // insights without a model of their own follow the translation, which any tier may write
        var insightsFollow = string.IsNullOrWhiteSpace(Insights.Provider) && string.IsNullOrWhiteSpace(Insights.Model);
        var insights = insightsFollow ? new EffortSupport([], false) : EffortsFor(Insights.Provider, Insights.Model);
        var shared = new EffortSupport(
            basic.Declared.Concat(standard.Declared).Concat(best.Declared).Concat(quick.Declared).Concat(insights.Declared)
                .Concat(owner.Providers.Rows.SelectMany(r => EffortsFor(r.Name, r.Model).Declared))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            basic.Accepted || standard.Accepted || best.Accepted || quick.Accepted || insights.Accepted);

        FillEfforts(EffortChoices, shared, ReasoningEffort);
        Basic.RefreshEfforts(basic);
        Standard.RefreshEfforts(standard);
        Best.RefreshEfforts(best);
        QuickTranslate.RefreshEfforts(quick);
        Insights.RefreshEfforts(insightsFollow ? shared : insights);

        // the whole explanation lives in the tooltip beside the label: the dialog stays a form
        EffortHint = Loc.T("SettingsVM_Slots_EffortHint");
        OnPropertyChanged(nameof(ReasoningEffortChoice));
    }

    internal static void RebuildEffortItems(ObservableCollection<EffortChoice> target)
    {
        if (target.Count == 0) return;
        var items = target.ToList();
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    void RefreshEffortLabels()
    {
        RebuildEffortItems(EffortChoices);
        OnPropertyChanged(nameof(ReasoningEffortChoice));
        foreach (var slot in chatSlots)
            slot.RefreshEffortLabels();
    }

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

    public EffortChoice BasicEffortChoice { get => Basic.EffortChoice; set => Basic.EffortChoice = value; }
    public EffortChoice StandardEffortChoice { get => Standard.EffortChoice; set => Standard.EffortChoice = value; }
    public EffortChoice BestEffortChoice { get => Best.EffortChoice; set => Best.EffortChoice = value; }
    public EffortChoice QuickTranslateEffortChoice { get => QuickTranslate.EffortChoice; set => QuickTranslate.EffortChoice = value; }

    partial void OnReasoningEffortChanged(string? value) => OnPropertyChanged(nameof(ReasoningEffortChoice));
}
