using System;
using Avalonia.Controls;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class SecurityPage : UserControl
{
    Window? subscribedWindow;

    public SecurityPage()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => AttachWindowActivation();
        DetachedFromVisualTree += (_, _) => DetachWindowActivation();
    }

    void AttachWindowActivation()
    {
        var win = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(subscribedWindow, win))
            return;
        DetachWindowActivation();
        if (win is not null)
        {
            subscribedWindow = win;
            win.Activated += OnHostWindowActivated;
            if (DataContext is SettingsViewModel { IsMacOs: true } vm)
                vm.RefreshPermissionsCommand.Execute(null);
        }
    }

    void DetachWindowActivation()
    {
        if (subscribedWindow is null)
            return;
        subscribedWindow.Activated -= OnHostWindowActivated;
        subscribedWindow = null;
    }

    void OnHostWindowActivated(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel { IsMacOs: true } vm)
            vm.RefreshPermissionsCommand.Execute(null);
    }
}
