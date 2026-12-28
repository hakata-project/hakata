using System;
using Avalonia.Input;

namespace Hakata.Infrastructure;

/// <summary>
/// Cross-platform keyboard shortcut modifier helpers and display formatting.
/// Uses <see cref="KeyModifiers.Meta"/> (Command) as the primary modifier on macOS and
/// <see cref="KeyModifiers.Control"/> on Windows and Linux.
/// </summary>
public static class ShortcutPlatform
{
    public static KeyModifiers PrimaryModifier => GetPrimaryModifier(OperatingSystem.IsMacOS());

    public static KeyModifiers GetPrimaryModifier(bool isMacOs) =>
        isMacOs ? KeyModifiers.Meta : KeyModifiers.Control;

    public static bool HasPrimaryModifier(KeyModifiers modifiers) =>
        HasPrimaryModifier(modifiers, OperatingSystem.IsMacOS());

    public static bool HasPrimaryModifier(KeyModifiers modifiers, bool isMacOs) =>
        (modifiers & GetPrimaryModifier(isMacOs)) != 0;

    public static bool HasDisallowedExtraModifiers(KeyModifiers modifiers) =>
        HasDisallowedExtraModifiers(modifiers, OperatingSystem.IsMacOS());

    public static bool HasDisallowedExtraModifiers(KeyModifiers modifiers, bool isMacOs)
    {
        var disallowed = isMacOs
            ? KeyModifiers.Control | KeyModifiers.Alt
            : KeyModifiers.Alt | KeyModifiers.Meta;
        return (modifiers & disallowed) != 0;
    }

    public static bool IsDisallowedExtraModifiers(KeyModifiers modifiers) =>
        HasDisallowedExtraModifiers(modifiers);

    public static bool IsDisallowedExtraModifiers(KeyModifiers modifiers, bool isMacOs) =>
        HasDisallowedExtraModifiers(modifiers, isMacOs);

    /// <summary>
    /// Formats a canonical shortcut label (such as <c>"Ctrl+Enter"</c> or <c>"Alt+S / Ctrl+L"</c>)
    /// for UI display: substitutes macOS Command/Option glyphs only when running on macOS,
    /// returning the input unchanged on Windows and Linux.
    /// </summary>
    public static string FormatShortcut(string canonicalShortcut) =>
        FormatShortcut(canonicalShortcut, OperatingSystem.IsMacOS());

    public static string FormatShortcut(string canonicalShortcut, bool isMacOs)
    {
        if (!isMacOs || string.IsNullOrEmpty(canonicalShortcut))
            return canonicalShortcut;

        var formatted = canonicalShortcut
            .Replace("Ctrl+", "⌘", StringComparison.OrdinalIgnoreCase)
            .Replace("Strg+", "⌘", StringComparison.OrdinalIgnoreCase)
            .Replace("Cmd+", "⌘", StringComparison.OrdinalIgnoreCase)
            .Replace("Command+", "⌘", StringComparison.OrdinalIgnoreCase)
            .Replace("Alt+", "⌥", StringComparison.OrdinalIgnoreCase)
            .Replace("Option+", "⌥", StringComparison.OrdinalIgnoreCase)
            .Replace("Opt+", "⌥", StringComparison.OrdinalIgnoreCase);

        return formatted;
    }
}
