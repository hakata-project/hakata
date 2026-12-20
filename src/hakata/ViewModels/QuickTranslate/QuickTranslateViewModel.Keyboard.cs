using System.Threading.Tasks;

namespace Hakata.ViewModels;

/// <summary>Keyboard shortcut routing split out of <see cref="QuickTranslateViewModel"/>.</summary>
public sealed partial class QuickTranslateViewModel
{
    internal bool WillHandleShortcut(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false)
    {
        if (key == ShortcutKey.Escape) return true;
        if (alt || meta) return false;
        if (ctrl && !shift && key is ShortcutKey.Enter or ShortcutKey.O or ShortcutKey.I
            or ShortcutKey.Digit0 or ShortcutKey.Digit1 or ShortcutKey.Digit2 or ShortcutKey.Digit3)
            return true;
        if (ctrl && shift && key is ShortcutKey.C or ShortcutKey.S)
            return true;
        if (!ctrl && !shift && key == ShortcutKey.Enter && allowBareEnter)
            return !IsBusy && !IsInserting && (CanInsert || HasOutput);
        return false;
    }

    public async Task<bool> HandleShortcutAsync(ShortcutKey key, bool ctrl, bool shift,
        bool alt = false, bool meta = false, bool allowBareEnter = false)
    {
        if (key == ShortcutKey.Escape)
        {
            CancelCommand.Execute(null);
            return true;
        }

        if (alt || meta) return false;

        if (ctrl && !shift && key == ShortcutKey.Enter)
        {
            await TranslateAsync();
            return true;
        }

        if (ctrl && shift && key == ShortcutKey.C)
        {
            if (HasOutput) CopyCommand.Execute(null);
            return true;
        }

        if (ctrl && shift && key == ShortcutKey.S)
        {
            if (CanSwap) SwapCommand.Execute(null);
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.O)
        {
            if (CanOpenInMain) OpenInMainCommand.Execute(null);
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.I)
        {
            if (CanOpenOrToggleInsights) await InsightsAsync();
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.Digit0)
        {
            if (HasQuickModelOverride) SelectQuickModelTierCommand.Execute(null);
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.Digit1)
        {
            SelectBasicTierCommand.Execute(null);
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.Digit2)
        {
            SelectStandardTierCommand.Execute(null);
            return true;
        }

        if (ctrl && !shift && key == ShortcutKey.Digit3)
        {
            SelectBestTierCommand.Execute(null);
            return true;
        }

        if (!ctrl && !shift && key == ShortcutKey.Enter && allowBareEnter)
        {
            if (IsBusy || IsInserting) return false;
            if (CanInsert)
            {
                await InsertCommand.ExecuteAsync(null);
                return true;
            }
            if (HasOutput)
            {
                CopyCommand.Execute(null);
                return true;
            }
        }

        return false;
    }
}
