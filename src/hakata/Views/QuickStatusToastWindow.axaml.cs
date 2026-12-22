using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Hakata.Services;
using Material.Icons;

namespace Hakata.Views;

/// <summary>
/// Lightweight non-focus-stealing status pill shown near the cursor during silent
/// PasteResult quick-translation so the user gets immediate feedback.
/// </summary>
public partial class QuickStatusToastWindow : Window
{
    const int GwlExStyle = -20;
    const nint WsExTransparent = 0x00000020;
    const nint WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    /// <summary>
    /// The GNOME Shell extension and the KWin script recognise the toast by this title and keep the focus away from it.
    /// </summary>
    internal const string WindowTitle = "Hakata status";

    bool isClosed;
    PixelPoint? lastCursor;

    internal bool IsClosed => isClosed;

    /// <summary>What the toast says while work is going on; null once that is done or the toast is closed.</summary>
    internal string? BusyText { get; private set; }

    public QuickStatusToastWindow()
    {
        InitializeComponent();
        Title = WindowTitle;
        Opened += (_, _) => ApplyClickThroughStyle();
        SizeChanged += (_, _) =>
        {
            if (!isClosed && IsVisible && lastCursor is { } c)
                PositionNearCursor(c);
        };
        Closed += (_, _) =>
        {
            isClosed = true;
            BusyText = null;
        };
    }

    public void ShowBusy(string text, PixelPoint cursor)
    {
        if (isClosed) return;
        lastCursor = cursor;
        StatusIcon.Kind = MaterialIconKind.Translate;
        StatusLabel.Text = text;
        BusyText = text;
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
        BusyText = null;
        BusyBar.IsVisible = false;
        if (lastCursor is { } c)
            PositionNearCursor(c);
        await Task.Delay(delayMs);
        if (!isClosed)
            Close();
    }

    void PositionNearCursor(PixelPoint cursor)
    {
        var w = Bounds.Width > 0 ? Math.Min(320, Bounds.Width) : 180;
        var h = Bounds.Height > 0 ? Bounds.Height : 34;
        CursorPopupPositioner.PositionNearCursor(this, cursor, w, h);
    }

    void ApplyClickThroughStyle()
    {
        if (OperatingSystem.IsMacOS())
        {
            MacOsInput.ConfigureToastWindow(this);
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        if (IntPtr.Size == 8)
        {
            var exStyle = GetWindowLongPtr64(hwnd, GwlExStyle);
            SetWindowLongPtr64(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExNoActivate);
        }
        else
        {
            var exStyle = GetWindowLong32(hwnd, GwlExStyle);
            SetWindowLong32(hwnd, GwlExStyle, exStyle | (int)(WsExTransparent | WsExNoActivate));
        }
    }
}
