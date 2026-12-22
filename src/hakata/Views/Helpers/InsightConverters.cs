using System.Linq;
using Avalonia.Data.Converters;

namespace Hakata.Views;

public static class InsightConverters
{
    /// <summary>Enables replacing a word: (nothing is running, only the AI can do it, the AI applies it). A missing word
    /// cannot be replaced locally, but the AI can still work the variant in.</summary>
    public static readonly IMultiValueConverter CanApply = new FuncMultiValueConverter<bool, bool>(values =>
    {
        var parts = values.ToList();
        return parts.Count == 3 && parts[0] && (!parts[1] || parts[2]);
    });
}
