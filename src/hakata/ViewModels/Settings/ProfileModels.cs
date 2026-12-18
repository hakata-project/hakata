using Hakata.Infrastructure;

namespace Hakata.ViewModels;

public sealed record ProfileMenuChoice(string Name, string Dir, bool IsCurrent, bool IsRunningElsewhere, bool IsLaunchDefault)
{
    public string Badge => IsRunningElsewhere
        ? Loc.T("SettingsVM_ProfileMenu_Open")
        : IsLaunchDefault && !IsCurrent
            ? Loc.T("SettingsVM_ProfileMenu_Default")
            : "";
}
