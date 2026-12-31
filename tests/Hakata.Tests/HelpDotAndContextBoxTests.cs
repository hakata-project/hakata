using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Models;
using Hakata.Views.Main;
using Hakata.Views.Settings;
using Xunit;

namespace Hakata.Tests;

public sealed class HelpDotAndContextBoxTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void HelpDot_DoesNotInheritGenericButtonChrome(bool darkTheme)
    {
        var dot = new HelpDot { Explanation = "Explains the field" };
        var row = new SettingsRow { Title = "Model", HelpExplanation = "Leave empty to use provider default" };
        var bar = new TranslationOptionsBar();
        Assert.IsType<Border>(bar.FindControl<Border>("OptionsPanel")).IsVisible = true;
        var window = new Window
        {
            RequestedThemeVariant = darkTheme ? ThemeVariant.Dark : ThemeVariant.Light,
            Width = 900,
            Height = 400,
            Content = new StackPanel { Children = { dot, row, bar } },
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.TryFindResource("TextFaint", window.ActualThemeVariant, out var faintObj));
            var faint = Assert.IsAssignableFrom<ISolidColorBrush>(faintObj);
            var rowDot = row.GetVisualDescendants().OfType<HelpDot>().Single();
            var contextDot = bar.GetVisualDescendants().OfType<HelpDot>().Single();
            foreach (var target in new[] { dot, rowDot, contextDot })
            {
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(target.Background).Color);
                Assert.Equal(new Thickness(0), target.BorderThickness);
                Assert.Equal(new Thickness(0), target.Padding);
                Assert.Equal(11, target.FontSize);
                Assert.Equal(new CornerRadius(12), target.CornerRadius);
                Assert.Equal(faint.Color, Assert.IsAssignableFrom<ISolidColorBrush>(target.Foreground).Color);
                Assert.InRange(target.Bounds.Width, 1, 24);
                Assert.InRange(target.Bounds.Height, 1, 24);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ButtonSubclasses_KeepTheirOwnStylesOverGenericButtonRule()
    {
        var toggle = new ToggleButton { Content = "Plain" };
        var disclosure = new DisclosureToggle { Label = "More" };
        var numeric = new NumericUpDown { Value = 5 };
        var glossary = new GlossaryPage();
        var glossaryList = Assert.IsType<ListBox>(glossary.FindControl<ListBox>("GlossaryList"));
        glossaryList.ItemsSource = new[]
        {
            new GlossaryEntry { Enabled = true, Source = "API", Target = "API" },
        };
        glossaryList.IsVisible = true;

        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = new StackPanel { Children = { toggle, disclosure, numeric, glossary } },
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.TryFindResource("TextMuted", window.ActualThemeVariant, out var mutedObj));
            var muted = Assert.IsAssignableFrom<ISolidColorBrush>(mutedObj);
            Assert.Equal(muted.Color, Assert.IsAssignableFrom<ISolidColorBrush>(toggle.Foreground).Color);

            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(disclosure.Background).Color);
            Assert.Equal(new Thickness(0), disclosure.BorderThickness);
            Assert.Equal(muted.Color, Assert.IsAssignableFrom<ISolidColorBrush>(disclosure.Foreground).Color);

            var repeatButtons = numeric.GetVisualDescendants().OfType<RepeatButton>().ToList();
            Assert.NotEmpty(repeatButtons);
            foreach (var rb in repeatButtons)
            {
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(rb.Background).Color);
            }
            var decrease = Assert.Single(repeatButtons, rb => rb.Name == "PART_DecreaseButton");
            var increase = Assert.Single(repeatButtons, rb => rb.Name == "PART_IncreaseButton");
            Assert.Equal(new CornerRadius(0, 5, 5, 0), decrease.CornerRadius);
            Assert.Equal(new CornerRadius(0), increase.CornerRadius);

            var glossaryCheck = glossaryList.GetVisualDescendants().OfType<CheckBox>().First();
            Assert.Equal(new Thickness(0), glossaryCheck.Padding);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ContextBox_ClearButton_IsVerticallyCenteredForSingleMultiAndOverflowText()
    {
        var bar = new TranslationOptionsBar();
        var optionsPanel = Assert.IsType<Border>(bar.FindControl<Border>("OptionsPanel"));
        var contextBox = Assert.IsType<TextBox>(bar.FindControl<TextBox>("ContextBox"));
        var clearButton = Assert.IsType<IconButton>(bar.FindControl<IconButton>("ClearContextButton"));

        optionsPanel.IsVisible = true;
        contextBox.Text = "";
        clearButton.IsVisible = false;

        var window = new Window
        {
            Width = 900,
            Height = 400,
            Content = bar,
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(clearButton.IsVisible);

            contextBox.Text = "Discord Developer chat";
            clearButton.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            AssertCentered(window, contextBox, clearButton, checkTextCenter: true);

            // Multi-line text stays top-aligned inside ContextBox while the clear button stays vertically centered.
            contextBox.Text = "Line one\nLine two\nLine three";
            Dispatcher.UIThread.RunJobs();

            Assert.True(contextBox.Bounds.Height > 40, $"Expected multi-line ContextBox height > 40, got {contextBox.Bounds.Height}");
            AssertCentered(window, contextBox, clearButton, checkTextCenter: false);

            // Overflowing text hits MaxHeight=76 and still keeps text top-aligned and clear button centered.
            contextBox.Text = "Line 1\nLine 2\nLine 3\nLine 4\nLine 5\nLine 6";
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(76, contextBox.Bounds.Height, precision: 1);
            AssertCentered(window, contextBox, clearButton, checkTextCenter: false);
        }
        finally
        {
            window.Close();
        }
    }

    static void AssertCentered(Window window, TextBox contextBox, IconButton clearButton, bool checkTextCenter)
    {
        var boxTopLeft = contextBox.TranslatePoint(new Point(0, 0), window)!.Value;
        var clearTopLeft = clearButton.TranslatePoint(new Point(0, 0), window)!.Value;
        var textPresenter = contextBox.GetVisualDescendants().OfType<TextPresenter>().First();
        var textTopLeft = textPresenter.TranslatePoint(new Point(0, 0), window)!.Value;

        var boxCenterY = boxTopLeft.Y + contextBox.Bounds.Height / 2;
        var clearCenterY = clearTopLeft.Y + clearButton.Bounds.Height / 2;
        var textCenterY = textTopLeft.Y + textPresenter.Bounds.Height / 2;
        var boxRight = boxTopLeft.X + contextBox.Bounds.Width;
        var clearRight = clearTopLeft.X + clearButton.Bounds.Width;
        var textRight = textTopLeft.X + textPresenter.Bounds.Width;

        var diag = $"box=({boxTopLeft.X:F1},{boxTopLeft.Y:F1}, w={contextBox.Bounds.Width:F1}, h={contextBox.Bounds.Height:F1}, centerY={boxCenterY:F1}), " +
                   $"text=({textTopLeft.X:F1},{textTopLeft.Y:F1}, w={textPresenter.Bounds.Width:F1}, h={textPresenter.Bounds.Height:F1}, centerY={textCenterY:F1}), " +
                   $"clear=({clearTopLeft.X:F1},{clearTopLeft.Y:F1}, w={clearButton.Bounds.Width:F1}, h={clearButton.Bounds.Height:F1}, centerY={clearCenterY:F1})";

        Assert.True(Math.Abs(clearCenterY - boxCenterY) <= 1.5, $"ClearContextButton not centered in ContextBox: {diag}");
        Assert.True(clearTopLeft.Y >= boxTopLeft.Y + 3.0, $"ClearContextButton too close to top border: {diag}");
        Assert.True(textRight <= clearTopLeft.X + 0.5, $"TextPresenter overlaps ClearContextButton: {diag}");
        Assert.True(clearRight <= boxRight - 3.0, $"ClearContextButton too close to right border: {diag}");
        if (checkTextCenter)
        {
            Assert.True(Math.Abs(textCenterY - boxCenterY) <= 1.5, $"Single-line text not centered in ContextBox: {diag}");
            Assert.True(Math.Abs(clearCenterY - textCenterY) <= 1.5, $"ClearContextButton not aligned with text: {diag}");
        }
        else
        {
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Top, contextBox.VerticalContentAlignment);
            Assert.InRange(textTopLeft.Y - boxTopLeft.Y, 6.0, 10.0);
        }
    }
}
