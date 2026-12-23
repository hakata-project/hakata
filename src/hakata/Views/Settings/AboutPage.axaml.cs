using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class AboutPage : UserControl
{
    public AboutPage()
    {
        InitializeComponent();
    }

    void OnOpenLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AboutViewModel about || Log.Dir is not { } dir) return;
        about.LogFolderError = FolderUi.Open(dir) ? "" : Loc.T("Settings_OpenFolderFailed", dir);
    }
}
