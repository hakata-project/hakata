using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>A desktop window as the GNOME Shell extension reports it.</summary>
/// <param name="Id">Window id; 0 when no window has focus.</param>
/// <param name="IsHakata">True for Hakata's own windows.</param>
/// <param name="AppId">Usually the name of the app's desktop file; empty when unknown.</param>
internal readonly record struct ShellWindow(ulong Id, bool IsHakata, string AppId = "")
{
    /// <summary>Window a translation may be pasted into; 0 when there is none. Hakata never pastes into itself.</summary>
    public ulong PasteTargetId => IsHakata ? 0 : Id;

    /// <summary>Name of the app a translation may be pasted into, or null.</summary>
    public string? PasteTargetName => PasteTargetId == 0 ? null : LinuxAppNames.Resolve(AppId);
}

/// <param name="Text">Text to paste.</param>
/// <param name="WindowId">The only window that may receive it.</param>
/// <param name="ActivateWindow">Bring the window back if the user has moved on; otherwise nothing is pasted.</param>
/// <param name="IsSensitive">Remove the text from the clipboard shortly after pasting.</param>
internal readonly record struct ShellPasteRequest(string Text, ulong WindowId, bool ActivateWindow, bool IsSensitive);

internal enum ShellPasteResult
{
    /// <summary>The desktop integration cannot paste into a specific window; another way may be tried.</summary>
    Unsupported,

    /// <summary>Not pasted: the user moved on, the window is gone or keys stayed pressed. Do not try another way.</summary>
    NotPasted,

    Pasted,
}
