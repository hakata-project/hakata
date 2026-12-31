using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Hakata.Infrastructure;

namespace Hakata.Models;

/// <summary>A named bundle of translation options the user can switch to, e.g. "Legal contract".
/// The <see cref="Id"/> is what settings.json references; the name is only for display.</summary>
public sealed class TranslationPreset : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    string id = Guid.NewGuid().ToString("n");
    string name = "";
    string context = "";
    Formality formality = Formality.Default;
    Complexity complexity = Complexity.Standard;
    Style style = Style.Natural;
    Gender speakerGender = Gender.Unknown;
    Gender addresseeGender = Gender.Unknown;

    public string Id { get => id; set => Set(ref id, value ?? ""); }
    public string Name { get => name; set => Set(ref name, value ?? ""); }
    public string Context { get => context; set => Set(ref context, value ?? ""); }
    public Formality Formality { get => formality; set => Set(ref formality, value); }
    public Complexity Complexity { get => complexity; set => Set(ref complexity, value); }
    public Style Style { get => style; set => Set(ref style, value); }
    public Gender SpeakerGender { get => speakerGender; set => Set(ref speakerGender, value); }
    public Gender AddresseeGender { get => addresseeGender; set => Set(ref addresseeGender, value); }

    public override string ToString() => Name;

    internal TranslationPreset Copy() => (TranslationPreset)MemberwiseClone();

    bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, propertyName);
}

/// <summary>The one INPC set idiom for the model classes: HistoryEntry is a record and cannot share a
/// base class, so both it and TranslationPreset delegate here instead of keeping two copies.</summary>
internal static class ModelNotify
{
    public static bool Set<T>(INotifyPropertyChanged sender, PropertyChangedEventHandler? handler,
        ref T field, T value, string? name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        handler?.Invoke(sender, new PropertyChangedEventArgs(name!));
        return true;
    }

    public static void Notify(INotifyPropertyChanged sender, PropertyChangedEventHandler? handler,
        params string[] names)
    {
        foreach (var name in names) handler?.Invoke(sender, new PropertyChangedEventArgs(name));
    }
}

/// <summary>A terminology rule: either translate a term as a fixed target or keep it untranslated,
/// optionally scoped to a source/target language pair. Stored per-profile inside <see cref="TranslationOptions.Glossary"/>.</summary>
public sealed class GlossaryEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    string id = Guid.NewGuid().ToString("n");
    string source = "";
    string target = "";
    GlossaryRuleKind kind = GlossaryRuleKind.TranslateAs;
    string from = "";
    string to = "";
    bool enabled = true;
    bool caseSensitive;

    public string Id { get => id; set => Set(ref id, value ?? ""); }
    public string Source { get => source; set => Set(ref source, value ?? ""); }
    public string Target { get => target; set { if (Set(ref target, value ?? "")) Notify(nameof(RuleSummary)); } }

    public GlossaryRuleKind Kind
    {
        get => kind;
        set
        {
            if (Set(ref kind, value))
                Notify(nameof(IsTranslateAs), nameof(RuleSummary));
        }
    }

    /// <summary>ISO-639 source language code, or empty for any source language.</summary>
    public string From
    {
        get => from;
        set { if (Set(ref from, value ?? "")) Notify(nameof(PairLabel)); }
    }

    /// <summary>ISO-639 target language code, or empty for any target language.</summary>
    public string To
    {
        get => to;
        set { if (Set(ref to, value ?? "")) Notify(nameof(PairLabel)); }
    }

    public bool Enabled { get => enabled; set => Set(ref enabled, value); }
    public bool CaseSensitive { get => caseSensitive; set => Set(ref caseSensitive, value); }

    [JsonIgnore]
    public bool IsTranslateAs => kind == GlossaryRuleKind.TranslateAs;

    [JsonIgnore]
    public string RuleSummary =>
        kind == GlossaryRuleKind.DoNotTranslate ? Loc.T("Models_Glossary_DoNotTranslate") : target;

    [JsonIgnore]
    public string PairLabel
    {
        get
        {
            var any = Loc.T("Models_Glossary_Any");
            var fromLabel = string.IsNullOrWhiteSpace(from) ? any : Languages.NameOf(from);
            var toLabel = string.IsNullOrWhiteSpace(to) ? any : Languages.NameOf(to);
            return Loc.T("Models_Glossary_PairFormat", fromLabel, toLabel);
        }
    }

    /// <summary>True when this rule is enabled, valid, and applies to the given source/target language pair.</summary>
    public bool Matches(string sourceLang, string targetLang)
    {
        if (!enabled || string.IsNullOrWhiteSpace(source)) return false;
        if (kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(target)) return false;
        var ruleFrom = NormalizeScope(from);
        var ruleTo = NormalizeScope(to);
        if (ruleTo.Length > 0 && !string.Equals(ruleTo, targetLang, StringComparison.OrdinalIgnoreCase))
            return false;
        if (ruleFrom.Length > 0 && !string.Equals(sourceLang, "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ruleFrom, sourceLang, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    static string NormalizeScope(string? iso)
    {
        var t = iso?.Trim() ?? "";
        return t.Length == 0 || t == "*" || string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase) ? "" : t;
    }

    bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, propertyName);

    void Notify(params string[] names) => ModelNotify.Notify(this, PropertyChanged, names);

    public void RefreshLocalizedLabels() => Notify(nameof(RuleSummary), nameof(PairLabel));

    internal GlossaryEntry Copy() => (GlossaryEntry)MemberwiseClone();
}

/// <summary>Per-request translation options.</summary>
public sealed class TranslationOptions
{
    List<TranslationPreset> presets = [];
    List<GlossaryEntry> glossary = [];

    public Formality Formality { get; set; } = Formality.Default;
    public Complexity Complexity { get; set; } = Complexity.Standard;
    public Style Style { get; set; } = Style.Natural;
    public Gender SpeakerGender { get; set; } = Gender.Unknown;
    public Gender AddresseeGender { get; set; } = Gender.Unknown;
    public string Context { get; set; } = "";

    int alternativesCount = 3;

    /// <summary>How many alternative translations the Alternatives panel asks for, clamped to 1..5.</summary>
    public int AlternativesCount { get => alternativesCount; set => alternativesCount = Math.Clamp(value, 1, 5); }

    /// <summary>Id of the selected preset; empty means the plain <see cref="Context"/> is used.</summary>
    public string Preset { get; set; } = "";
    public List<TranslationPreset> Presets { get => presets; set => presets = value ?? []; }
    public List<GlossaryEntry> Glossary { get => glossary; set => glossary = value ?? []; }

    /// <summary>The selected preset, matched by id; null when none is selected.</summary>
    [JsonIgnore]
    public TranslationPreset? ActivePreset
    {
        get
        {
            if (Preset.Length == 0) return null;
            return presets.FirstOrDefault(p => p.Id == Preset);
        }
    }

    /// <summary>The context a prompt gets: the selected preset's own context, else the plain one.</summary>
    [JsonIgnore]
    public string ActiveContext => ActivePreset?.Context ?? Context;

    /// <summary>The text around the translated one (a conversation, a page, a UI), sent beside it.
    /// Unlike <see cref="Context"/> it was not written by the user, so it must not act as an instruction.</summary>
    [JsonIgnore]
    public string ReferenceText { get; private set; } = "";

    /// <summary>One of the marker lines in the text being sent; empty when it has none.</summary>
    [JsonIgnore]
    public string PartMarkExample { get; private set; } = "";

    /// <summary>True when sending a post-edit request where unchanged parts may be omitted from the answer.</summary>
    [JsonIgnore]
    public bool PartMarksForEdit { get; private set; }

    /// <summary>Snapshotted sampling temperature for one run; null falls back to live settings.</summary>
    [JsonIgnore]
    public double? TemperatureOverride { get; private set; }

    /// <summary>Snapshotted max output tokens for one run; null falls back to live settings.</summary>
    [JsonIgnore]
    public int? MaxTokensOverride { get; private set; }

    /// <summary>A copy that keeps its values while the original, its presets and its glossary are edited.</summary>
    public TranslationOptions Snapshot()
    {
        var copy = (TranslationOptions)MemberwiseClone();
        copy.presets = presets.ConvertAll(preset => preset.Copy());
        copy.glossary = glossary.ConvertAll(entry => entry.Copy());
        return copy;
    }

    /// <summary>A copy with snapshotted temperature and max-tokens limits for one run.</summary>
    public TranslationOptions WithLimits(double temperature, int maxTokens)
    {
        var copy = (TranslationOptions)MemberwiseClone();
        copy.TemperatureOverride = temperature;
        copy.MaxTokensOverride = maxTokens;
        return copy;
    }

    /// <summary>A copy with a reference text; the original may be shared with a preset.</summary>
    public TranslationOptions WithReferenceText(string referenceText)
    {
        var copy = (TranslationOptions)MemberwiseClone();
        copy.ReferenceText = referenceText;
        return copy;
    }

    /// <summary>A copy for a request whose text has code lines.</summary>
    public TranslationOptions WithPartMarks(string example)
    {
        var copy = (TranslationOptions)MemberwiseClone();
        copy.PartMarkExample = example;
        copy.PartMarksForEdit = false;
        return copy;
    }

    /// <summary>A copy for a post-edit request whose text has code lines.</summary>
    public TranslationOptions WithEditPartMarks(string example)
    {
        var copy = (TranslationOptions)MemberwiseClone();
        copy.PartMarkExample = example;
        copy.PartMarksForEdit = true;
        return copy;
    }
}
