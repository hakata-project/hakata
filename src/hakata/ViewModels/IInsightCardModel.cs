using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>What the word card needs from its window. The main window and Quick Translate show the same card.</summary>
public interface IInsightCardModel : INotifyPropertyChanged
{
    List<WordInsight> Insights { get; }

    /// <summary>The word in the card. Null while its variants are being requested, or when the request has failed.</summary>
    WordInsight? PopoverInsight { get; }
    bool HasPopoverInsight { get; }
    bool PopoverBusy { get; }
    string PopoverStatus { get; }
    bool HasPopoverStatus { get; }
    bool PopoverFailed { get; }

    bool HasProvider { get; }

    /// <summary>False while there is no finished translation the insights belong to.</summary>
    bool CanShowInsights { get; }
    bool CanApplyInsight { get; }
    bool CanAskMoreVariants { get; }

    /// <summary>Set by the card when it opens and closes.</summary>
    bool IsPopoverOpen { get; set; }

    /// <summary>Set while the user has to click which of several identical words to replace.</summary>
    InsightPick? InsightPick { get; }

    /// <summary>Shows a loaded word in the card.</summary>
    void SelectPopoverInsight(WordInsight insight);

    /// <summary>Cancels the request the card is waiting for.</summary>
    void CancelPopoverInsights();

    Task<bool> ApplyInsightVariantAsync(
        WordInsight? insight, string text, bool useAi = false, bool fromPopover = false,
        int selectionStart = 0, int selectionEnd = 0);
    Task<bool> RevertInsightWordAsync(
        WordInsight? insight, bool fromPopover = false, int selectionStart = 0, int selectionEnd = 0);
    Task<bool> AdjustPhraseAsync(WordInsight? insight, bool fromPopover = false);
    Task<int> MoreInsightVariantsAsync(
        WordInsight? insight, InsightSteering steering = InsightSteering.None, bool fromPopover = false);

    Task<bool> PickInsightPlaceAsync(int start);
    void CancelInsightPick();

    bool SaveInsightToGlossary(WordInsight? insight, Alternative? variant);
    bool SaveInsightDoNotTranslate(WordInsight? insight);
    Task CopyTextAsync(string text);
}
