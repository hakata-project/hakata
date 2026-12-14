namespace Hakata.ViewModels;

public sealed record ProfileMenuChoice(string Name, string Dir, bool IsCurrent, bool IsRunningElsewhere, bool IsLaunchDefault)
{
    public string Badge => IsRunningElsewhere ? "open" : IsLaunchDefault && !IsCurrent ? "default" : "";
}
