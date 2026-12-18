using System.Threading.Tasks;

namespace Hakata.Infrastructure;

public enum ProfileSwitchResult
{
    Switched,
    Cancelled,
    Failed,
}

/// <summary>Hot-swaps the active profile in-process without restarting the app.</summary>
public interface IProfileSwitcher
{
    bool IsSwitching { get; }
    Task<ProfileSwitchResult> SwitchProfileAsync(string name);
}
