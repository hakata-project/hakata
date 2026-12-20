using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>Positions a popup window near a screen cursor point while respecting screen working area and DPI scaling.</summary>
internal static class CursorPopupPositioner
{
    public static bool PositionNearCursor(
        Window window,
        PixelPoint cursor,
        double logicalWidth,
        double logicalHeight,
        bool? allowGlobalPositioning = null)
    {
        var canPositionGlobally = allowGlobalPositioning ?? !LinuxSession.IsNativeWayland;
        if (!canPositionGlobally)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return false;
        }

        Screen? screen = null;
        try
        {
            screen = window.Screens?.ScreenFromPoint(cursor) ?? window.Screens?.Primary;
        }
        catch (Exception)
        {
            // Headless or pre-platform windows may not expose screen metrics yet.
        }

        if (screen is null)
        {
            if (cursor == default)
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                return false;
            }
            window.Position = new PixelPoint(cursor.X + 12, cursor.Y + 18);
            return false;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var popupWidth = (int)Math.Ceiling(logicalWidth * scaling);
        var popupHeight = (int)Math.Ceiling(logicalHeight * scaling);

        var x = cursor.X + (int)(12 * scaling);
        var y = cursor.Y + (int)(18 * scaling);
        var placedAbove = false;

        if (x + popupWidth > area.Right)
            x = Math.Max(area.X, area.Right - popupWidth - (int)(12 * scaling));
        if (y + popupHeight > area.Bottom)
        {
            placedAbove = true;
            y = Math.Max(area.Y, cursor.Y - popupHeight - (int)(12 * scaling));
        }

        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - popupWidth));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - popupHeight));
        window.Position = new PixelPoint(x, y);
        return placedAbove;
    }
}
