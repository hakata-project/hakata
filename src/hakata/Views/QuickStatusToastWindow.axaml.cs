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

    void PositionNearCursor(PixelPoint cursor) =>
        CursorPopupPositioner.PositionNearCursor(this, cursor, 180, 34);
}
