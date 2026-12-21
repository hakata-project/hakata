using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Hakata.Tests;

public sealed class ToggleSwitchStyleTests
{
    // The generic ":is(Button):not(.caption)" style used to out-rank the bare "ToggleSwitch" selector, painting the
    // whole switch area with the grey button background.
    [AvaloniaFact]
    public void ToggleSwitchAndCheckBox_HaveNoButtonBackground()
    {
        var toggle = new ToggleSwitch { IsChecked = true };
        var check = new CheckBox { IsChecked = true };
        var window = new Window { Content = new StackPanel { Children = { toggle, check } } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(toggle.Background).Color);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(check.Background).Color);
    }
}
