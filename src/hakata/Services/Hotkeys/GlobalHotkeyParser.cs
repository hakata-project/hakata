using System;
using System.Collections.Generic;
using System.Globalization;

namespace Hakata.Infrastructure;

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008,
}

public sealed record GlobalHotkeyBinding(HotkeyModifiers Modifiers, uint VirtualKey, string Canonical);

/// <summary>Parses and normalizes global hotkey strings such as "Ctrl+Alt+T".</summary>
public static class GlobalHotkeyParser
{
    static readonly Dictionary<string, (uint Vk, string Canonical)> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = (0x20, "Space"),
        ["Enter"] = (0x0D, "Enter"),
        ["Return"] = (0x0D, "Enter"),
        ["Tab"] = (0x09, "Tab"),
        ["Insert"] = (0x2D, "Insert"),
        ["Ins"] = (0x2D, "Insert"),
        ["Delete"] = (0x2E, "Delete"),
        ["Del"] = (0x2E, "Delete"),
        ["Home"] = (0x24, "Home"),
        ["End"] = (0x23, "End"),
        ["PageUp"] = (0x21, "PageUp"),
        ["PgUp"] = (0x21, "PageUp"),
        ["PageDown"] = (0x22, "PageDown"),
        ["PgDn"] = (0x22, "PageDown"),
        ["Up"] = (0x26, "Up"),
        ["Down"] = (0x28, "Down"),
        ["Left"] = (0x25, "Left"),
        ["Right"] = (0x27, "Right"),
        ["Semicolon"] = (0xBA, ";"),
        [";"] = (0xBA, ";"),
        ["Equal"] = (0xBB, "="),
        ["="] = (0xBB, "="),
        ["Comma"] = (0xBC, ","),
        [","] = (0xBC, ","),
        ["Minus"] = (0xBD, "-"),
        ["-"] = (0xBD, "-"),
        ["Period"] = (0xBE, "."),
        ["."] = (0xBE, "."),
        ["Slash"] = (0xBF, "/"),
        ["/"] = (0xBF, "/"),
        ["Tilde"] = (0xC0, "`"),
        ["`"] = (0xC0, "`"),
    };

    public static bool TryParse(string? text, out GlobalHotkeyBinding? binding, out string? error)
    {
        binding = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = Loc.T("Hotkey_Error_Empty");
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = Loc.T("Hotkey_Error_Empty");
            return false;
        }

        var modifiers = HotkeyModifiers.None;
        uint? vk = null;
        string? keyName = null;

        foreach (var raw in parts)
        {
            if (TryParseModifier(raw, out var mod))
            {
                modifiers |= mod;
                continue;
            }

            if (vk is not null)
            {
                error = Loc.T("Hotkey_Error_MultipleKeys", text.Trim());
                return false;
            }

            if (!TryParseKey(raw, out var parsedVk, out var canonicalKey))
            {
                error = Loc.T("Hotkey_Error_UnknownKey", raw);
                return false;
            }

            vk = parsedVk;
            keyName = canonicalKey;
        }

        if (modifiers == HotkeyModifiers.None)
        {
            error = Loc.T("Hotkey_Error_MissingModifier");
            return false;
        }

        if (vk is null || keyName is null)
        {
            error = Loc.T("Hotkey_Error_MissingKey");
            return false;
        }

        binding = new GlobalHotkeyBinding(modifiers, vk.Value, Format(modifiers, keyName));
        return true;
    }

    public static bool AreSame(string? first, string? second) =>
        TryParse(first, out var a, out _) && TryParse(second, out var b, out _) && a == b;

    public static string Format(HotkeyModifiers modifiers, string keyName)
    {
        var tokens = new List<string>(5);
        if (modifiers.HasFlag(HotkeyModifiers.Control)) tokens.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) tokens.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) tokens.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) tokens.Add("Win");
        tokens.Add(keyName);
        return string.Join('+', tokens);
    }

    public static string FormatDisplay(HotkeyModifiers modifiers, string keyName, bool? isMacOs = null)
    {
        var macOs = isMacOs ?? OperatingSystem.IsMacOS();
        if (!macOs)
            return Format(modifiers, keyName);

        var tokens = new List<string>(5);
        if (modifiers.HasFlag(HotkeyModifiers.Control)) tokens.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) tokens.Add("Option");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) tokens.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) tokens.Add("Cmd");
        tokens.Add(keyName);
        return string.Join('+', tokens);
    }

    public static string FormatDisplay(string? hotkeyText, bool? isMacOs = null)
    {
        if (string.IsNullOrWhiteSpace(hotkeyText))
            return "";

        var macOs = isMacOs ?? OperatingSystem.IsMacOS();
        if (!TryParse(hotkeyText, out var binding, out _) || binding is null)
            return hotkeyText.Trim();

        if (!macOs)
            return binding.Canonical;

        var lastPlus = binding.Canonical.LastIndexOf('+');
        var keyName = lastPlus >= 0 ? binding.Canonical[(lastPlus + 1)..] : binding.Canonical;
        return FormatDisplay(binding.Modifiers, keyName, isMacOs: true);
    }

    static bool TryParseModifier(string token, out HotkeyModifiers modifier)
    {
        if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Control", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Control;
            return true;
        }
        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Option", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Opt", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Alt;
            return true;
        }
        if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Shift;
            return true;
        }
        if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Super", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Cmd", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Command", StringComparison.OrdinalIgnoreCase))
        {
            modifier = HotkeyModifiers.Win;
            return true;
        }

        modifier = HotkeyModifiers.None;
        return false;
    }

    static bool TryParseKey(string token, out uint vk, out string canonical)
    {
        if (token.Length == 1)
        {
            var ch = char.ToUpperInvariant(token[0]);
            if (ch is >= 'A' and <= 'Z')
            {
                vk = ch;
                canonical = ch.ToString();
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                vk = ch;
                canonical = ch.ToString();
                return true;
            }
        }

        if (token.Length is >= 2 and <= 3 &&
            (token[0] == 'F' || token[0] == 'f') &&
            int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var fn) &&
            fn is >= 1 and <= 24)
        {
            vk = (uint)(0x6F + fn); // F1 = 0x70
            canonical = $"F{fn}";
            return true;
        }

        if (NamedKeys.TryGetValue(token, out var named))
        {
            vk = named.Vk;
            canonical = named.Canonical;
            return true;
        }

        vk = 0;
        canonical = "";
        return false;
    }
}
