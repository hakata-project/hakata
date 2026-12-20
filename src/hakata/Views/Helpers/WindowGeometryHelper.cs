using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Views;

/// <summary>Restores and persists main-window size, screen-validated position, and maximized state.</summary>
internal static class WindowGeometryHelper
{
    internal static PixelPoint ConvertQuartzDipToPixelPoint(Window window, double dipX, double dipY)
    {
        try
        {
            var screens = window.Screens;
            return CursorPopupPositioner.ConvertQuartzDipToPixelPoint(screens?.All, screens?.Primary, dipX, dipY);
        }
        catch (Exception)
        {
            return new PixelPoint((int)Math.Round(dipX), (int)Math.Round(dipY));
        }
    }

    public static void RestoreGeometry(Window window, AppSettings settings, bool? isWaylandOverride = null)
    {
        if (settings.WindowWidth >= window.MinWidth) window.Width = settings.WindowWidth;
        if (settings.WindowHeight >= window.MinHeight) window.Height = settings.WindowHeight;
        // Apply clamped size + manual position before first show when screen metrics are available,
        // avoiding a visible jump on startup.
        ApplyBoundsAndPosition(window, settings, applyMaximized: false, isWayland: isWaylandOverride ?? LinuxSession.IsNativeWayland);
    }

    /// <summary>Reapplies a saved position only when enough of the titlebar lands in a connected screen's
    /// working area, clamps size to that working area, then restores maximized state.</summary>
    public static void RestorePosition(Window window, AppSettings settings, bool? isWaylandOverride = null)
    {
        ApplyBoundsAndPosition(window, settings, applyMaximized: true, isWayland: isWaylandOverride ?? LinuxSession.IsNativeWayland);
    }

    static void ApplyBoundsAndPosition(Window window, AppSettings settings, bool applyMaximized, bool isWayland)
    {
        IReadOnlyList<Screen>? allScreens = null;
        Screen? primary = null;
        try
        {
            allScreens = window.Screens?.All;
            primary = window.Screens?.Primary;
        }
        catch (Exception)
        {
            // Headless or pre-platform windows may not expose screen metrics yet.
        }

        Screen? targetScreen = null;
        if (!isWayland && settings.WindowX is { } x && settings.WindowY is { } y && allScreens is { Count: > 0 })
        {
            var probeW = Math.Max(100, (int)Math.Round(window.Width > 0 ? window.Width : window.MinWidth));
            targetScreen = FindBestScreenForTitlebar(allScreens, x, y, probeW);
            if (targetScreen is not null)
            {
                var wa = targetScreen.WorkingArea;
                var scaling = targetScreen.Scaling > 0 ? targetScreen.Scaling : 1.0;
                ClampWindowSize(window, wa, scaling);

                var winW = (int)Math.Round(window.Width * scaling);
                var minX = wa.X - Math.Max(0, winW - 100);
                var maxX = wa.Right - 100;
                var minY = wa.Y;
                var maxY = Math.Max(wa.Y, wa.Bottom - 40);
                var clampedX = Math.Clamp(x, Math.Min(minX, wa.X), Math.Max(wa.X, maxX));
                var clampedY = Math.Clamp(y, minY, maxY);

                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = new PixelPoint(clampedX, clampedY);
            }
        }

        if (targetScreen is null && primary is not null)
        {
            var scaling = primary.Scaling > 0 ? primary.Scaling : 1.0;
            ClampWindowSize(window, primary.WorkingArea, scaling);
        }

        if (applyMaximized && settings.WindowMaximized)
            window.WindowState = WindowState.Maximized;
    }

    static Screen? FindBestScreenForTitlebar(IReadOnlyList<Screen> screens, int x, int y, int dipWidth)
    {
        Screen? best = null;
        long bestArea = 0;
        foreach (var screen in screens)
        {
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var titleRect = new PixelRect(x, y, Math.Max(100, (int)Math.Round(dipWidth * scaling)), Math.Max(40, (int)Math.Round(40 * scaling)));
            var inter = screen.WorkingArea.Intersect(titleRect);
            var minVisW = (int)Math.Round(100 * scaling);
            var minVisH = (int)Math.Round(24 * scaling);
            if (inter.Width >= minVisW && inter.Height >= minVisH)
            {
                var area = (long)inter.Width * inter.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = screen;
                }
            }
        }
        return best;
    }

    static void ClampWindowSize(Window window, PixelRect workingArea, double scaling)
    {
        var maxW = workingArea.Width / scaling;
        var maxH = workingArea.Height / scaling;
        if (maxW > 0 && window.Width > maxW)
            window.Width = Math.Max(window.MinWidth, maxW);
        if (maxH > 0 && window.Height > maxH)
            window.Height = Math.Max(window.MinHeight, maxH);
    }

    public static void SaveGeometry(Window window, AppSettings settings, bool? isWaylandOverride = null)
    {
        // Closing/exiting while minimized must not erase a previously maximized window state.
        if (window.WindowState == WindowState.Minimized) return;
        var isWayland = isWaylandOverride ?? LinuxSession.IsNativeWayland;
        var isMaximized = window.WindowState == WindowState.Maximized;
        settings.WindowMaximized = isMaximized;
        if (isMaximized)
        {
            if (isWayland) return;
            // Remember which monitor the window was maximized on so reopening restores onto that monitor.
            try
            {
                var screen = window.Screens?.ScreenFromWindow(window);
                if (screen is not null)
                {
                    var wa = screen.WorkingArea;
                    var savedOnSameScreen = settings.WindowX is { } sx && settings.WindowY is { } sy &&
                                            wa.Contains(new PixelPoint(sx + 40, sy + 20));
                    if (!savedOnSameScreen)
                    {
                        settings.WindowX = wa.X + 40;
                        settings.WindowY = wa.Y + 40;
                    }
                }
            }
            catch (Exception) { /* best-effort monitor tracking */ }
            return;
        }
        if (window.WindowState != WindowState.Normal) return;
        settings.WindowWidth = window.Width;
        settings.WindowHeight = window.Height;
        if (!isWayland)
        {
            settings.WindowX = window.Position.X;
            settings.WindowY = window.Position.Y;
        }
    }
}
