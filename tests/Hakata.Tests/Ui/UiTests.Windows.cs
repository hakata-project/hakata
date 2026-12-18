using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata;

public partial class UiTests
{
    [AvaloniaFact]
    public void ConfirmWindowOkAndCancelResolveExpectedResult()
    {
        var okWin = new ConfirmWindow();
        okWin.Show();
        Pump(6);
        okWin.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(4);
        Assert.True(okWin.completion.Task.IsCompletedSuccessfully);
        Assert.Equal(true, okWin.completion.Task.Result);

        var cancelWin = new ConfirmWindow();
        cancelWin.Show();
        Pump(6);
        cancelWin.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(4);
        Assert.True(cancelWin.completion.Task.IsCompletedSuccessfully);
        Assert.Null(cancelWin.completion.Task.Result);
    }

    [AvaloniaFact]
    public void QuickTranslateLanguagePinTargetAndSwapWork()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            quick.Show();
            Pump(10);
            try
            {
                var vm = Assert.IsType<QuickTranslateViewModel>(quick.DataContext);
                var en = vm.SourceLanguages.First(l => l.Iso == "en");
                var fr = vm.TargetLanguages.First(l => l.Iso == "fr");
                vm.SourceSelected = en;
                vm.TargetSelected = fr;
                Pump(4);

                var pinBtn = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<IconButton>()
                    .First(b => b.Command == vm.TogglePinTargetCommand);
                pinBtn.Command!.Execute(pinBtn.CommandParameter);
                Pump(4);
                Assert.True(vm.IsTargetPinned);
                Assert.Equal("fr", settingsService.Settings.QuickTranslateTargetLang);

                var swapBtn = VisualExtensions.GetVisualDescendants(quick)
                    .OfType<IconButton>()
                    .First(b => b.Command == vm.SwapCommand);
                swapBtn.Command!.Execute(swapBtn.CommandParameter);
                Pump(4);
                Assert.Equal("fr", vm.SourceSelected?.Iso);
                Assert.Equal("en", vm.TargetSelected?.Iso);
            }
            finally
            {
                quick.Close();
            }
        });
    }

    [AvaloniaFact]
    public void ModelsPageTierHeadersAlignWithTierRoutingRowColumns()
    {
        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var settingsService = services.GetRequiredService<SettingsService>();
            settingsService.Settings.Providers =
            [
                new ProviderConfig { Name = "local", BaseUrl = "http://localhost:11434/v1", Model = "translategemma:4b" }
            ];
            settingsService.Settings.SettingsTab = 1;
            var win = services.GetRequiredService<SettingsWindow>();
            win.Show();
            Pump(10);
            try
            {
                var modelsPage = win.FindControl<Hakata.Views.Settings.ModelsPage>("ModelsPageView");
                Assert.NotNull(modelsPage);
                var headerGrid = VisualExtensions.GetVisualDescendants(modelsPage!)
                    .OfType<Grid>()
                    .First(g => g.Classes.Contains("fieldRow") && g.FindAncestorOfType<TierRoutingRow>() is null);
                var firstRow = VisualExtensions.GetVisualDescendants(modelsPage!)
                    .OfType<TierRoutingRow>()
                    .First();
                var rowGrid = VisualExtensions.GetVisualDescendants(firstRow)
                    .OfType<Grid>()
                    .First(g => g.Classes.Contains("fieldRow"));

                var headerTier = headerGrid.Children.OfType<TextBlock>().First(c => Grid.GetColumn(c) == 0);
                var headerModel = VisualExtensions.GetVisualDescendants(headerGrid).OfType<TextBlock>().First(t => t.Text == Loc.T("Settings_Common_Model_Label"));
                var headerEffort = headerGrid.Children.OfType<TextBlock>().First(c => Grid.GetColumn(c) == 2);

                var rowTier = rowGrid.Children.OfType<StackPanel>().First(c => Grid.GetColumn(c) == 0);
                var rowModel = VisualExtensions.GetVisualDescendants(rowGrid).OfType<ModelPicker>().First();
                var rowModelBox = VisualExtensions.GetVisualDescendants(rowModel).OfType<TextBox>().First();
                var rowEffort = rowGrid.Children.OfType<SearchablePicker>().First(c => Grid.GetColumn(c) == 2);
                var rowEffortBtn = VisualExtensions.GetVisualDescendants(rowEffort).OfType<Button>().First();

                double LeftX(Visual v) => v.TranslatePoint(new Point(0, 0), modelsPage!)!.Value.X;
                double RightX(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width, 0), modelsPage!)!.Value.X;

                var report = $"HeaderGrid=[{LeftX(headerGrid):F1}..{RightX(headerGrid):F1}] RowGrid=[{LeftX(rowGrid):F1}..{RightX(rowGrid):F1}] | " +
                             $"Tier: {LeftX(headerTier):F1} vs {LeftX(rowTier):F1} | " +
                             $"Model: {LeftX(headerModel):F1}..{RightX(headerModel):F1} vs {LeftX(rowModelBox):F1}..{RightX(rowModelBox):F1} | " +
                             $"Effort: {LeftX(headerEffort):F1}..{RightX(headerEffort):F1} vs {LeftX(rowEffortBtn):F1}..{RightX(rowEffortBtn):F1}";

                Assert.True(Math.Abs(LeftX(headerTier) - LeftX(rowTier)) <= 0.5, report);
                Assert.True(Math.Abs(LeftX(headerModel) - LeftX(rowModelBox)) <= 0.5, report);
                Assert.True(Math.Abs(LeftX(headerEffort) - LeftX(rowEffortBtn)) <= 0.5, report);
                Assert.True(Math.Abs(RightX(headerEffort) - RightX(rowEffortBtn)) <= 0.5, report);
            }
            finally
            {
                win.Close();
            }
        });
    }
}
