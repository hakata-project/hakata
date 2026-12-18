using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class ProvidersPage : UserControl
{
    public event EventHandler? SetupWizardRequested;

    public ProvidersPage()
    {
        InitializeComponent();
    }

    /// <summary>The Base URL field of the first provider row, through the item container the list built for it.</summary>
    public TextBox? FirstProviderField() =>
        ProviderList.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Name == "BaseUrlBox")
        ?? ProviderList.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();

    void OnQuickPresetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm &&
            sender is Control { DataContext: ProvidersViewModel.QuickPreset preset })
        {
            vm.Providers.AddFromPresetCommand.Execute(preset);
        }
    }

    void OnSetupWizardClick(object? sender, RoutedEventArgs e) =>
        SetupWizardRequested?.Invoke(this, EventArgs.Empty);
}
