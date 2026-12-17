using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Main;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

public partial class UiTests
{
    [AvaloniaFact]
    public void MainWindowLanguagePickersAndSwapWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var bar = main.FindControl<TranslationOptionsBar>("OptionsBarView")!;
                var sourceBox = bar.FindControl<LanguagePicker>("SourceBox")!;
                var targetBox = bar.FindControl<LanguagePicker>("TargetBox")!;
                var swapBtn = VisualExtensions.GetVisualDescendants(bar)
                    .OfType<IconButton>()
                    .First(b => b.Icon == Material.Icons.MaterialIconKind.ArrowLeftRight);

                var en = main.ViewModel.SourceLanguages.First(l => l.Iso == "en");
                var de = main.ViewModel.TargetLanguages.First(l => l.Iso == "de");
                sourceBox.SelectedItem = en;
                targetBox.SelectedItem = de;
                Pump(6);

                Assert.Equal("en", main.ViewModel.SourceSelected?.Iso);
                Assert.Equal("de", main.ViewModel.TargetSelected?.Iso);

                Assert.True(swapBtn.Command!.CanExecute(swapBtn.CommandParameter));
                swapBtn.Command.Execute(swapBtn.CommandParameter);
                Pump(6);

                Assert.Equal("de", main.ViewModel.SourceSelected?.Iso);
                Assert.Equal("en", main.ViewModel.TargetSelected?.Iso);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindowWorkspaceSecretBannerAndFooterControlsWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var main = services.GetRequiredService<MainWindow>();
            main.Show();
            Pump(10);
            try
            {
                var workspace = main.FindControl<TranslationWorkspace>("WorkspaceView")!;
                var footer = main.FindControl<MainFooter>("FooterView")!;
                var inputBox = workspace.FindControl<TextBox>("InputBox")!;
                var inputHint = workspace.FindControl<TextBlock>("InputHint")!;
                var secretBanner = workspace.FindControl<Border>("SecretWarningBanner")!;
                var clearSecretBtn = workspace.FindControl<Button>("ClearSecretButton")!;
                var translateBtn = footer.FindControl<IconButton>("TranslateButton")!;
                var charCount = footer.FindControl<TextBlock>("CharCount")!;
                var newBtn = VisualExtensions.GetVisualDescendants(footer)
                    .OfType<IconButton>()
                    .First(b => b.Label == "New");

                // Without a provider, Translate button is disabled.
                Assert.False(translateBtn.IsEnabled);
                Assert.True(inputHint.IsVisible);
                Assert.False(secretBanner.IsVisible);

                // Adding a provider enables Translate button.
                settingsService.Mutate(s => s.Providers.Add(new ProviderConfig
                {
                    Name = "p",
                    BaseUrl = "https://example.invalid/v1",
                    Model = "m",
                }));
                main.ViewModel.RefreshProviderLabel();
                Pump(6);
                Assert.True(translateBtn.IsEnabled);

                // Typing into InputBox hides hint, updates CharCount, and triggers secret banner on API key.
                inputBox.Text = "hello sk-1234567890abcdef1234567890abcdef";
                Pump(8);
                Assert.False(inputHint.IsVisible);
                Assert.Contains("41", charCount.Text);
                Assert.True(secretBanner.IsVisible);

                // ClearSecretButton clears source and hides secret banner.
                clearSecretBtn.Command!.Execute(clearSecretBtn.CommandParameter);
                Pump(6);
                Assert.Equal("", inputBox.Text ?? "");
                Assert.False(secretBanner.IsVisible);
                Assert.True(inputHint.IsVisible);

                // New button clears both panes.
                inputBox.Text = "sample";
                main.ViewModel.OutputText = "пример";
                Pump(4);
                newBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(6);
                Assert.Equal("", main.ViewModel.InputText ?? "");
                Assert.Equal("", main.ViewModel.OutputText);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [AvaloniaFact]
    public void MainWindowHistoryFilterSearchClearAndRestoreWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var history = services.GetRequiredService<History>();
            history.Add(new HistoryEntry { Source = "apple", Output = "яблоко", From = "en", To = "ru", Favorite = false });
            history.Add(new HistoryEntry { Source = "banana", Output = "банан", From = "en", To = "ru", Favorite = true });
            history.Add(new HistoryEntry { Source = "cherry", Output = "вишня", From = "en", To = "ru", Favorite = false });

            var main = services.GetRequiredService<MainWindow>();
            main.ViewModel.History.Refresh();
            main.Show();
            Pump(10);
            try
            {
                var sidebar = main.FindControl<HistorySidebar>("SidebarView")!;
                var allTab = sidebar.FindControl<ToggleButton>("AllTab")!;
                var favTab = sidebar.FindControl<ToggleButton>("FavTab")!;
                var searchBox = sidebar.FindControl<TextBox>("HistorySearch")!;
                var clearSearchBtn = sidebar.FindControl<IconButton>("ClearHistorySearchButton")!;
                var list = sidebar.FindControl<ListBox>("HistoryList")!;

                Assert.Equal(3, list.ItemCount);
                Assert.True(allTab.IsChecked);

                // Filter to favorites.
                favTab.Command!.Execute(favTab.CommandParameter);
                Pump(6);
                Assert.True(favTab.IsChecked);
                Assert.Equal(1, list.ItemCount);

                // Back to All.
                allTab.Command!.Execute(allTab.CommandParameter);
                Pump(6);
                Assert.Equal(3, list.ItemCount);

                // Search filters list and shows Clear button.
                searchBox.Text = "cherry";
                Pump(6);
                Assert.Equal(1, list.ItemCount);
                Assert.True(clearSearchBtn.IsVisible);

                // Clear search restores all 3 entries.
                clearSearchBtn.Command!.Execute(clearSearchBtn.CommandParameter);
                Pump(6);
                Assert.Equal("", searchBox.Text ?? "");
                Assert.False(clearSearchBtn.IsVisible);
                Assert.Equal(3, list.ItemCount);

                // Selecting an entry restores its source and output into the workspace.
                list.SelectedIndex = 0;
                Pump(6);
                var selected = Assert.IsType<HistoryEntry>(list.SelectedItem);
                Assert.Equal(selected.Source, main.ViewModel.InputText);
                Assert.Equal(selected.Output, main.ViewModel.OutputText);
            }
            finally
            {
                main.Close();
            }
        });
    }
}
