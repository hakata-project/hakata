using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views;

/// <summary>The update window: the found release's notes and what can be done with it.</summary>
public partial class UpdaterWindow : Window
{
    UpdateViewModel? attachedVm;

    /// <summary>XAML loader entry point; the app goes through <see cref="ShowFor"/>.</summary>
    public UpdaterWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loc.SubscribeWeak(this, static w => w.OnLanguageChanged());
        Closed += (_, _) =>
        {
            if (attachedVm is not null)
            {
                attachedVm.PropertyChanged -= OnViewModelPropertyChanged;
                attachedVm.CloseRequested -= Close;
                attachedVm.ExitRequested -= ExitForUpdate;
                attachedVm.ConfirmBeforeRestart = null;
            }
            (attachedVm ?? DataContext as UpdateViewModel)?.Dispose();
        };
    }

    void OnLanguageChanged()
    {
        if (attachedVm is not null)
            DrawNotes(attachedVm);
    }

    internal UpdaterWindow(UpdateViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    void Attach()
    {
        if (attachedVm is not null)
        {
            attachedVm.PropertyChanged -= OnViewModelPropertyChanged;
            attachedVm.CloseRequested -= Close;
            attachedVm.ExitRequested -= ExitForUpdate;
            attachedVm.ConfirmBeforeRestart = null;
        }
        if (DataContext is not UpdateViewModel vm)
        {
            attachedVm = null;
            return;
        }
        attachedVm = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.CloseRequested += Close;
        vm.ConfirmBeforeRestart = ConfirmDiscardBeforeRestartAsync;
        // Update.exe is armed and waits for this process: leave the app so it can apply the package
        vm.ExitRequested += ExitForUpdate;
        UpdateStateStyle(vm);
        DrawNotes(vm);
    }

    async System.Threading.Tasks.Task<bool> ConfirmDiscardBeforeRestartAsync()
    {
        if (Owner is SettingsWindow { HasUnsavedChanges: true })
        {
            return await ConfirmWindow.AskAsync(this,
                Loc.T("Settings_Discard_Title"),
                Loc.T("Settings_Discard_Message"),
                Loc.T("Updater_RestartNow"),
                isDanger: true);
        }
        return true;
    }

    void ExitForUpdate()
    {
        if (Application.Current is App app) app.IsUpdating = true;
        Close();
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.Shutdown();
    }

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.State) && sender is UpdateViewModel vm)
            UpdateStateStyle(vm);
    }

    void UpdateStateStyle(UpdateViewModel vm)
    {
        var isError = vm.State is UpdateViewState.DownloadFailed or UpdateViewState.RestartFailed or UpdateViewState.DiscardFailed;
        StateTextBlock.Classes.Set("error", isError);
    }

    /// <summary>Draws the notes: bold headings, real bullets, bold and links. A link names its target
    /// before anything reaches the shell, because the label hides where a click really goes.</summary>
    void DrawNotes(UpdateViewModel vm)
    {
        var box = Notes;
        box.Inlines ??= new InlineCollection();
        box.Inlines.Clear();
        var size = box.FontSize;
        var first = true;
        foreach (var line in vm.Notes)
        {
            if (!first) box.Inlines.Add(new LineBreak());
            first = false;
            if (line.Kind == NoteLineKind.Blank) continue;

            if (line.Kind == NoteLineKind.Bullet)
                box.Inlines.Add(new Run("•  "));

            var heading = line.Kind == NoteLineKind.Heading;
            foreach (var run in line.Runs)
            {
                if (run.Url is { } url && !heading && LinkGuard.IsFetchableLink(url, out var parsed))
                {
                    var targetUrl = parsed.AbsoluteUri;
                    var link = new HyperlinkButton
                    {
                        Content = run.Text,
                        FontSize = size,
                        Padding = new Thickness(0),
                        Margin = new Thickness(0),
                        MinHeight = 0,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
                    };
                    ToolTip.SetTip(link, targetUrl);
                    link.Click += async (_, _) => await SafeUi.Guard(() => OpenLinkAsync(targetUrl));
                    box.Inlines.Add(new InlineUIContainer(link));
                    continue;
                }
                var r = new Run(run.Text);
                if (heading || run.Bold) r.FontWeight = FontWeight.Bold;
                if (heading) r.FontSize = size * (line.Level <= 2 ? 1.35 : 1.15);
                box.Inlines.Add(r);
            }
        }
    }

    async System.Threading.Tasks.Task OpenLinkAsync(string url)
    {
        if (!LinkGuard.IsFetchableLink(url, out var parsed))
        {
            if (attachedVm is not null)
                attachedVm.Status = Loc.T("VM_Update_OpenLinkFailed");
            return;
        }
        var canonical = parsed.AbsoluteUri;
        if (await ConfirmWindow.AskAsync(this, Loc.T("Updater_OpenLinkTitle"), Loc.T("Updater_OpenLinkMessage", canonical), Loc.T("Common_Open")))
        {
            if (!LinkGuard.OpenExternal(canonical) && attachedVm is not null)
                attachedVm.Status = Loc.T("VM_Update_OpenLinkFailed");
        }
    }

    void CloseButton_OnClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Opens the window for a found release; modal when there is an owner, otherwise standalone.
    /// <paramref name="ignore"/> records the release the user chose to ignore; <paramref name="rollback"/> opens it
    /// for going back to an older stable release.</summary>
    internal static void ShowFor(Window? owner, UpdateResponse update, AppMetadata metadata, Action<string>? ignore = null,
        AppSettings? settings = null, bool rollback = false)
    {
        if (owner is not null)
        {
            if (!owner.IsVisible)
                return;
            if (owner.OwnedWindows.OfType<UpdaterWindow>().FirstOrDefault(w => w.IsVisible) is { } existing)
            {
                existing.Activate();
                return;
            }
        }
        var window = new UpdaterWindow(new UpdateViewModel(update, metadata, ignore: ignore, settings: settings, rollback: rollback));
        if (owner is null)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
            window.Show();
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowInTaskbar = false;
            _ = SafeUi.Guard(() => window.ShowDialog(owner));
        }
    }
}
