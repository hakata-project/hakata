using Hakata.Infrastructure;

namespace Hakata.Infrastructure;

/// <summary>Applies the user's selected UI language to the running application.</summary>
public interface ILanguageApplier
{
    void Apply(string? languageCode);
}

/// <summary>Applies the selected UI language through <see cref="Loc.Instance"/>.</summary>
internal sealed class LocLanguageApplier : ILanguageApplier
{
    public void Apply(string? languageCode) => Loc.Instance.Apply(languageCode);
}
