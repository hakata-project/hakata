using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>Applies the user's selected theme variant to the running UI.</summary>
public interface IThemeApplier
{
    void Apply(ThemeMode theme);
}
