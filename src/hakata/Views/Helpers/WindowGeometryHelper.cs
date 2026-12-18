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
            if (window.Screens.ScreenFromPoint(point) is not null)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = point;
            }
        }

        if (settings.WindowMaximized) window.WindowState = WindowState.Maximized;
    }

    public static void SaveGeometry(Window window, AppSettings settings)
    {
        settings.WindowMaximized = window.WindowState == WindowState.Maximized;
        if (window.WindowState != WindowState.Normal) return;
        settings.WindowWidth = window.Width;
        settings.WindowHeight = window.Height;
        settings.WindowX = window.Position.X;
        settings.WindowY = window.Position.Y;
    }
}
