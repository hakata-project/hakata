using Avalonia;
using Avalonia.Controls;
using Hakata.Models;

namespace Hakata.Views;

/// <summary>Restores and persists main-window size, screen-validated position, and maximized state.</summary>
internal static class WindowGeometryHelper
{
    public static void RestoreGeometry(Window window, AppSettings settings)
    {
        if (settings.WindowWidth >= window.MinWidth) window.Width = settings.WindowWidth;
        if (settings.WindowHeight >= window.MinHeight) window.Height = settings.WindowHeight;
    }

    /// <summary>Reapplies a saved position only when it still lands on a connected screen, then the
    /// maximized state with it.</summary>
    public static void RestorePosition(Window window, AppSettings settings)
    {
        if (settings.WindowX is { } x && settings.WindowY is { } y)
        {
            var point = new PixelPoint(x, y);
            // Probe slightly inside the window's top-left so Windows DWM left-snapped coordinates (e.g. X = -7)
            // still match the primary monitor while rejecting windows pushed mostly off the bottom-right edge.
            var interiorProbe = new PixelPoint(x + 16, y + 16);
            if (window.Screens.ScreenFromPoint(interiorProbe) is not null)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = point;
            }
        }

        if (settings.WindowMaximized) window.WindowState = WindowState.Maximized;
    }

    public static void SaveGeometry(Window window, AppSettings settings)
    {
        // Closing/exiting while minimized must not erase a previously maximized window state.
        if (window.WindowState == WindowState.Minimized) return;
        settings.WindowMaximized = window.WindowState == WindowState.Maximized;
        if (window.WindowState != WindowState.Normal) return;
        settings.WindowWidth = window.Width;
        settings.WindowHeight = window.Height;
        settings.WindowX = window.Position.X;
        settings.WindowY = window.Position.Y;
    }
}
