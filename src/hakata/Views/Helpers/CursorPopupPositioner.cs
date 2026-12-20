using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>Positions a popup window near a screen cursor point while respecting screen working area and DPI scaling.</summary>
internal static class CursorPopupPositioner
{
    internal static PixelPoint ConvertQuartzDipToPixelPoint(
        IReadOnlyList<Screen>? screens,
        Screen? primary,
        double dipX,
        double dipY)
    {
        var logicalPoint = new Point(dipX, dipY);
        Screen? target = null;

        if (screens is { Count: > 0 })
        {
            foreach (var screen in screens)
            {
                var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
                if (screen.Bounds.ToRect(scale).Contains(logicalPoint))
                {
                    target = screen;
                    break;
                }
            }

            if (target is null)
            {
                var bestDistSq = double.PositiveInfinity;
                foreach (var screen in screens)
                {
                    var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
                    var rect = screen.Bounds.ToRect(scale);
                    var clampedX = Math.Clamp(dipX, rect.X, rect.Right);
                    var clampedY = Math.Clamp(dipY, rect.Y, rect.Bottom);
                    var dx = dipX - clampedX;
                    var dy = dipY - clampedY;
                    var distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        target = screen;
                    }
                }
            }
        }

        target ??= primary;
        if (target is null)
            return new PixelPoint((int)Math.Round(dipX), (int)Math.Round(dipY));

        var targetScale = target.Scaling > 0 ? target.Scaling : 1.0;
        var logicalBounds = target.Bounds.ToRect(targetScale);
        var relX = dipX - logicalBounds.X;
        var relY = dipY - logicalBounds.Y;
        return new PixelPoint(
            target.Bounds.X + (int)Math.Round(relX * targetScale),
            target.Bounds.Y + (int)Math.Round(relY * targetScale));
    }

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
