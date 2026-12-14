using System.Collections.Generic;

namespace Hakata.Models;

/// <summary>One alternative translation with its streamed rationale.</summary>
public sealed class Alternative
{
    public string Text { get; set; } = "";
    public string Explanation { get; set; } = "";
    public bool HasExplanation => Explanation.Length > 0;
}

/// <summary>Word-level insight: a word worth offering variants for.</summary>
public sealed class WordInsight
{
    public string Word { get; set; } = "";
    public string Current { get; set; } = "";
    public string Kind { get; set; } = "";
    public List<Alternative> Alternatives { get; set; } = [];
}
