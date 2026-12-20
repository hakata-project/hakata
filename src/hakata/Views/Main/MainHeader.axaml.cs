using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class MainHeader : UserControl
{
    readonly List<(TextBlock Label, string Canonical)> shortcutHintLabels = [];

    public event EventHandler? SettingsRequested;
    public event EventHandler? ProfilesSettingsRequested;
    public event EventHandler? QuickTranslateRequested;

    public MainHeader()
    {
        InitializeComponent();
        CaptureShortcutHintLabels();
        FormatShortcutHints(OperatingSystem.IsMacOS());
        RefreshProfileLabel();
    }

    void CaptureShortcutHintLabels()
    {
        foreach (var child in ShortcutsGrid.Children)
        {
            if (child is TextBlock tb && Grid.GetColumn(tb) == 0 && !string.IsNullOrEmpty(tb.Text))
                shortcutHintLabels.Add((tb, tb.Text));
        }
    }

    internal void FormatShortcutHints(bool isMacOs)
    {
        foreach (var (label, canonical) in shortcutHintLabels)
            label.Text = ShortcutPlatform.FormatShortcut(canonical, isMacOs);
    }

    public void RefreshProfileLabel()
    {
        try
        {
            ProfileLabel.Text = Profiles.ActiveNameForDir(Profiles.BaseDir, AppSettings.Dir);
        }
        catch
        {
            ProfileLabel.Text = Profiles.DefaultName;
        }
    }

    void OnModelButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            _ = SafeUi.Guard(vm.LoadModelMenuAsync);
    }

    void OnModelPicked(object? sender, RoutedEventArgs e)
    {
        // Read the bound parameter before Hide() closes the flyout and detaches its DataContext.
        var vm = DataContext as TranslateViewModel;
        var choice = (sender as Button)?.CommandParameter as ModelChoice;
        ModelButton.Flyout?.Hide();
        if (vm is not null && choice is not null)
            vm.PickModel(choice);
    }

    void OnProfileButtonClick(object? sender, RoutedEventArgs e)
    {
        RefreshProfileLabel();
        var baseDir = Profiles.BaseDir;
        var entries = Profiles.List(baseDir);
        var active = Profiles.ActiveName(baseDir, entries);
        var currentDir = AppSettings.Dir;
        var own = Program.Guard.CurrentDir;
        var choices = entries.Select(entry => new ProfileMenuChoice(
            entry.Name,
            entry.Dir,
            Profiles.SameDir(entry.Dir, currentDir),
            InstanceGuard.IsHeld(entry.Dir) && !(own is not null && Profiles.SameDir(entry.Dir, own)),
            Profiles.NameEquals(entry.Name, active))).ToList();
        ProfileMenuList.ItemsSource = choices;
    }

    void OnProfilePicked(object? sender, RoutedEventArgs e)
    {
        // Read the bound parameter before Hide() closes the flyout and detaches its DataContext.
        var choice = (sender as Button)?.CommandParameter as ProfileMenuChoice;
        ProfileButton.Flyout?.Hide();
        if (choice is null) return;
        if (choice.IsCurrent) return;
        if (choice.IsRunningElsewhere)
        {
            Program.RaiseInstance(choice.Dir);
            return;
        }
        if (Application.Current is App app && !app.IsSwitching)
        {
            _ = SafeUi.Guard(async () =>
            {
                var result = await app.SwitchProfileAsync(choice.Name);
                if (result == ProfileSwitchResult.Failed && DataContext is TranslateViewModel vm)
                {
                    vm.Status = Loc.T("SettingsVM_Profiles_SwitchFailed");
                    vm.IsError = true;
                }
            });
        }
    }

    void OnManageProfiles(object? sender, RoutedEventArgs e)
    {
        ProfileButton.Flyout?.Hide();
        ProfilesSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    void OnSettings(object? sender, RoutedEventArgs e)
    {
        ModelButton.Flyout?.Hide();
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    void OnQuickTranslateClick(object? sender, RoutedEventArgs e) =>
        QuickTranslateRequested?.Invoke(this, EventArgs.Empty);
}
