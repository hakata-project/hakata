using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Pure slot routing helpers: formatting, parsing, hints, tips, and effort-list construction.</summary>
internal static class SlotRouting
{
    /// <summary>What a slot shows: the id alone when one provider offers it, "provider · id" when several do.</summary>
    internal static string FormatSlotText(string? provider, string? model, int holderCount)
    {
        var name = provider?.Trim() ?? "";
        var id = model?.Trim() ?? "";
        if (name.Length == 0) return id;
        if (id.Length == 0) return name;
        return holderCount > 1 ? $"{name} · {id}" : id;
    }

    /// <summary>
    /// Reads a slot field back into a provider and a model. "provider · id" routes to that provider, a listed
    /// id goes to the provider that lists it (the slot's own one wins a tie), and an id no listing has stays
    /// on the provider the slot already had, so a hand-typed id is never rerouted by accident.
    /// </summary>
    internal static (string Provider, string Model) SplitSlotText(
        string? currentProvider,
        string? text,
        IReadOnlyList<(string Label, IReadOnlyList<string> Models)> providers)
    {
        var raw = text?.Trim() ?? "";
        if (raw.Length == 0) return ("", ""); // an empty field means "the first provider and its model"

        foreach (var (name, _) in providers)
        {
            var prefix = name + " · ";
            if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return (name, raw[prefix.Length..].Trim());
            if (ProviderConfig.SameName(raw, name)) return (name, "");
        }

        var current = currentProvider?.Trim() ?? "";
        string? firstHolder = null;
        foreach (var (label, models) in providers)
        {
            if (!models.Contains(raw, StringComparer.OrdinalIgnoreCase)) continue;
            firstHolder ??= label;
            if (ProviderConfig.SameName(label, current)) return (label, raw);
        }
        return (firstHolder ?? current, raw);
    }

    /// <summary>The model a slot actually sends: its own pick, else the provider's default.</summary>
    internal static string SentModel(string? slotModel, string? providerDefaultModel) =>
        slotModel?.Trim() is { Length: > 0 } picked ? picked : providerDefaultModel?.Trim() ?? "";

    /// <summary>Placeholder for a single tier's model box when a provider is resolved.</summary>
    internal static string FallbackHint(string? providerDefaultModel) =>
        providerDefaultModel?.Trim() is { Length: > 0 } model
            ? Loc.T("Services_Slot_DefaultModelHint", model)
            : Loc.T("Services_Slot_NoDefaultModel");

    /// <summary>Tooltip describing the resolved provider and effective model for a tier.</summary>
    internal static string RouteTip(string providerLabel, string effectiveModel)
    {
        var model = effectiveModel?.Trim() ?? "";
        return model.Length > 0
            ? Loc.T("Services_Slot_RouteTipModel", providerLabel, model)
            : Loc.T("Services_Slot_RouteTipNoModel", providerLabel);
    }

    /// <summary>Builds one effort value list: the empty provider default first, then declared or fallback efforts, preserving any unknown stored effort.</summary>
    internal static List<string> BuildEffortValues(
        IReadOnlyList<string>? declaredEfforts,
        string? storedEffort,
        IReadOnlyList<string> fallbackEfforts)
    {
        var wanted = new List<string> { "" };
        wanted.AddRange(declaredEfforts is { Count: > 0 } ? declaredEfforts : fallbackEfforts);
        // a stored value the provider no longer lists stays selectable instead of silently dropping out
        var value = storedEffort?.Trim() ?? "";
        if (value.Length > 0 && !wanted.Contains(value, StringComparer.OrdinalIgnoreCase)) wanted.Add(value);
        return wanted;
    }
}
