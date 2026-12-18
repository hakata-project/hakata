using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Material.Icons;

namespace Hakata.Views;

/// <summary>
/// Lightweight non-focus-stealing status pill shown near the cursor during silent
/// PasteResult quick-translation so the user gets immediate feedback.
/// </summary>
public partial class QuickStatusToastWindow : Window
{
    bool isClosed;

    public QuickStatusToastWindow()
    {
        InitializeComponent();
        Closed += (_, _) => isClosed = true;
    }

    public void ShowBusy(string text, PixelPoint cursor)
    {
        if (isClosed) return;
        StatusIcon.Kind = MaterialIconKind.Translate;
        StatusLabel.Text = text;
        BusyBar.IsVisible = true;
        PositionNearCursor(cursor);
        if (!IsVisible)
            Show();
    }

    public async Task ShowDoneAndCloseAsync(string text, int delayMs = 850)
    {
        if (isClosed) return;
        StatusIcon.Kind = MaterialIconKind.Check;
        StatusLabel.Text = text;
        BusyBar.IsVisible = false;
        await Task.Delay(delayMs);
        if (!isClosed)
            Close();
    }

    void PositionNearCursor(PixelPoint cursor)
    {
        var screen = Screens.ScreenFromPoint(cursor) ?? Screens.Primary;
        if (screen is null)
        {
            Position = new PixelPoint(cursor.X + 12, cursor.Y + 18);
            return;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var estWidth = (int)Math.Ceiling(180 * scaling);
        var estHeight = (int)Math.Ceiling(34 * scaling);

        var x = cursor.X + (int)(12 * scaling);
        var y = cursor.Y + (int)(18 * scaling);
        if (x + estWidth > area.Right)
            x = Math.Max(area.X, area.Right - estWidth - (int)(12 * scaling));
        if (y + estHeight > area.Bottom)
            y = Math.Max(area.Y, cursor.Y - estHeight - (int)(12 * scaling));

        Position = new PixelPoint(
            Math.Clamp(x, area.X, Math.Max(area.X, area.Right - estWidth)),
            Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - estHeight)));
    }
}
