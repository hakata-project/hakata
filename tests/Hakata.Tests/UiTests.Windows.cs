using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Hakata.Controls;
using Hakata.Infrastructure;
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
}
