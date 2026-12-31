using System;
using System.Threading.Tasks;

namespace Hakata.ViewModels;

/// <summary>Keyboard shortcut routing split out of <see cref="QuickTranslateViewModel"/>.</summary>
public sealed partial class QuickTranslateViewModel
{
    static bool TryResolveModifiers(bool ctrl, bool alt, bool meta, bool? isMacOsOverride, out bool primary)
    {
        var isMacOs = isMacOsOverride ?? OperatingSystem.IsMacOS();
        primary = isMacOs ? meta : ctrl;
        var disallowed = isMacOs ? (alt || ctrl) : (alt || meta);
        return !disallowed;
    }

    internal bool WillHandleShortcut(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false) =>
        WillHandleShortcutForPlatform(key, ctrl, shift, alt, meta, allowBareEnter, isMacOsOverride: null);

    internal bool WillHandleShortcutForPlatform(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false, bool? isMacOsOverride = null)
    {
        if (key == ShortcutKey.Escape) return true;
        if (!TryResolveModifiers(ctrl, alt, meta, isMacOsOverride, out var primary)) return false;
        if (primary && !shift && key is ShortcutKey.Enter or ShortcutKey.O or ShortcutKey.I or ShortcutKey.K
            or ShortcutKey.Digit0 or ShortcutKey.Digit1 or ShortcutKey.Digit2 or ShortcutKey.Digit3)
            return true;
        if (primary && shift && key is ShortcutKey.C or ShortcutKey.S or ShortcutKey.Enter or ShortcutKey.K)
            return true;
        if (!primary && !shift && key == ShortcutKey.Enter && allowBareEnter)
            return !IsBusy && !IsInserting && (CanInsert || CanCopy);
        return false;
    }

    public Task<bool> HandleShortcutAsync(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false) =>
        HandleShortcutForPlatformAsync(key, ctrl, shift, alt, meta, allowBareEnter, isMacOsOverride: null);

    internal async Task<bool> HandleShortcutForPlatformAsync(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false, bool? isMacOsOverride = null)
    {
        if (key == ShortcutKey.Escape)
        {
            CancelCommand.Execute(null);
            return true;
        }

        if (!TryResolveModifiers(ctrl, alt, meta, isMacOsOverride, out var primary)) return false;

        if (primary && !shift && key == ShortcutKey.Enter)
        {
            await TranslateAsync();
            return true;
        }

        if (primary && shift && key == ShortcutKey.Enter)
        {
            if (!IsBusy && !IsInserting && !IsOutputOfAnotherText)
            {
                if (CanInsert)
                    await InsertCommand.ExecuteAsync(null);
                else if (CanCopy)
                    CopyCommand.Execute(null);
            }
            return true;
        }

        if (primary && shift && key == ShortcutKey.C)
        {
            if (HasOutput) CopyCommand.Execute(null);
            return true;
        }

        if (primary && shift && key == ShortcutKey.S)
        {
            if (CanSwap) SwapCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.O)
        {
            if (CanOpenInMain) OpenInMainCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.K)
        {
            UseAsContextCommand.Execute(null);
            return true;
        }

        if (primary && shift && key == ShortcutKey.K)
        {
            if (HasContext && HasNonBlankSource) AppendToContextCommand.Execute(null);
            else UseAsContextCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.I)
        {
            if (CanOpenOrToggleInsights) await InsightsAsync();
            return true;
        }

        if (primary && !shift && key == ShortcutKey.Digit0)
        {
            if (HasQuickModelOverride) SelectQuickModelTierCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.Digit1)
        {
            SelectBasicTierCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.Digit2)
        {
            SelectStandardTierCommand.Execute(null);
            return true;
        }

        if (primary && !shift && key == ShortcutKey.Digit3)
        {
            SelectBestTierCommand.Execute(null);
            return true;
        }

        if (!primary && !shift && key == ShortcutKey.Enter && allowBareEnter)
        {
            if (IsBusy || IsInserting) return false;
            if (CanInsert)
            {
                await InsertCommand.ExecuteAsync(null);
                return true;
            }
            if (CanCopy)
            {
                CopyCommand.Execute(null);
                return true;
            }
        }

        return false;
    }
}
