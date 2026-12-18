using System;
using Avalonia;
using Avalonia.Controls;

namespace Hakata.Views;

/// <summary>Positions a popup window near a screen cursor point while respecting screen working area and DPI scaling.</summary>
internal static class CursorPopupPositioner
{
    public static bool PositionNearCursor(Window window, PixelPoint cursor, double logicalWidth, double logicalHeight)
    {
        var screen = window.Screens.ScreenFromPoint(cursor) ?? window.Screens.Primary;
        if (screen is null)
        {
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
