using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Path = System.IO.Path;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata.Tests;

/// <summary>
/// Black-box acceptance and visual-regression tests for Hakata's custom Linux CSD
/// (<see cref="WindowDrawnDecorations"/>), palette fidelity, state transitions,
/// bottom-corner clipping (<c>WindowChromeHelper</c>), and 7+2 window coverage.
/// </summary>
public sealed class WindowDecorationsTests : SelfTestBase
{
    static readonly string[] StandardWindowFiles =
    [
        "MainWindow.axaml",
        "SettingsWindow.axaml",
        "OnboardingWindow.axaml",
        "UpdaterWindow.axaml",
        "ProfilePickerWindow.axaml",
        "PasswordWindow.axaml",
        "ConfirmWindow.axaml",
    ];

    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "hakata.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate hakata.sln from " + AppContext.BaseDirectory);
    }

    // -------------------------------------------------------------------------
    // R1: Configuration & Automatic SSD/CSD Negotiation Invariants
    // -------------------------------------------------------------------------

    // On the UI thread: session changes notify any settings view model an earlier UI test left alive.
    [AvaloniaFact]
    public void Configuration_PreservesWaylandAndAutomaticSsdCsdNegotiation()
    {
        var root = FindRepoRoot();
        var srcDir = Path.Combine(root, "src", "hakata");

        var csproj = File.ReadAllText(Path.Combine(srcDir, "hakata.csproj"));
        Assert.Contains("Avalonia.Wayland", csproj, StringComparison.Ordinal);

        var programCs = File.ReadAllText(Path.Combine(srcDir, "Program.cs"));
        Assert.Contains(".UseWayland()", programCs, StringComparison.Ordinal);
        Assert.DoesNotContain("ExtendClientAreaToDecorationsHint", programCs, StringComparison.Ordinal);

        var appAxaml = File.ReadAllText(Path.Combine(srcDir, "App.axaml"));
        Assert.Contains("avares://hakata/Styles/WindowDecorations.axaml", appAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ExtendClientAreaToDecorationsHint", appAxaml, StringComparison.Ordinal);

        var baseControls = File.ReadAllText(Path.Combine(srcDir, "Styles", "BaseControls.axaml"));
        Assert.Contains(":is(Button):not(.caption)", baseControls, StringComparison.Ordinal);

        foreach (var file in StandardWindowFiles)
        {
            var axaml = File.ReadAllText(Path.Combine(srcDir, "Views", file));
            Assert.DoesNotContain("ExtendClientAreaToDecorationsHint=\"True\"", axaml, StringComparison.Ordinal);
            Assert.DoesNotContain("WindowDecorations=\"None\"", axaml, StringComparison.Ordinal);
        }

        var confirmAxaml = File.ReadAllText(Path.Combine(srcDir, "Views", "ConfirmWindow.axaml"));
        Assert.Contains("CanMinimize=\"False\"", confirmAxaml, StringComparison.Ordinal);

        foreach (var frameless in new[] { "QuickTranslateWindow.axaml", "QuickStatusToastWindow.axaml" })
        {
            var axaml = File.ReadAllText(Path.Combine(srcDir, "Views", frameless));
            Assert.Contains("WindowDecorations=\"None\"", axaml, StringComparison.Ordinal);
            Assert.Contains("ExtendClientAreaToDecorationsHint=\"True\"", axaml, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // R2: Theme Resource & WindowDrawnDecorations Template Contract
    // -------------------------------------------------------------------------

    [AvaloniaFact]
    public void ThemeAndTemplate_ResolveCustomDrawnDecorationsAndOmitFullScreen()
    {
        var app = Application.Current!;
        Assert.True(app.TryFindResource(typeof(WindowDrawnDecorations), out var themeObj));
        var theme = Assert.IsType<ControlTheme>(themeObj);
        Assert.Equal(typeof(WindowDrawnDecorations), theme.TargetType);

        Assert.True(app.TryFindResource("HakataDrawnCaptionButton", out var btnThemeObj));
        var btnTheme = Assert.IsType<ControlTheme>(btnThemeObj);
        Assert.Equal(typeof(Button), btnTheme.TargetType);

        using var csd = new ManagedDecorationsScope();
        var window = CreateProbeWindow();
        try
        {
            window.Show();
            Pump(6);

            var host = GetTopLevelHost(window);
            var chrome = InspectChrome(host);

            Assert.NotNull(chrome.Decorations);
            Assert.Equal(34.0, chrome.Decorations!.DefaultTitleBarHeight);
            Assert.Equal(new Thickness(1), chrome.Decorations.DefaultFrameThickness);
            Assert.Equal(new Thickness(8), chrome.Decorations.DefaultShadowThickness);

            Assert.NotNull(chrome.TitleBar);
            Assert.NotNull(chrome.TitleBar!.Background);
            Assert.Equal(WindowDecorationsElementRole.TitleBar, WindowDecorationProperties.GetElementRole(chrome.TitleBar));

            Assert.NotNull(chrome.TitleBarFrame);
            Assert.NotNull(chrome.TitleTextPanel);
            Assert.NotNull(chrome.OverlayPanel);

            Assert.NotNull(chrome.WindowBorder);
            Assert.False(chrome.WindowBorder!.IsHitTestVisible);
            Assert.NotNull(chrome.WindowOverlayBorder);
            Assert.False(chrome.WindowOverlayBorder!.IsHitTestVisible);

            Assert.NotNull(chrome.MinimizeButton);
            Assert.Equal(WindowDecorationsElementRole.MinimizeButton, WindowDecorationProperties.GetElementRole(chrome.MinimizeButton!));
            Assert.Contains("caption", chrome.MinimizeButton!.Classes);

            Assert.NotNull(chrome.MaximizeButton);
            Assert.Equal(WindowDecorationsElementRole.MaximizeButton, WindowDecorationProperties.GetElementRole(chrome.MaximizeButton!));
            Assert.Contains("caption", chrome.MaximizeButton!.Classes);

            Assert.NotNull(chrome.CloseButton);
            Assert.Equal(WindowDecorationsElementRole.CloseButton, WindowDecorationProperties.GetElementRole(chrome.CloseButton!));
            Assert.Contains("caption", chrome.CloseButton!.Classes);
            Assert.Contains("close", chrome.CloseButton.Classes);

            Assert.Null(chrome.FullScreenButton);

            foreach (var btn in new[] { chrome.MinimizeButton, chrome.MaximizeButton, chrome.CloseButton })
            {
                Assert.Equal(new Thickness(0), btn!.BorderThickness);
                var root = FindPart<Border>(btn, "PART_Root");
                Assert.NotNull(root);
                Assert.Equal(24.0, root!.Width);
                Assert.Equal(24.0, root.Height);
                Assert.Equal(new CornerRadius(12), root.CornerRadius);

                var captionPresenter = FindPart<ContentPresenter>(btn, "PART_CaptionContent");
                Assert.NotNull(captionPresenter);
                var fluentPresenter = FindPart<ContentPresenter>(btn, "PART_ContentPresenter");
                Assert.Null(fluentPresenter);
            }
        }
        finally
        {
            CloseSafely(window);
        }
    }

    // -------------------------------------------------------------------------
    // R2: Light & Dark Palette + Caption Hover/Pressed States
    // -------------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void ThemePalette_LightAndDark_MatchHakataTokensAndCaptionStates(string variantName)
    {
        var palette = PaletteFor(variantName);
        using var themeScope = new ThemeVariantScope(palette.Variant);
        using var csd = new ManagedDecorationsScope();

        var window = CreateProbeWindow();
        try
        {
            window.Show();
            Pump(6);

            Assert.Equal(palette.Variant, window.ActualThemeVariant);

            var chrome = InspectChrome(GetTopLevelHost(window));
            Assert.Equal(palette.PanelBg, BrushColor(chrome.TitleBar!.Background));
            Assert.Equal(palette.Line, BrushColor(chrome.WindowBorder!.BorderBrush));
            Assert.Equal(palette.Line, BrushColor(chrome.WindowOverlayBorder!.BorderBrush));
            var divider = VisualExtensions.GetVisualDescendants(chrome.TitleBar!)
                .OfType<Border>()
                .FirstOrDefault(b => b.VerticalAlignment == VerticalAlignment.Bottom && Math.Abs(b.Height - 1.0) < 0.1);
            var dividerBrush = divider?.Background ?? chrome.TitleBarFrame!.BorderBrush;
            Assert.Equal(palette.LineSoft, BrushColor(dividerBrush));
            Assert.Equal(palette.PageBg, BrushColor(chrome.WindowBorder.Background));

            var titleText = VisualExtensions.GetVisualDescendants(chrome.TitleTextPanel!)
                .OfType<TextBlock>()
                .FirstOrDefault();
            Assert.NotNull(titleText);
            Assert.Equal(palette.TextMain, BrushColor(titleText!.Foreground));

            if (variantName == "Dark")
            {
                Assert.NotEqual(Color.FromRgb(0, 0, 0), BrushColor(chrome.TitleBar.Background));
                Assert.NotEqual(Color.FromRgb(255, 255, 255), BrushColor(chrome.WindowBorder.BorderBrush));
                Assert.NotEqual(Color.FromRgb(255, 255, 255), BrushColor(chrome.WindowOverlayBorder.BorderBrush));
            }

            // Caption buttons: rest -> :pointerover -> :pressed without BaseControls bleed
            VerifyCaptionButtonStates(chrome.MinimizeButton!, palette.TextMuted, palette.ControlBg, palette.TextMain, palette.Line, palette.TextMain);
            VerifyCaptionButtonStates(chrome.MaximizeButton!, palette.TextMuted, palette.ControlBg, palette.TextMain, palette.Line, palette.TextMain);
            VerifyCaptionButtonStates(chrome.CloseButton!, palette.TextMuted, palette.Danger, palette.DangerText, palette.DangerPressed, palette.DangerText);
        }
        finally
        {
            CloseSafely(window);
        }
    }

    static void VerifyCaptionButtonStates(
        Button button,
        Color restFg,
        Color hoverBg,
        Color hoverFg,
        Color pressedBg,
        Color pressedFg)
    {
        var root = FindPart<Border>(button, "PART_Root");
        Assert.NotNull(root);
        var pseudo = (IPseudoClasses)button.Classes;

        try
        {
            pseudo.Set(":pointerover", false);
            pseudo.Set(":pressed", false);
            Pump(2);
            Assert.Equal(0, BrushColor(root!.Background).A);
            Assert.Equal(restFg, BrushColor(TextElement.GetForeground(root)));

            pseudo.Set(":pointerover", true);
            Pump(2);
            Assert.Equal(hoverBg, BrushColor(root.Background));
            Assert.Equal(hoverFg, BrushColor(TextElement.GetForeground(root)));

            pseudo.Set(":pressed", true);
            Pump(2);
            Assert.Equal(pressedBg, BrushColor(root.Background));
            Assert.Equal(pressedFg, BrushColor(TextElement.GetForeground(root)));
        }
        finally
        {
            pseudo.Set(":pressed", false);
            pseudo.Set(":pointerover", false);
        }
    }

    // -------------------------------------------------------------------------
    // R2: Pseudo-Class & State Transitions
    // -------------------------------------------------------------------------

    [AvaloniaFact]
    public void StateTransitions_NormalMaximizedDisabledAndNone_UpdateChromeAndButtons()
    {
        using var csd = new ManagedDecorationsScope();
        var window = CreateProbeWindow();
        try
        {
            window.Show();
            Pump(6);

            var host = GetTopLevelHost(window);
            var chrome = InspectChrome(host);
            var decorations = chrome.Decorations!;
            var proxy = csd.LastProxy!;

            // :normal:has-border
            Assert.Contains(":normal", decorations.Classes);
            Assert.Contains(":has-border", decorations.Classes);
            Assert.Contains(":has-shadow", decorations.Classes);
            Assert.Contains(":has-titlebar", decorations.Classes);
            Assert.Equal(new CornerRadius(10), chrome.WindowBorder!.CornerRadius);
            Assert.Equal(new CornerRadius(10), chrome.WindowOverlayBorder!.CornerRadius);
            Assert.True(chrome.WindowBorder.BoxShadow.Count > 0);
            Assert.Equal(new Thickness(1, 1, 1, 0), chrome.TitleBarFrame!.Margin);
            Assert.Equal(new CornerRadius(9, 9, 0, 0), chrome.TitleBarFrame.CornerRadius);
            Assert.Equal(new Thickness(1, 1, 1, 0), chrome.TitleTextPanel!.Margin);
            Assert.Equal(new Thickness(0, 1, 9, 0), chrome.OverlayPanel!.Margin);
            Assert.True(chrome.MinimizeButton!.IsVisible);
            Assert.True(chrome.MaximizeButton!.IsVisible);
            Assert.True(chrome.CloseButton!.IsVisible);

            var normalMaxIcon = GetVisibleIconSignature(chrome.MaximizeButton);

            // :maximized
            window.WindowState = WindowState.Maximized;
            Pump(6);
            Assert.Contains(":maximized", decorations.Classes);
            Assert.False(decorations.HasShadow);
            Assert.False(decorations.HasBorder);
            Assert.True(decorations.HasTitleBar);
            Assert.False(chrome.WindowBorder.IsVisible);
            Assert.False(chrome.WindowOverlayBorder.IsVisible);
            Assert.Equal(new CornerRadius(0), chrome.WindowBorder.CornerRadius);
            Assert.Equal(new CornerRadius(0), chrome.WindowOverlayBorder.CornerRadius);
            Assert.Equal(new Thickness(0), chrome.TitleBarFrame.Margin);
            Assert.Equal(new CornerRadius(0), chrome.TitleBarFrame.CornerRadius);
            Assert.Equal(new Thickness(0), chrome.TitleTextPanel.Margin);
            Assert.Equal(new Thickness(0, 0, 8, 0), chrome.OverlayPanel.Margin);

            var maximizedRestoreIcon = GetVisibleIconSignature(chrome.MaximizeButton);
            Assert.NotEqual(normalMaxIcon, maximizedRestoreIcon);

            // Back to :normal
            window.WindowState = WindowState.Normal;
            Pump(6);
            Assert.Contains(":normal", decorations.Classes);
            Assert.Equal(normalMaxIcon, GetVisibleIconSignature(chrome.MaximizeButton));

            // :disabled via CanMinimize = false
            window.CanMinimize = false;
            Pump(4);
            Assert.False(chrome.MinimizeButton.IsEnabled);
            Assert.False(chrome.MinimizeButton.IsVisible);

            window.CanMinimize = true;
            Pump(4);
            Assert.True(chrome.MinimizeButton.IsEnabled);
            Assert.True(chrome.MinimizeButton.IsVisible);

            // :not(:has-minimize) via AllowedWindowActions (Maximize=1 | Fullscreen=2 | Minimize=4)
            proxy.SetAllowedActionBits(1 | 2);
            Pump(4);
            Assert.DoesNotContain(":has-minimize", decorations.Classes);
            Assert.False(chrome.MinimizeButton.IsVisible);

            proxy.SetAllowedActionBits(1 | 2 | 4);
            Pump(4);
            Assert.Contains(":has-minimize", decorations.Classes);
            Assert.True(chrome.MinimizeButton.IsVisible);

            // :disabled via CanResize = false (coerces CanMaximize = false)
            window.CanResize = false;
            Pump(4);
            Assert.False(chrome.MaximizeButton.IsEnabled);
            Assert.False(chrome.MaximizeButton.IsVisible);

            window.CanResize = true;
            Pump(4);
            Assert.True(chrome.MaximizeButton.IsEnabled);
            Assert.True(chrome.MaximizeButton.IsVisible);

            // :not(:has-maximize) via AllowedWindowActions
            proxy.SetAllowedActionBits(2 | 4);
            Pump(4);
            Assert.DoesNotContain(":has-maximize", decorations.Classes);
            Assert.False(chrome.MaximizeButton.IsVisible);

            proxy.SetAllowedActionBits(1 | 2 | 4);
            Pump(4);
            Assert.Contains(":has-maximize", decorations.Classes);
            Assert.True(chrome.MaximizeButton.IsVisible);

            // WindowDecorations.None
            window.WindowDecorations = WindowDecorations.None;
            Pump(6);
            Assert.False(decorations.HasBorder);
            Assert.False(decorations.HasTitleBar);
            Assert.False(decorations.HasShadow);
            Assert.False(chrome.WindowBorder.IsVisible);
            Assert.Equal(0, BrushColor(chrome.WindowBorder.Background).A);
            Assert.False(chrome.WindowOverlayBorder.IsVisible);
            Assert.False(chrome.TitleBarFrame.IsVisible);
            Assert.False(chrome.TitleTextPanel.IsVisible);
            Assert.False(chrome.OverlayPanel.IsVisible);
            Assert.Null(window.Clip);
        }
        finally
        {
            CloseSafely(window);
        }
    }

    // -------------------------------------------------------------------------
    // R3: All 7 Windows + 2 Frameless Windows + Skia RenderTargetBitmap
    // -------------------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void AllSevenStandardWindows_CsdTopLevelHostAndSkiaPixels_RenderCleanly(string variantName)
    {
        var palette = PaletteFor(variantName);
        using var themeScope = new ThemeVariantScope(palette.Variant);
        using var csd = new ManagedDecorationsScope();

        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            services.GetRequiredService<SettingsService>().Settings.Theme =
                variantName == "Dark" ? ThemeMode.Dark : ThemeMode.Light;
            Application.Current!.RequestedThemeVariant = palette.Variant;

            var cases = new (string Name, Func<Window> Create, bool ExpectMin, bool ExpectMax)[]
            {
                ("MainWindow", () => services.GetRequiredService<MainWindow>(), true, true),
                ("SettingsWindow", () => services.GetRequiredService<SettingsWindow>(), true, true),
                ("OnboardingWindow", () => new OnboardingWindow(), true, false),
                ("UpdaterWindow", () => new UpdaterWindow(new UpdateViewModel(new UpdateResponse("v1.5.1", "https://example.com", "notes"), new AppMetadata())), true, true),
                ("ProfilePickerWindow", () => new ProfilePickerWindow(), true, false),
                ("PasswordWindow", () => new PasswordWindow(), true, false),
                ("ConfirmWindow", () => new ConfirmWindow(), false, false),
            };

            foreach (var (name, create, expectMin, expectMax) in cases)
            {
                var window = create();
                try
                {
                    window.Show();
                    Pump(8);

                    var host = GetTopLevelHost(window);
                    var chrome = InspectChrome(host);

                    Assert.True(chrome.Decorations is not null, $"{name}: WindowDrawnDecorations not mounted");
                    Assert.Null(chrome.FullScreenButton);
                    Assert.True(chrome.TitleBarFrame!.IsVisible, $"{name}: TitleBarFrame hidden");
                    Assert.True(chrome.WindowBorder!.IsVisible, $"{name}: WindowBorder hidden");
                    Assert.True(chrome.WindowOverlayBorder!.IsVisible, $"{name}: WindowOverlayBorder hidden");

                    Assert.Equal(expectMin, chrome.MinimizeButton!.IsVisible);
                    Assert.Equal(expectMax, chrome.MaximizeButton!.IsVisible);
                    Assert.True(chrome.CloseButton!.IsVisible, $"{name}: CloseButton must be visible");

                    Assert.NotNull(window.Clip);

                    using var rendered = RenderHostToBytes(host);
                    var borderRect = TranslateBounds(chrome.WindowBorder, host);

                    // Titlebar sample (right-of-center above centered text, left of caption buttons) must be PanelBg
                    var titleX = (int)(borderRect.X + borderRect.Width * 0.62);
                    var titleY = (int)(borderRect.Y + 5);
                    AssertColorNear(palette.PanelBg, rendered.GetPixel(titleX, titleY), 3, $"{name} ({variantName}) titlebar");

                    // Outer corners of the 10px rounded border rect must NOT be opaque (clipped cleanly, shadow alpha < 255)
                    var bx0 = (int)Math.Floor(borderRect.X);
                    var by0 = (int)Math.Floor(borderRect.Y);
                    var bx1 = Math.Min(rendered.Width - 1, (int)Math.Ceiling(borderRect.Right) - 1);
                    var by1 = Math.Min(rendered.Height - 1, (int)Math.Ceiling(borderRect.Bottom) - 1);

                    Assert.True(rendered.GetPixel(bx0, by0).A < 255, $"{name}: top-left outer corner not rounded/clipped");
                    Assert.True(rendered.GetPixel(bx1, by0).A < 255, $"{name}: top-right outer corner not rounded/clipped");
                    Assert.True(rendered.GetPixel(bx0, by1).A < 255, $"{name}: bottom-left outer corner leaked past clip");
                    Assert.True(rendered.GetPixel(bx1, by1).A < 255, $"{name}: bottom-right outer corner leaked past clip");

                    // Bottom center interior pixel must be opaque (page/footer content intact)
                    var interiorBottom = rendered.GetPixel((int)(borderRect.X + borderRect.Width * 0.5), Math.Max(0, by1 - 3));
                    Assert.Equal(255, interiorBottom.A);
                }
                finally
                {
                    CloseSafely(window);
                }
            }

            // Maximized Skia check on MainWindow: square corners, opaque (0,0) & (W-1,H-1), Clip == null
            var mainWin = services.GetRequiredService<MainWindow>();
            try
            {
                mainWin.WindowState = WindowState.Maximized;
                mainWin.Show();
                Pump(8);

                var host = GetTopLevelHost(mainWin);
                var chrome = InspectChrome(host);
                Assert.Null(mainWin.Clip);
                Assert.False(chrome.WindowBorder!.IsVisible);

                using var maxRendered = RenderHostToBytes(host);
                AssertColorNear(palette.PanelBg, maxRendered.GetPixel(0, 0), 3, $"MainWindow maximized ({variantName}) top-left");
                Assert.Equal(255, maxRendered.GetPixel(maxRendered.Width - 1, maxRendered.Height - 1).A);
            }
            finally
            {
                CloseSafely(mainWin);
            }
        });
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void FramelessWindows_QuickTranslateAndStatusToast_HaveNullClipAndTransparentChrome(string variantName)
    {
        var palette = PaletteFor(variantName);
        using var themeScope = new ThemeVariantScope(palette.Variant);
        using var csd = new ManagedDecorationsScope();

        WithTempHome(_ =>
        {
            using var services = AppServices.Create();
            var quick = services.GetRequiredService<QuickTranslateWindow>();
            var toast = new QuickStatusToastWindow();
            try
            {
                quick.Show();
                Pump(8);

                var quickHost = GetTopLevelHost(quick);
                var quickChrome = InspectChrome(quickHost);
                Assert.Null(quick.Clip);
                Assert.NotNull(quickChrome.Decorations);
                Assert.False(quickChrome.Decorations!.HasBorder);
                Assert.False(quickChrome.Decorations.HasTitleBar);
                Assert.False(quickChrome.Decorations.HasShadow);
                Assert.False(quickChrome.WindowBorder!.IsVisible);
                Assert.Equal(0, BrushColor(quickChrome.WindowBorder.Background).A);
                Assert.False(quickChrome.WindowOverlayBorder!.IsVisible);
                Assert.False(quickChrome.TitleBarFrame!.IsVisible);

                using (var quickPixels = RenderHostToBytes(quickHost))
                {
                    Assert.Equal(0, quickPixels.GetPixel(0, 0).A);
                    Assert.Equal(0, quickPixels.GetPixel(quickPixels.Width - 1, 0).A);
                    Assert.Equal(0, quickPixels.GetPixel(0, quickPixels.Height - 1).A);
                    Assert.Equal(0, quickPixels.GetPixel(quickPixels.Width - 1, quickPixels.Height - 1).A);
                }

                toast.ShowBusy("Translating...", new PixelPoint(120, 120));
                Pump(8);

                var toastHost = GetTopLevelHost(toast);
                var toastChrome = InspectChrome(toastHost);
                Assert.Null(toast.Clip);
                Assert.NotNull(toastChrome.Decorations);
                Assert.False(toastChrome.WindowBorder!.IsVisible);
                Assert.Equal(0, BrushColor(toastChrome.WindowBorder.Background).A);

                using (var toastPixels = RenderHostToBytes(toastHost))
                {
                    Assert.Equal(0, toastPixels.GetPixel(0, 0).A);
                    Assert.Equal(0, toastPixels.GetPixel(toastPixels.Width - 1, toastPixels.Height - 1).A);
                }
            }
            finally
            {
                CloseSafely(toast);
                CloseSafely(quick);
            }
        });
    }

    // -------------------------------------------------------------------------
    // R1 / R2: WindowChromeHelper Caching & SSD / Fullscreen / None Transitions
    // -------------------------------------------------------------------------

    [AvaloniaFact]
    public void WindowChromeHelper_CachesClipAndClearsOnSsdFullscreenMaximizedAndNone()
    {
        using var csd = new ManagedDecorationsScope();
        var window = CreateProbeWindow();
        try
        {
            window.Show();
            Pump(6);

            var proxy = csd.LastProxy!;
            var initialClip = window.Clip;
            Assert.NotNull(initialClip);

            // Re-layout with unchanged geometry must keep the exact cached Geometry instance
            window.InvalidateMeasure();
            window.InvalidateArrange();
            Pump(4);
            Assert.Same(initialClip, window.Clip);

            // Resizing must rebuild the cached Geometry
            window.Width += 50;
            Pump(6);
            var resizedClip = window.Clip;
            Assert.NotNull(resizedClip);
            Assert.NotSame(initialClip, resizedClip);

            // Maximized -> null
            window.WindowState = WindowState.Maximized;
            Pump(6);
            Assert.Null(window.Clip);

            window.WindowState = WindowState.Normal;
            Pump(6);
            Assert.NotNull(window.Clip);

            // Minimized -> null, Normal -> restored
            window.WindowState = WindowState.Minimized;
            Pump(4);
            Assert.Null(window.Clip);

            window.WindowState = WindowState.Normal;
            Pump(6);
            Assert.NotNull(window.Clip);

            // FullScreen -> null
            window.WindowState = WindowState.FullScreen;
            Pump(6);
            Assert.Null(window.Clip);

            window.WindowState = WindowState.Normal;
            Pump(6);
            Assert.NotNull(window.Clip);

            // WindowDecorations.None -> null
            window.WindowDecorations = WindowDecorations.None;
            Pump(6);
            Assert.Null(window.Clip);

            window.WindowDecorations = WindowDecorations.Full;
            Pump(6);
            Assert.NotNull(window.Clip);

            // Switching to SSD (NeedsManagedDecorations = false) removes WindowDrawnDecorations and clears Clip
            proxy.SetNeedsManagedDecorations(false);
            Pump(6);
            Assert.Null(window.Clip);
            var host = GetTopLevelHost(window);
            Assert.Null(InspectChrome(host).Decorations);
        }
        finally
        {
            CloseSafely(window);
        }
    }

    [AvaloniaFact]
    public void SizeToContentDialogs_LongTitle_DoesNotInflateWindowWidthUnderCsd()
    {
        using var csd = new ManagedDecorationsScope();
        var longTitle = "Confirm resetting profile 'my-long-workspace-profile-with-extra-description'? " + new string('X', 60);

        var cases = new (string Name, Func<Window> Create, double ExpectedWidth)[]
        {
            ("ConfirmWindow", () => new ConfirmWindow { Title = longTitle }, 400.0),
            ("PasswordWindow", () => new PasswordWindow { Title = longTitle }, 480.0),
            ("ProfilePickerWindow", () => new ProfilePickerWindow { Title = longTitle }, 560.0),
        };

        foreach (var (name, create, expectedWidth) in cases)
        {
            var window = create();
            try
            {
                window.Show();
                Pump(8);

                var host = GetTopLevelHost(window);
                var chrome = InspectChrome(host);
                Assert.True(
                    Math.Abs(window.Bounds.Width - expectedWidth) < 0.5,
                    $"{name}: long Title inflated CSD window width from {expectedWidth} to {window.Bounds.Width}");
                Assert.True(
                    Math.Abs(host.Bounds.Width - (expectedWidth + 18.0)) < 0.5,
                    $"{name}: long Title inflated TopLevelHost width from {expectedWidth + 18.0} to {host.Bounds.Width}");

                var titleTb = VisualExtensions.GetVisualDescendants(chrome.TitleTextPanel!)
                    .OfType<TextBlock>()
                    .FirstOrDefault();
                Assert.NotNull(titleTb);
                Assert.True(
                    titleTb!.Bounds.Width <= expectedWidth - 122.0 + 0.5,
                    $"{name}: title TextBlock ({titleTb.Bounds.Width}) overflowed reserved caption area");
            }
            finally
            {
                CloseSafely(window);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers: Palette, Visual Inspection, Skia Rendering, IWindowImpl CSD Stub
    // -------------------------------------------------------------------------

    sealed record ExpectedPalette(
        ThemeVariant Variant,
        Color PageBg,
        Color PanelBg,
        Color Line,
        Color LineSoft,
        Color ControlBg,
        Color TextMain,
        Color TextMuted,
        Color Danger,
        Color DangerText,
        Color DangerPressed);

    static ExpectedPalette PaletteFor(string name) => name == "Dark"
        ? new(
            ThemeVariant.Dark,
            Color.Parse("#141416"),
            Color.Parse("#1B1B1E"),
            Color.Parse("#33333A"),
            Color.Parse("#26262B"),
            Color.Parse("#24242A"),
            Color.Parse("#FAFAFA"),
            Color.Parse("#A1A1AA"),
            Color.Parse("#F87171"),
            Color.Parse("#18181B"),
            Color.Parse("#EF4444"))
        : new(
            ThemeVariant.Light,
            Color.Parse("#FFFFFF"),
            Color.Parse("#FAFAFA"),
            Color.Parse("#E5E5E5"),
            Color.Parse("#EFEFEF"),
            Color.Parse("#F4F4F5"),
            Color.Parse("#18181B"),
            Color.Parse("#3F3F46"),
            Color.Parse("#B91C1C"),
            Color.Parse("#FFFFFF"),
            Color.Parse("#991B1B"));

    static Window CreateProbeWindow() => new()
    {
        Title = "Hakata CSD Probe",
        Width = 640,
        Height = 420,
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children =
            {
                new Border { Background = Brushes.Transparent },
                new Border { Height = 44 }.WithRow(1),
            },
        },
    };

    static void CloseSafely(Window window)
    {
        try
        {
            if (window.IsVisible)
                window.Close();
        }
        catch
        {
            // ignore teardown errors after assertion failures
        }
    }

    static Control GetTopLevelHost(Window window)
    {
        var parent = window.GetVisualParent() as Control;
        Assert.NotNull(parent);
        return parent!;
    }

    sealed record ChromeParts(
        WindowDrawnDecorations? Decorations,
        Panel? TitleBar,
        Border? TitleBarFrame,
        Border? WindowBorder,
        Border? WindowOverlayBorder,
        Panel? TitleTextPanel,
        StackPanel? OverlayPanel,
        Button? MinimizeButton,
        Button? MaximizeButton,
        Button? CloseButton,
        Button? FullScreenButton);

    static ChromeParts InspectChrome(Visual host)
    {
        var windowBorder = FindPart<Border>(host, "PART_WindowBorder");
        var decorations = (windowBorder as StyledElement)?.TemplatedParent as WindowDrawnDecorations;
        return new ChromeParts(
            decorations,
            FindPart<Panel>(host, "PART_TitleBar"),
            FindPart<Border>(host, "PART_TitleBarFrame"),
            windowBorder,
            FindPart<Border>(host, "PART_WindowOverlayBorder"),
            FindPart<Panel>(host, "PART_TitleTextPanel"),
            FindPart<StackPanel>(host, "PART_OverlayPanel"),
            FindPart<Button>(host, "PART_MinimizeButton"),
            FindPart<Button>(host, "PART_MaximizeButton"),
            FindPart<Button>(host, "PART_CloseButton"),
            FindPart<Button>(host, "PART_FullScreenButton"));
    }

    static T? FindPart<T>(Visual root, string name) where T : Visual =>
        VisualExtensions.GetVisualDescendants(root).OfType<T>().FirstOrDefault(v => v.Name == name);

    static Color BrushColor(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    static string GetVisibleIconSignature(Button button)
    {
        var visiblePaths = VisualExtensions.GetVisualDescendants(button)
            .OfType<Avalonia.Controls.Shapes.Path>()
            .Where(p => p.IsVisible && p.Data is not null)
            .Select(p => $"{p.Name}:{p.Data!.Bounds}")
            .ToList();
        if (visiblePaths.Count > 0)
            return string.Join("|", visiblePaths);

        var visibleIcons = VisualExtensions.GetVisualDescendants(button)
            .OfType<PathIcon>()
            .Where(p => p.IsVisible && p.Data is not null)
            .Select(p => $"{p.Name}:{p.Data!.Bounds}")
            .ToList();
        return string.Join("|", visibleIcons);
    }

    static Rect TranslateBounds(Visual visual, Visual relativeTo)
    {
        var origin = visual.TranslatePoint(new Point(0, 0), relativeTo) ?? default;
        return new Rect(origin, visual.Bounds.Size);
    }

    static void AssertColorNear(Color expected, Color actual, int tolerance, string label)
    {
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance &&
            Math.Abs(expected.G - actual.G) <= tolerance &&
            Math.Abs(expected.B - actual.B) <= tolerance &&
            Math.Abs(expected.A - actual.A) <= tolerance,
            $"{label}: expected rgba({expected.R},{expected.G},{expected.B},{expected.A}) ±{tolerance}, got rgba({actual.R},{actual.G},{actual.B},{actual.A})");
    }

    static RenderedBuffer RenderHostToBytes(Control host)
    {
        var size = new PixelSize(
            Math.Max(1, (int)Math.Round(host.Bounds.Width)),
            Math.Max(1, (int)Math.Round(host.Bounds.Height)));
        using var rtb = new RenderTargetBitmap(size, new Vector(96, 96));
        rtb.Render(host);

        var stride = size.Width * 4;
        var bytes = new byte[stride * size.Height];
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            rtb.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(), bytes.Length, stride);
        }
        finally
        {
            handle.Free();
        }
        var isBgra = rtb.Format != PixelFormat.Rgba8888;
        return new RenderedBuffer(size.Width, size.Height, stride, bytes, isBgra);
    }

    sealed class RenderedBuffer(int width, int height, int stride, byte[] bytes, bool isBgra) : IDisposable
    {
        public int Width { get; } = width;
        public int Height { get; } = height;

        public Color GetPixel(int x, int y)
        {
            var idx = y * stride + x * 4;
            byte a = bytes[idx + 3];
            byte r = isBgra ? bytes[idx + 2] : bytes[idx];
            byte g = bytes[idx + 1];
            byte b = isBgra ? bytes[idx] : bytes[idx + 2];
            if (a is > 0 and < 255)
            {
                r = (byte)Math.Min(255, r * 255 / a);
                g = (byte)Math.Min(255, g * 255 / a);
                b = (byte)Math.Min(255, b * 255 / a);
            }
            return Color.FromArgb(a, r, g, b);
        }

        public void Dispose() { }
    }

    sealed class ThemeVariantScope : IDisposable
    {
        readonly ThemeVariant? previous;

        public ThemeVariantScope(ThemeVariant target)
        {
            previous = Application.Current!.RequestedThemeVariant;
            Application.Current.RequestedThemeVariant = target;
        }

        public void Dispose() => Application.Current!.RequestedThemeVariant = previous;
    }

    static class LocatorAccess
    {
        static readonly Type LocatorType = typeof(Avalonia.AvaloniaLocator);

        public static IDisposable EnterScope() =>
            (IDisposable)LocatorType.GetMethod("EnterScope", BindingFlags.Static | BindingFlags.Public)!
                .Invoke(null, null)!;

        public static object? GetService(Type serviceType)
        {
            var current = LocatorType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
            return current.GetType().GetMethod("GetService", [typeof(Type)])!.Invoke(current, [serviceType]);
        }

        public static void BindConstant(Type serviceType, object instance)
        {
            var mutable = LocatorType.GetProperty("CurrentMutable", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
            var bindMethod = LocatorType.GetMethod("Bind", BindingFlags.Instance | BindingFlags.Public)!
                .MakeGenericMethod(serviceType);
            var regHelper = bindMethod.Invoke(mutable, null)!;
            var toConstant = regHelper.GetType().GetMethod("ToConstant", BindingFlags.Instance | BindingFlags.Public)!
                .MakeGenericMethod(serviceType);
            toConstant.Invoke(regHelper, [instance]);
        }
    }

    sealed class ManagedDecorationsScope : IDisposable
    {
        static readonly Type WindowingPlatformType =
            typeof(Window).Assembly.GetType("Avalonia.Platform.IWindowingPlatform", throwOnError: true)!;

        readonly IDisposable scope;
        readonly WrappingWindowingPlatformProxy wrapper;

        public ManagedDecorationsWindowImplProxy? LastProxy => wrapper.LastProxy;

        public ManagedDecorationsScope()
        {
            var previous = LocatorAccess.GetService(WindowingPlatformType)
                ?? throw new InvalidOperationException("IWindowingPlatform not registered");
            scope = LocatorAccess.EnterScope();
            var platformProxy = WrappingWindowingPlatformProxy.Wrap(WindowingPlatformType, previous);
            wrapper = (WrappingWindowingPlatformProxy)platformProxy;
            LocatorAccess.BindConstant(WindowingPlatformType, platformProxy);
        }

        public void Dispose() => scope.Dispose();
    }

    public class WrappingWindowingPlatformProxy : DispatchProxy
    {
        object inner = null!;
        MethodInfo? createWindowMethod;

        public ManagedDecorationsWindowImplProxy? LastProxy { get; private set; }

        public static object Wrap(Type platformInterface, object target)
        {
            var proxy = DispatchProxy.Create(platformInterface, typeof(WrappingWindowingPlatformProxy));
            var typed = (WrappingWindowingPlatformProxy)proxy;
            typed.inner = target;
            typed.createWindowMethod = platformInterface.GetMethod("CreateWindow");
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;

            if (targetMethod.Name == "CreateWindow")
            {
                var raw = (IWindowImpl)createWindowMethod!.Invoke(inner, args)!;
                var windowProxy = ManagedDecorationsWindowImplProxy.Wrap(raw);
                LastProxy = windowProxy;
                return windowProxy;
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    public class ManagedDecorationsWindowImplProxy : DispatchProxy
    {
        static readonly Type RequestedDecorationType =
            typeof(Window).Assembly.GetType("Avalonia.Controls.Platform.PlatformRequestedDrawnDecoration", throwOnError: true)!;
        static readonly Type AllowedActionsType =
            typeof(Window).Assembly.GetType("Avalonia.Controls.Platform.PlatformAllowedWindowActions", throwOnError: true)!;

        // Shadow (1) | Border (2) | ResizeGrips (4) | TitleBar (8)
        const int AllRequestedDecorationBits = 0x0F;
        // Maximize (1) | Fullscreen (2) | Minimize (4)
        const int AllAllowedActionBits = 0x07;

        IWindowImpl inner = null!;
        bool needsManagedDecorations = true;
        int requestedDecorationBits = AllRequestedDecorationBits;
        int allowedActionBits = AllAllowedActionBits;
        Action? drawnDecorationsRequestChanged;
        Delegate? allowedWindowActionsChanged;
        Action<WindowState>? windowStateChanged;

        internal IWindowImpl Inner => inner;

        public static ManagedDecorationsWindowImplProxy Wrap(IWindowImpl target)
        {
            var proxy = Create<IWindowImpl, ManagedDecorationsWindowImplProxy>();
            var typed = (ManagedDecorationsWindowImplProxy)(object)proxy;
            typed.inner = target;
            return typed;
        }

        public void SetNeedsManagedDecorations(bool value)
        {
            needsManagedDecorations = value;
            requestedDecorationBits = value ? AllRequestedDecorationBits : 0;
            drawnDecorationsRequestChanged?.Invoke();
        }

        public void SetAllowedActionBits(int bits)
        {
            allowedActionBits = bits;
            allowedWindowActionsChanged?.DynamicInvoke(Enum.ToObject(AllowedActionsType, bits));
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;

            switch (targetMethod.Name)
            {
                case "get_NeedsManagedDecorations":
                    return needsManagedDecorations;
                case "get_RequestedDrawnDecorations":
                    return Enum.ToObject(RequestedDecorationType, requestedDecorationBits);
                case "get_AllowedWindowActions":
                    return Enum.ToObject(AllowedActionsType, allowedActionBits);
                case "set_DrawnDecorationsRequestChanged":
                    drawnDecorationsRequestChanged = (Action?)args?[0];
                    break;
                case "get_DrawnDecorationsRequestChanged":
                    return drawnDecorationsRequestChanged;
                case "set_AllowedWindowActionsChanged":
                    allowedWindowActionsChanged = (Delegate?)args?[0];
                    break;
                case "get_AllowedWindowActionsChanged":
                    return allowedWindowActionsChanged;
                case "set_WindowStateChanged":
                    windowStateChanged = (Action<WindowState>?)args?[0];
                    break;
                case "get_WindowStateChanged":
                    return windowStateChanged;
            }

            try
            {
                var result = targetMethod.Invoke(inner, args);
                if (targetMethod.Name == "set_WindowState" && args is [WindowState state])
                    windowStateChanged?.Invoke(state);
                return result;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}

file static class GridRowExtensions
{
    public static T WithRow<T>(this T control, int row) where T : Control
    {
        Grid.SetRow(control, row);
        return control;
    }
}
