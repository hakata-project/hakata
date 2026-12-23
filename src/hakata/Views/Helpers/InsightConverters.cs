using System.Linq;
using Avalonia.Data.Converters;

namespace Hakata.Views;

public static class InsightConverters
{
    /// <summary>Enables replacing a word: (nothing is running, the word is missing) for a variant, (nothing is running,
    /// only the AI can do it, there is a provider) for a revert. A missing word cannot be replaced locally.</summary>
    public static readonly IMultiValueConverter CanApply = new FuncMultiValueConverter<bool, bool>(values =>
    {
        var parts = values.ToList();
        return parts.Count >= 2 && parts[0] && (!parts[1] || (parts.Count == 3 && parts[2]));
    });
}
