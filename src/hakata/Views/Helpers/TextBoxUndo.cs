using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Hakata.Views;

/// <summary>Keeps Ctrl+Z working for replacements the app makes in an editable text box.</summary>
internal static class TextBoxUndo
{
    /// <summary>Replaces only the part that differs, as if the user had typed it. Assigning <see cref="TextBox.Text"/>
    /// would erase the undo history.</summary>
    internal static void ReplaceText(TextBox box, string text)
    {
        var old = box.Text ?? "";
        var shorter = Math.Min(old.Length, text.Length);
        var prefix = 0;
        while (prefix < shorter && old[prefix] == text[prefix]) prefix++;
        var suffix = 0;
        while (suffix < shorter - prefix && old[^(suffix + 1)] == text[^(suffix + 1)]) suffix++;
        // A selection cannot start or end inside "\r\n".
        if (IsInsideLineBreak(old, prefix) || IsInsideLineBreak(text, prefix)) prefix--;
        if (IsInsideLineBreak(old, old.Length - suffix) || IsInsideLineBreak(text, text.Length - suffix)) suffix--;

        // The answer of the AI arrives while the box is still read-only, and then it ignores SelectedText.
        var wasReadOnly = box.IsReadOnly;
        box.SetCurrentValue(TextBox.IsReadOnlyProperty, false);
        box.SelectionStart = prefix;
        box.SelectionEnd = old.Length - suffix;
        box.SelectedText = text[prefix..^suffix];
        box.SetCurrentValue(TextBox.IsReadOnlyProperty, wasReadOnly);
    }

    static bool IsInsideLineBreak(string text, int position) =>
        position > 0 && position < text.Length && text[position - 1] == '\r' && text[position] == '\n';

    /// <summary>Undoes or redoes in <paramref name="box"/> when the key was pressed outside any text box, e.g. on the
    /// button that has just replaced a word.</summary>
    internal static bool TryHandleKey(TextBox box, KeyEventArgs e)
    {
        if (box.IsReadOnly || (e.Source as Control)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null) return false;
        if (box.GetPlatformSettings()?.HotkeyConfiguration is not { } keys) return false;
        if (box.CanUndo && keys.Undo.Any(g => g.Matches(e))) box.Undo();
        else if (box.CanRedo && keys.Redo.Any(g => g.Matches(e))) box.Redo();
        else return false;
        return true;
    }
}
