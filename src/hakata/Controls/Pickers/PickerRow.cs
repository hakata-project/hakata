using Material.Icons;

namespace Hakata.Controls;

/// <summary>One row of a searchable picker: stable id (exact-match ranking and row action payload),
/// display label, selection/star state, optional secondary search text, and optional per-row action chrome.</summary>
public sealed record PickerRow(
    string Id,
    string Label,
    bool IsSelected = false,
    bool IsStarred = false,
    bool HasRowAction = false,
    MaterialIconKind RowActionIcon = MaterialIconKind.StarOutline,
    string? RowActionTip = null,
    string? RowActionName = null,
    object? Value = null,
    string? SearchAliases = null)
{
    /// <summary>Compatibility alias for consumers inspecting <c>Item</c> on a row.</summary>
    public object? Item => Value;

    public override string ToString() => Label;
}
