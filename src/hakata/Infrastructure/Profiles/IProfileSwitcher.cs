using System.Threading.Tasks;

namespace Hakata.Infrastructure;

/// <summary>Hot-swaps the active profile in-process without restarting the app.</summary>
public interface IProfileSwitcher
{
    bool IsSwitching { get; }
    Task<bool> SwitchProfileAsync(string name);
}
