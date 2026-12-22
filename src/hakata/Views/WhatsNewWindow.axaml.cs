using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.Services;

namespace Hakata.Views;

/// <summary>Shown once after an update: the notes of the version that is now running.</summary>
public partial class WhatsNewWindow : Window
{
    readonly UpdateResponse? release;

    /// <summary>XAML loader entry point.</summary>
    public WhatsNewWindow() => InitializeComponent();

    internal WhatsNewWindow(UpdateResponse release) : this()
    {
        this.release = release;
        Heading.Text = Loc.T("WhatsNew_Heading", release.Tag);
        Notes.LinkFailed += () => LinkError.IsVisible = true;
        Notes.Show(ReleaseNotesFormatter.Parse(release.ReleaseNotes));
    }

    // the address was checked against this repository when the release was read
    void ReleasePage_OnClick(object? sender, RoutedEventArgs e) =>
        LinkError.IsVisible = release is null || !LinkGuard.OpenExternal(release.Url);

    void Close_OnClick(object? sender, RoutedEventArgs e) => Close();
}
