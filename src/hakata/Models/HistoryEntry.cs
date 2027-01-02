using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hakata.Infrastructure;
using Hakata.Services;

namespace Hakata.Models;

/// <summary>The finished parts of a long translation, kept so that a later run need not send them again.</summary>
/// <param name="KeyHash">Stands for everything that decided the translation of the parts.</param>
public sealed record TranslationParts(string KeyHash, bool IsCompleted, List<TranslationPart> Places);

/// <summary>Where a part stands in <see cref="HistoryEntry.Source"/> and in <see cref="HistoryEntry.OriginalOutput"/>.</summary>
public sealed record TranslationPart(int SourceStart, int SourceLength, int OutputStart, int OutputLength, bool IsCut);

public sealed record HistoryEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Bumps the relative timestamp so an open sidebar does not keep saying "just now".</summary>
    public void RaiseAgoChanged() => Notify(nameof(Ago), nameof(AgoShort), nameof(RowToolTip));

    /// <summary>Refreshes all locale-dependent display fields and clears cached route text when the UI language switches.</summary>
    public void RaiseLocalizationChanged()
    {
        if (searchCaches.TryGetValue(this, out var cache))
            cache.Route = null;
        Notify(nameof(Ago), nameof(AgoShort), nameof(Route), nameof(RouteShort), nameof(Target), nameof(RowToolTip));
    }

    // a record may only derive from another record, so the set idiom lives in ModelNotify, not a base
    bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) =>
        ModelNotify.Set(this, PropertyChanged, ref field, value, name);

    void Notify(params string[] names) => ModelNotify.Notify(this, PropertyChanged, names);

    public string Id { get; init; } = Guid.NewGuid().ToString("n");
    public string GroupId { get; set; } = "";
    [NotMapped, JsonIgnore] public string GroupKey => GroupId.Length > 0 ? GroupId : Id;
    public string From { get; init; } = "auto";
    public string To { get; init; } = "en";
    public string Source { get; init; } = "";
    public string Model { get; init; } = "";
    public string PresetName { get; init; } = "";
    public string Formality { get; init; } = "";
    public string Style { get; init; } = "";
    public string Complexity { get; init; } = "";
    public string Context { get; init; } = "";
    string output = "";
    string originalOutput = "";
    public string Output
    {
        get => output;
        set
        {
            if (Set(ref output, value))
                Notify(nameof(OutputPreview), nameof(HasOutputPreview), nameof(RowToolTip));
        }
    }
    public string OriginalOutput
    {
        get => originalOutput;
        set => Set(ref originalOutput, value);
    }
    DateTime at = DateTime.UtcNow;
    public DateTime At
    {
        get => at;
        set
        {
            if (Set(ref at, value))
                Notify(nameof(Ago), nameof(AgoShort), nameof(RowToolTip));
        }
    }
    bool favorite;

    /// <summary>Starred. Notifies, because the sidebar row swaps its star glyph, colour and visibility on the
    /// same control: Refresh syncs rows in place (CollectionSync), so nothing rebuilds the bindings.</summary>
    public bool Favorite
    {
        get => favorite;
        set => Set(ref favorite, value);
    }

    // the romanised sides, stored once the extra request answered: a restored entry shows them again
    // instead of paying for the same call twice
    public string TranslitSource { get; set; } = "";
    public string TranslitTarget { get; set; } = "";

    // alternatives and word insights likewise arrive after the run, so they ride the row as JSON text;
    // a row written before they existed (or a corrupt blob) reads back as empty
    public string AlternativesDescription { get; set; } = "";
    public string AlternativesJson { get; set; } = "";
    public string InsightsJson { get; set; } = "";
    public string InsightVersionsJson { get; set; } = "";
    string partsJson = "";
    public string PartsJson
    {
        get => partsJson;
        set
        {
            if (string.Equals(partsJson, value, StringComparison.Ordinal)) return;
            partsJson = value;
            if (searchCaches.TryGetValue(this, out var cache))
                cache.Parts = null;
        }
    }

    /// <summary>Null when the entry has no parts, or its places do not fit its texts.</summary>
    [NotMapped, JsonIgnore]
    public TranslationParts? Parts
    {
        get
        {
            if (PartsJson.Length == 0) return null;
            var orig = OriginalOutput;
            var cache = searchCaches.GetOrCreateValue(this);
            if (cache.Parts is { } snap && ReferenceEquals(snap.OriginalOutput, orig))
                return snap.Value;

            TranslationParts? result = null;
            try
            {
                var parts = JsonSerializer.Deserialize<TranslationParts>(PartsJson);
                var isValid = parts is { KeyHash.Length: > 0, Places.Count: > 0 }
                    && parts.Places.TrueForAll(place => place is not null &&
                        IsInside(Source, place.SourceStart, place.SourceLength) &&
                        IsInside(orig, place.OutputStart, place.OutputLength));
                if (isValid) result = parts;
            }
            catch (JsonException) { }
            cache.Parts = new PartsCache(orig, result);
            return result;
        }
        init => PartsJson = value is null ? "" : JsonSerializer.Serialize(value);
    }

    static bool IsInside(string text, int start, int length) =>
        start >= 0 && length >= 0 && start <= text.Length - length;

    [NotMapped, JsonIgnore]
    public List<Alternative> Alternatives
    {
        get => ReadList<Alternative>(AlternativesJson);
        set => AlternativesJson = JsonSerializer.Serialize(value);
    }

    [NotMapped, JsonIgnore]
    public List<WordInsight> Insights
    {
        get
        {
            var insights = ReadList<WordInsight>(InsightsJson);
            // Versions before focused lookups saved only full scans, and never wrote Original.
            foreach (var insight in insights)
            {
                if (insight.Original.Length == 0 && insight.HasCurrent) insight.FromFullScan = true;
                if (!insight.IsSavedWithoutOuterMarks) InsightMatcher.CutOuterMarks(insight, Output);
            }
            return insights;
        }
        set
        {
            foreach (var insight in value)
                if (insight is not null) insight.IsSavedWithoutOuterMarks = true;
            InsightsJson = JsonSerializer.Serialize(value);
        }
    }

    /// <summary>Insights of the wordings the user has switched between. Empty until an alternative is applied.</summary>
    [NotMapped, JsonIgnore]
    public List<InsightVersion> InsightVersions
    {
        get => ReadList<InsightVersion>(InsightVersionsJson);
        set => InsightVersionsJson = value.Count == 0 ? "" : JsonSerializer.Serialize(value);
    }

    static List<T> ReadList<T>(string json)
    {
        if (json.Length == 0) return [];
        try
        {
            var raw = JsonSerializer.Deserialize<List<T?>>(json);
            if (raw is null || raw.Count == 0) return [];
            var clean = new List<T>(raw.Count);
            foreach (var item in raw)
                if (item is not null) clean.Add(item);
            return clean;
        }
        catch (JsonException) { return []; }
    }

    // Side-table search cache so record value equality and EF Core mapping stay untouched.
    static readonly ConditionalWeakTable<HistoryEntry, SearchCache> searchCaches = new();

    sealed record PartsCache(string OriginalOutput, TranslationParts? Value);

    sealed class SearchCache
    {
        public string? Route;
        public string? ExtrasForAltsJson;
        public string? ExtrasForInsJson;
        public string ExtrasText = "";
        public volatile PartsCache? Parts;
    }

    internal string CachedRoute =>
        searchCaches.GetOrCreateValue(this).Route ??= Route;

    /// <summary>
    /// Flattened searchable text of stored alternatives and word insights (values only, no JSON keys),
    /// lazily built and invalidated automatically whenever AlternativesJson or InsightsJson changes.
    /// </summary>
    internal string ExtrasSearchText
    {
        get
        {
            var altsJson = AlternativesJson;
            var insJson = InsightsJson;
            if (altsJson.Length == 0 && insJson.Length == 0) return "";
            var cache = searchCaches.GetOrCreateValue(this);
            if (ReferenceEquals(cache.ExtrasForAltsJson, altsJson) &&
                ReferenceEquals(cache.ExtrasForInsJson, insJson))
                return cache.ExtrasText;

            var sb = new StringBuilder();
            if (altsJson.Length > 0)
            {
                foreach (var alt in ReadList<Alternative>(altsJson))
                {
                    if (alt is null) continue;
                    AppendSearchPart(sb, alt.Text);
                    AppendSearchPart(sb, alt.Explanation);
                }
            }
            if (insJson.Length > 0)
            {
                foreach (var ins in ReadList<WordInsight>(insJson))
                {
                    if (ins is null) continue;
                    AppendSearchPart(sb, ins.Word);
                    AppendSearchPart(sb, ins.Current);
                    AppendSearchPart(sb, ins.Kind);
                    AppendSearchPart(sb, ins.Note);
                    if (ins.Alternatives is null) continue;
                    foreach (var alt in ins.Alternatives)
                    {
                        if (alt is null) continue;
                        AppendSearchPart(sb, alt.Text);
                        AppendSearchPart(sb, alt.Explanation);
                    }
                }
            }
            cache.ExtrasText = sb.ToString();
            cache.ExtrasForAltsJson = altsJson;
            cache.ExtrasForInsJson = insJson;
            return cache.ExtrasText;
        }
    }

    static void AppendSearchPart(StringBuilder sb, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (sb.Length > 0) sb.Append(' ');
        sb.Append(value);
    }

    // what this pass cost, frozen at run time so later price edits do not rewrite the past;
    // the sound button adds its own render cost to the same number, the extras add their tokens
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    double cost;

    /// <summary>The row's chip binds its computed values (CostShort/HasCost) off Cost and rows are synced in place, so the setter notifies them itself.</summary>
    public double Cost
    {
        get => cost;
        set
        {
            if (Set(ref cost, value)) Notify(nameof(CostShort), nameof(HasCost), nameof(RowToolTip));
        }
    }

    // the prices in effect when the pass ran, frozen with the cost so the footer can re-render
    // the same number after a restore
    public double InputPricePerMTok { get; set; }
    public double OutputPricePerMTok { get; set; }
    public bool UsageEstimated { get; set; }

    [JsonIgnore] public TokenUsage Usage => new(PromptTokens, CompletionTokens, UsageEstimated);
    // the stored Cost is authoritative: it includes speech cost and any reported usage.cost,
    // which a tokens×prices recomputation could never reproduce
    [JsonIgnore] public string UsageLabel
    {
        get
        {
            var tokens = TokenUsage.TokensText(PromptTokens, CompletionTokens, UsageEstimated);
            return Cost > 0 ? tokens + " · " + Pricing.CostLabel(Cost) : tokens;
        }
    }

    [JsonIgnore] public bool HasCost => Cost > 0;

    /// <summary>Money for this entry, or empty when the run happened before any price was configured.</summary>
    [JsonIgnore]
    public string CostLabel => Cost > 0 ? Pricing.CostLabel(Cost) : "";

    /// <summary>The same money without the estimate tilde: a sidebar row has no space to explain it.</summary>
    [JsonIgnore]
    public string CostShort => Cost > 0 ? "$" + Cost.ToString("0.0000", CultureInfo.InvariantCulture) : "";

    public string Ago => FormatAgo(At);

    internal static string FormatAgo(DateTime at)
    {
        var d = DateTime.UtcNow - at;
        if (d < TimeSpan.FromMinutes(1)) return Loc.T("Models_History_JustNow");
        if (d < TimeSpan.FromHours(1)) return AgoText((int)d.TotalMinutes, "Models_History_MinuteAgo", "Models_History_MinutesAgo");
        if (d < TimeSpan.FromDays(1)) return AgoText((int)d.TotalHours, "Models_History_HourAgo", "Models_History_HoursAgo");
        return AgoText((int)d.TotalDays, "Models_History_DayAgo", "Models_History_DaysAgo");
    }

    static string AgoText(int count, string singularKey, string pluralKey) =>
        Loc.Plural(singularKey, pluralKey, count);

    /// <summary>The same age in a form that fits a 210px sidebar next to the target language and the cost.</summary>
    public string AgoShort => FormatAgoShort(At);

    internal static string FormatAgoShort(DateTime at)
    {
        var d = DateTime.UtcNow - at;
        if (d < TimeSpan.FromMinutes(1)) return Loc.T("Models_History_Now");
        if (d < TimeSpan.FromHours(1)) return Loc.T("Models_History_MinShort", (int)d.TotalMinutes);
        if (d < TimeSpan.FromDays(1)) return Loc.T("Models_History_HourShort", (int)d.TotalHours);
        return Loc.T("Models_History_DayShort", (int)d.TotalDays);
    }

    [JsonIgnore] public string Preview => SingleLinePreview(Source);

    [JsonIgnore] public string OutputPreview => SingleLinePreview(Output);

    [JsonIgnore] public bool HasOutputPreview => OutputPreview.Length > 0;

    internal static string SingleLinePreview(string? text, int limit = 90)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, limit + 16));
        var prevSpace = true;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            prevSpace = false;
            if (sb.Length >= limit + 2) break;
        }
        var normalized = sb.ToString().TrimEnd();
        if (normalized.Length <= limit) return normalized;
        return normalized[..CutIndex(normalized, limit)].TrimEnd() + "…";
    }

    /// <summary>The index to slice at: one back from the limit when it would split a surrogate pair.</summary>
    static int CutIndex(string text, int limit) => char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    public string Route => $"{LanguageNames.Label(From)} → {LanguageNames.Label(To)}";

    /// <summary>Compact route for the 210px sidebar row: ISO codes or Auto → target.</summary>
    [JsonIgnore] public string RouteShort => $"{ShortLang(From)} → {ShortLang(To)}";

    internal static string ShortLang(string iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "?";
        if (string.Equals(iso, "auto", StringComparison.OrdinalIgnoreCase)) return Loc.T("Models_History_Auto");
        return iso.Replace('_', '-').ToUpperInvariant();
    }

    /// <summary>The target language alone: kept for compatibility and tests.</summary>
    [JsonIgnore] public string Target => LanguageNames.Label(To);

    internal static string FormatToolTipTimeLine(DateTime at)
    {
        var utcAt = at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at;
        var localAt = utcAt.ToLocalTime();
        return $"{FormatAgo(at)} · {localAt.ToString("g", CultureInfo.CurrentCulture)}";
    }

    [JsonIgnore]
    public string RowToolTip
    {
        get
        {
            var timeLine = FormatToolTipTimeLine(At);
            var sourceClip = ClipToolTipText(Source, 180);
            var outputClip = ClipToolTipText(Output, 180);
            var body = outputClip.Length > 0 ? $"{sourceClip}\n→ {outputClip}" : sourceClip;
            var meta = PromptTokens > 0 || CompletionTokens > 0
                ? UsageLabel
                : Cost > 0 ? CostLabel : "";
            var runMeta = HistoryGrouping.FormatMetaSummary(this);
            var sb = new StringBuilder();
            sb.Append(Route);
            if (runMeta.Length > 0) sb.Append('\n').Append(runMeta);
            sb.Append('\n').Append(body);
            sb.Append('\n').Append(timeLine);
            if (meta.Length > 0) sb.Append(" · ").Append(meta);
            return sb.ToString();
        }
    }

    internal static string ClipToolTipText(string? text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var trimmed = text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
        return trimmed.Length <= limit ? trimmed : trimmed[..CutIndex(trimmed, limit)].TrimEnd() + "…";
    }
}
