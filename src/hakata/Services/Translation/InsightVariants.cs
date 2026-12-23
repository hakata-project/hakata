using System;
using System.Collections.Generic;
using System.Linq;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Asking for more variants of one word, the same in the main window and in Quick Translate.</summary>
internal static class InsightVariants
{
    /// <summary>Asked about the source word, the model more often answers for a longer phrase than the one on screen.</summary>
    static bool IsOnScreen(WordInsight insight) => insight.HasCurrent && !insight.IsMissing;

    /// <summary>Narrows the usual request down to new variants of <paramref name="insight"/>.</summary>
    internal static InsightRequestOptions BuildRequest(InsightRequestOptions options, WordInsight insight, InsightSteering steering)
    {
        var isOnScreen = IsOnScreen(insight);
        return options with
        {
            FocusPhrase = isOnScreen ? insight.Current : insight.Word,
            FocusIsFromOutput = isOnScreen,
            FocusSourceWord = isOnScreen ? insight.Word : null,
            ExcludeVariants = KnownTexts(insight),
            Steering = steering,
        };
    }

    /// <summary>Adds the variants of the answer that the insight does not have yet and returns their number.</summary>
    internal static int AddFrom(IReadOnlyList<WordInsight> fetched, WordInsight insight)
    {
        var answer = fetched.FirstOrDefault();
        // Variants for another phrase would repeat or drop the words around this one.
        var isForAnotherPhrase = IsOnScreen(insight) && answer is { HasCurrent: true } &&
            !string.Equals(answer.Current.Trim(), insight.Current.Trim(), StringComparison.OrdinalIgnoreCase);
        if (answer is null || isForAnotherPhrase) return 0;

        var known = new HashSet<string>(KnownTexts(insight).Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
        var added = answer.Alternatives
            .Where(a => a is not null && !string.IsNullOrWhiteSpace(a.Text) && known.Add(a.Text.Trim()))
            .ToList();
        if (added.Count > 0) insight.Alternatives = [.. insight.Alternatives, .. added];
        return added.Count;
    }

    static List<string> KnownTexts(WordInsight insight)
    {
        var texts = new List<string> { insight.Current, insight.Original };
        foreach (var alt in insight.Alternatives)
            if (alt is not null) texts.Add(alt.Text);
        texts.RemoveAll(string.IsNullOrWhiteSpace);
        return texts;
    }
}