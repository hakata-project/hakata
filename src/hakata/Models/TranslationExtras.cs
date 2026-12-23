using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Hakata.Models;

/// <summary>One alternative translation with its streamed rationale.</summary>
public sealed class Alternative : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    string text = "";
    string explanation = "";
    bool isActive;
    bool isInGlossary;
    string shortcutLabel = "";
    bool isKeyboardSelected;
    bool isApplying;
    bool isExpanded;

    /// <summary>Texts longer than this are shown shortened until the user expands them.</summary>
    const int LongTextChars = 240;

    public string Text { get => text; set => Set(ref text, value ?? ""); }

    /// <summary>True for the row of the original translation, which stands first in the list of alternatives.</summary>
    [JsonIgnore]
    public bool IsOriginal { get; init; }

    [JsonIgnore]
    public bool IsLong => text.Length > LongTextChars;

    [JsonIgnore]
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
                ModelNotify.Notify(this, PropertyChanged, nameof(IsShortened));
        }
    }

    [JsonIgnore]
    public bool IsShortened => IsLong && !isExpanded;

    public string Explanation
    {
        get => explanation;
        set
        {
            if (Set(ref explanation, value ?? ""))
                ModelNotify.Notify(this, PropertyChanged, nameof(HasExplanation), nameof(ExplanationTip));
        }
    }

    [JsonIgnore]
    public bool HasExplanation => explanation.Length > 0;

    /// <summary>Returns <see cref="Explanation"/> when non-empty, or <c>null</c> so Avalonia suppresses blank tooltips.</summary>
    [JsonIgnore]
    public string? ExplanationTip => HasExplanation ? explanation : null;

    /// <summary>True when this variant is the wording that stands in the translation now.</summary>
    [JsonIgnore]
    public bool IsActive { get => isActive; set => Set(ref isActive, value); }

    /// <summary>True when this word → variant pair is already saved in the active Glossary.</summary>
    [JsonIgnore]
    public bool IsInGlossary { get => isInGlossary; set => Set(ref isInGlossary, value); }

    /// <summary>1-based keyboard shortcut label ("1".."9") displayed inside the inline popover.</summary>
    [JsonIgnore]
    public string ShortcutLabel
    {
        get => shortcutLabel;
        set
        {
            if (Set(ref shortcutLabel, value ?? ""))
                ModelNotify.Notify(this, PropertyChanged, nameof(HasShortcutLabel));
        }
    }

    [JsonIgnore]
    public bool HasShortcutLabel => shortcutLabel.Length > 0;

    /// <summary>True when highlighted by ↑/↓ keyboard navigation inside the inline popover.</summary>
    [JsonIgnore]
    public bool IsKeyboardSelected { get => isKeyboardSelected; set => Set(ref isKeyboardSelected, value); }

    /// <summary>True while Smart AI is actively applying this specific variant.</summary>
    [JsonIgnore]
    public bool IsApplying { get => isApplying; set => Set(ref isApplying, value); }

    bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, propertyName);
}

/// <summary>What a <see cref="WordInsight"/> was like while the translation was exactly <paramref name="Output"/>.
/// <paramref name="TextBefore"/> is the translation before the word was replaced, or null when something else has changed
/// since then.</summary>
internal sealed record InsightState(
    string Output, string Current, string ActiveVariant, int? OutputStart, bool HadIdenticalWords, string? TextBefore);

/// <summary>Word insights of one wording of the whole translation. An alternative translation has other words, so every
/// wording keeps its own insights while another one is shown.</summary>
public sealed class InsightVersion
{
    /// <summary>The exact texts at which the user came to this wording or left it. Undo and redo stop at the same ones.</summary>
    public List<string> Texts { get; set; } = [];

    /// <summary>Empty while <see cref="IsShown"/>: then the insights are in the panes and in
    /// <see cref="HistoryEntry.Insights"/>.</summary>
    public List<WordInsight> Insights { get; set; } = [];

    public bool HasFullScan { get; set; }
    public bool IsShown { get; set; }
}

/// <summary>Word-level insight: a word worth offering variants for.</summary>
public sealed class WordInsight : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    string word = "";
    string current = "";
    string original = "";
    string activeVariant = "";
    int? outputStart;
    bool hadIdenticalWords;
    bool isMissing;
    bool needsAiToRevert;
    string kind = "";
    string note = "";
    List<Alternative> alternatives = [];
    bool fromFullScan;
    bool isSavedWithoutOuterMarks;
    bool isInGlossary;
    bool isDoNotTranslate;

    public string Word { get => word; set => Set(ref word, value ?? ""); }

    public string Current
    {
        get => current;
        set
        {
            if (Set(ref current, value ?? ""))
            {
                activeVariant = "";
                ModelNotify.Notify(this, PropertyChanged, nameof(HasCurrent), nameof(CanRevertWord));
            }
        }
    }

    /// <summary>Initial rendered phrase before any variant substitution, enabling single-word revert.</summary>
    public string Original
    {
        get => original;
        set
        {
            if (Set(ref original, value ?? ""))
                ModelNotify.Notify(this, PropertyChanged, nameof(CanRevertWord));
        }
    }

    /// <summary>The exact variant text most recently applied to this word (preserved even when Smart AI inflects <see cref="Current"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ActiveVariant { get => activeVariant; set => Set(ref activeVariant, value ?? ""); }

    /// <summary>The variant that stands in the translation now, as it was offered, even when it was inflected there.</summary>
    [JsonIgnore]
    public string AppliedVariant => activeVariant.Length > 0 ? activeVariant : current.Trim();

    /// <summary>Where the word stands in the translation, once the user has pointed at it. Null after any change of the text.</summary>
    [JsonIgnore]
    public int? OutputStart { get => outputStart; set => Set(ref outputStart, value); }

    /// <summary>True when the translation has had identical words since this one was replaced, or the place of the
    /// replacement is unknown. Then the only one left may be another word.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HadIdenticalWords { get => hadIdenticalWords; set => Set(ref hadIdenticalWords, value); }

    /// <summary>True when the translation has no such word (deleted or rewritten), so there is nothing to replace locally.</summary>
    [JsonIgnore]
    public bool IsMissing { get => isMissing; set => Set(ref isMissing, value); }

    /// <summary>True when the word is missing and the exact text before its replacement is not known either.</summary>
    [JsonIgnore]
    public bool NeedsAiToRevert { get => needsAiToRevert; set => Set(ref needsAiToRevert, value); }

    /// <summary>True when the model did not name the word, so <see cref="Current"/> came from the user's selection.</summary>
    internal bool IsCurrentSelected { get; set; }

    /// <summary>States before and after each replacement, so that undo and redo bring back the matching one.</summary>
    internal List<InsightState> States { get; set; } = [];

    /// <summary>True when this insight originated from (or was merged into) a full-translation scan.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromFullScan { get => fromFullScan; set => Set(ref fromFullScan, value); }

    /// <summary>False in the history written by older versions, which saved a word with the marks selected around it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSavedWithoutOuterMarks { get => isSavedWithoutOuterMarks; set => Set(ref isSavedWithoutOuterMarks, value); }

    public string Kind
    {
        get => kind;
        set
        {
            if (Set(ref kind, value ?? ""))
                ModelNotify.Notify(this, PropertyChanged, nameof(HasKind));
        }
    }

    /// <summary>Optional brief contextual note explaining why this word carries nuance.</summary>
    public string Note
    {
        get => note;
        set
        {
            if (Set(ref note, value ?? ""))
                ModelNotify.Notify(this, PropertyChanged, nameof(HasNote), nameof(NoteTip));
        }
    }

    public List<Alternative> Alternatives
    {
        get => alternatives;
        set => Set(ref alternatives, value ?? []);
    }

    [JsonIgnore]
    public bool HasCurrent => !string.IsNullOrWhiteSpace(current);

    [JsonIgnore]
    public bool HasKind => !string.IsNullOrWhiteSpace(kind);

    [JsonIgnore]
    public bool HasNote => !string.IsNullOrWhiteSpace(note);

    /// <summary>Returns <see cref="Note"/> when non-empty, or <c>null</c> so Avalonia suppresses blank tooltips.</summary>
    [JsonIgnore]
    public string? NoteTip => HasNote ? note : null;

    [JsonIgnore]
    public bool CanRevertWord =>
        HasCurrent && !string.IsNullOrWhiteSpace(original) &&
        !string.Equals(original.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when an enabled Glossary rule currently governs <see cref="Word"/> for this language pair.</summary>
    [JsonIgnore]
    public bool IsInGlossary { get => isInGlossary; set => Set(ref isInGlossary, value); }

    /// <summary>True when <see cref="Word"/> is matched by a Do-Not-Translate Glossary rule.</summary>
    [JsonIgnore]
    public bool IsDoNotTranslate { get => isDoNotTranslate; set => Set(ref isDoNotTranslate, value); }

    /// <summary>Marks whichever variant matches <see cref="Current"/> (or <see cref="ActiveVariant"/>) as active and refreshes 1..9 shortcut labels.</summary>
    public void SyncActiveState()
    {
        var cur = current.Trim();
        var activeVar = activeVariant.Trim();
        for (var i = 0; i < alternatives.Count; i++)
        {
            var alt = alternatives[i];
            if (alt is null) continue;
            var altText = alt.Text.Trim();
            alt.IsActive = altText.Length > 0 &&
                ((cur.Length > 0 && string.Equals(altText, cur, StringComparison.OrdinalIgnoreCase)) ||
                 (activeVar.Length > 0 && string.Equals(altText, activeVar, StringComparison.OrdinalIgnoreCase)));
            alt.ShortcutLabel = i < 9 ? (i + 1).ToString() : "";
        }
        ModelNotify.Notify(this, PropertyChanged, nameof(HasCurrent), nameof(CanRevertWord));
    }

    /// <summary>Syncs glossary hit badges for this word and its variants against active rules for (<paramref name="from"/>, <paramref name="to"/>),
    /// preferring more specific language-pair rules over wildcard rules.</summary>
    public void SyncGlossaryState(IReadOnlyList<GlossaryEntry>? glossary, string from, string to)
    {
        var src = word.Trim();
        if (src.Length == 0 || glossary is null || glossary.Count == 0)
        {
            IsInGlossary = false;
            IsDoNotTranslate = false;
            foreach (var alt in alternatives)
                if (alt is not null) alt.IsInGlossary = false;
            return;
        }

        GlossaryEntry? matched = null;
        var bestSpecificity = -1;
        foreach (var entry in glossary)
        {
            if (entry is null || !entry.Matches(from, to)) continue;
            var cmp = entry.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!string.Equals(entry.Source.Trim(), src, cmp)) continue;
            var specificity = (IsWildcardScope(entry.From) ? 0 : 1) + (IsWildcardScope(entry.To) ? 0 : 1);
            if (specificity >= bestSpecificity)
            {
                bestSpecificity = specificity;
                matched = entry;
            }
        }

        IsInGlossary = matched is not null;
        IsDoNotTranslate = matched is { Kind: GlossaryRuleKind.DoNotTranslate };

        foreach (var alt in alternatives)
        {
            if (alt is null) continue;
            alt.IsInGlossary = matched is { Kind: GlossaryRuleKind.TranslateAs } &&
                string.Equals(matched.Target.Trim(), alt.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    static bool IsWildcardScope(string? iso)
    {
        var t = iso?.Trim() ?? "";
        return t.Length == 0 || t == "*" || string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates an independent deep copy (resetting transient UI flags like <see cref="Alternative.IsApplying"/>
    /// and <see cref="Alternative.IsKeyboardSelected"/>) for cross-window handoff.</summary>
    internal WordInsight Clone()
    {
        var copy = new WordInsight
        {
            Word = word,
            Current = current,
            Original = original,
            ActiveVariant = activeVariant,
            OutputStart = outputStart,
            HadIdenticalWords = hadIdenticalWords,
            IsMissing = isMissing,
            NeedsAiToRevert = needsAiToRevert,
            IsCurrentSelected = IsCurrentSelected,
            Kind = kind,
            Note = note,
            FromFullScan = fromFullScan,
            States = [.. States],
            Alternatives = alternatives
                .Where(a => a is not null)
                .Select(a => new Alternative { Text = a.Text, Explanation = a.Explanation })
                .ToList(),
        };
        copy.SyncActiveState();
        return copy;
    }

    bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, propertyName);
}
