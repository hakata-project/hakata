using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hakata.Services;

/// <summary>One unit of a post-edit request. <paramref name="Previous"/> is its finished translation, null when the
/// request has none for it. <paramref name="BasisIndex"/> is its index in the window basis when aligned by
/// <see cref="EditTranslation.AlignDocument"/>.</summary>
internal sealed record EditUnit(string Code, string Source, string Separator, string? Previous, int? BasisIndex = null);

/// <summary>A translated unit of a base translation or edit outcome.</summary>
internal sealed record EditDone(string Source, string Separator, string Translation);

/// <summary>A place where the edited text differs from the previous version.</summary>
internal sealed record EditPlace(List<EditUnit> Now, string Former, string? Before, string? After, List<EditDone> Gone);

/// <summary>One line describing a change for the second edit request (R4).</summary>
internal sealed record EditChangeLine(EditUnit? Unit, string Former, string Text, List<string> Quoted)
{
    /// <summary>The codes of the unedited units in which the former wording of the line still stands.</summary>
    public List<string> StandsIn { get; init; } = [];
    /// <summary>True for whitespace-only or pure stop-word edits that should not block R4 propagation.</summary>
    public bool IsTrivial { get; init; }
}

/// <summary>Describes what changed between an earlier translation basis and an edited text, ported verbatim from
/// measure2's R4 layout.</summary>
internal static class EditChanges
{
    /// <summary>A word of a text: a run of letters and digits, one Chinese or Japanese character, or one other character that
    /// is no space.</summary>
    internal readonly record struct Word(string Text, int Start)
    {
        public int End => Start + Text.Length;
        public bool IsWord
        {
            get
            {
                Rune.DecodeFromUtf16(Text, out var rune, out _);
                return Rune.IsLetterOrDigit(rune);
            }
        }
    }

    /// <summary>One change between two texts, empty on the side that has nothing there.</summary>
    internal sealed record Difference(string Old, string Now, int At);

    /// <summary>A unit of the text before the edit. Reference equality distinguishes duplicate texts.</summary>
    sealed class FormerUnit(EditDone done)
    {
        public string Source => done.Source;
        public string Separator => done.Separator;
    }

    /// <summary>Former and present units of one place that are compared as one text.</summary>
    sealed record Group(List<FormerUnit> Former, List<EditUnit> Now)
    {
        public string Old => string.Concat(Former.Select((d, i) => i < Former.Count - 1 ? d.Source + d.Separator : d.Source));
        public string New => string.Concat(Now.Select((u, i) => i < Now.Count - 1 ? u.Source + u.Separator : u.Source));
    }

    /// <summary>A common word this short between two differences does not keep them apart.</summary>
    const int ShortWord = 3;

    /// <summary>Upper bound on LCS DP table cells so huge CJK paragraphs fall back to "rewritten" instead of allocating hundreds of MB.</summary>
    const long MaxLcsCells = 1_000_000;

    static bool ExceedsLcsBudget(string old, string changed)
    {
        var (a, b) = (Words(old), Words(changed));
        var head = 0;
        while (head < a.Count && head < b.Count && a[head].Text == b[head].Text) head++;
        var tail = 0;
        while (tail < a.Count - head && tail < b.Count - head && a[^(tail + 1)].Text == b[^(tail + 1)].Text) tail++;
        return (long)(a.Count - head - tail) * (b.Count - head - tail) > MaxLcsCells;
    }

    /// <summary>Which new item is which old one: the longest common subsequence of equal items, in order.
    /// Trims common prefix/suffix first and caps the remaining DP table at <see cref="MaxLcsCells"/>.</summary>
    public static int?[] Match(IReadOnlyList<string> old, IReadOnlyList<string> changed)
    {
        var head = 0;
        while (head < old.Count && head < changed.Count && old[head] == changed[head]) head++;
        var tail = 0;
        while (tail < old.Count - head && tail < changed.Count - head && old[^(tail + 1)] == changed[^(tail + 1)]) tail++;

        var match = new int?[changed.Count];
        for (var i = 0; i < head; i++) match[i] = i;
        for (var i = 0; i < tail; i++) match[changed.Count - 1 - i] = old.Count - 1 - i;

        var midOld = old.Count - head - tail;
        var midChanged = changed.Count - head - tail;
        if (midOld == 0 || midChanged == 0 || (long)midOld * midChanged > MaxLcsCells)
            return match;

        var length = new int[midOld + 1, midChanged + 1];
        for (var i = midOld - 1; i >= 0; i--)
            for (var j = midChanged - 1; j >= 0; j--)
                length[i, j] = old[head + i] == changed[head + j]
                    ? length[i + 1, j + 1] + 1
                    : Math.Max(length[i + 1, j], length[i, j + 1]);

        for (int i = 0, j = 0; i < midOld && j < midChanged;)
        {
            if (old[head + i] == changed[head + j]) match[head + j++] = head + i++;
            else if (length[i + 1, j] >= length[i, j + 1]) i++;
            else j++;
        }
        return match;
    }

    static int?[]? TryExplicitMatch(IReadOnlyList<EditDone> basis, IReadOnlyList<EditUnit> units)
    {
        var hasExplicit = false;
        var match = new int?[units.Count];
        var lastBasis = -1;
        for (var j = 0; j < units.Count; j++)
        {
            if (units[j].BasisIndex is not { } idx) continue;
            hasExplicit = true;
            if (idx <= lastBasis || idx < 0 || idx >= basis.Count
                || units[j].Previous is null
                || basis[idx].Source != units[j].Source)
                return null;
            match[j] = idx;
            lastBasis = idx;
        }
        return hasExplicit ? match : null;
    }

    /// <summary>The changed places, from the gaps between the units that are matched.</summary>
    public static List<EditPlace> Places(IReadOnlyList<EditDone> basis, IReadOnlyList<EditUnit> units)
    {
        var match = TryExplicitMatch(basis, units);
        if (match is null)
        {
            var hasMatchedPrev = units.Any(u => u.Previous is not null);
            var hasEdited = units.Any(u => u.Previous is null);
            if (hasMatchedPrev && hasEdited)
            {
                var keptIndices = new List<int>(units.Count);
                var keptSources = new List<string>(units.Count);
                for (var j = 0; j < units.Count; j++)
                {
                    if (units[j].Previous is null) continue;
                    keptIndices.Add(j);
                    keptSources.Add(units[j].Source);
                }
                var subMatch = Match(basis.Select(d => d.Source).ToList(), keptSources);
                match = new int?[units.Count];
                for (var k = 0; k < subMatch.Length; k++)
                    match[keptIndices[k]] = subMatch[k];
            }
            else
            {
                match = Match(basis.Select(d => d.Source).ToList(), units.Select(u => u.Source).ToList());
            }
        }
        var places = new List<EditPlace>();
        var (old, now) = (0, 0);
        for (var j = 0; j <= units.Count; j++)
        {
            if (j < units.Count && match[j] is null) continue;
            var i = j < units.Count ? match[j]!.Value : basis.Count;
            if (i > old || j > now)
            {
                var gone = basis.Skip(old).Take(i - old).ToList();
                var former = string.Concat(gone.Select((d, k) => k < gone.Count - 1 ? d.Source + d.Separator : d.Source));
                places.Add(new EditPlace([.. units.Skip(now).Take(j - now)], former,
                    now > 0 ? units[now - 1].Code : null, j < units.Count ? units[j].Code : null, gone));
            }
            (old, now) = (i + 1, j + 1);
        }
        return places;
    }

    public static List<Word> Words(string text)
    {
        var words = new List<Word>();
        var inRun = false;
        for (var elements = StringInfo.GetTextElementEnumerator(text); elements.MoveNext();)
        {
            var element = elements.GetTextElement();
            Rune.DecodeFromUtf16(element, out var first, out _);
            var runs = Rune.IsLetterOrDigit(first) && !IsUnspacedScript(first);
            if (runs && inRun) words[^1] = words[^1] with { Text = words[^1].Text + element };
            else if (!Rune.IsWhiteSpace(first)) words.Add(new Word(element, elements.ElementIndex));
            inRun = runs;
        }
        return words;
    }

    /// <summary>Scripts written without spaces between words (CJK, Thai, Lao, Myanmar, Khmer): tokenize per grapheme cluster.</summary>
    static bool IsUnspacedScript(Rune c) => c.Value is
        (>= 0x0E00 and <= 0x0EFF) // Thai, Lao
        or (>= 0x1000 and <= 0x109F) // Myanmar
        or (>= 0x1780 and <= 0x17FF) // Khmer
        or (>= 0x19E0 and <= 0x19FF) // Khmer Symbols
        or (>= 0x3040 and <= 0x30FF) // Hiragana, Katakana
        or (>= 0x3400 and <= 0x4DBF) // CJK Extension A
        or (>= 0x4E00 and <= 0x9FFF) // CJK Unified Ideographs
        or (>= 0xA9E0 and <= 0xA9FF) // Myanmar Extended-B
        or (>= 0xAA60 and <= 0xAA7F) // Myanmar Extended-A
        or (>= 0xF900 and <= 0xFAFF) // CJK Compatibility
        or (>= 0xFF66 and <= 0xFF9F) // Halfwidth Katakana
        or (>= 0x20000 and <= 0x3FFFF);

    public static List<Difference> Differences(string old, string changed)
    {
        var (a, b) = (Words(old), Words(changed));
        return [.. Ranges(a, b).Select(r => new Difference(Between(old, a, r.OldFrom, r.OldTo), Between(changed, b, r.From, r.To),
            r.From < b.Count ? b[r.From].Start : changed.Length))];
    }

    readonly record struct Range(int OldFrom, int OldTo, int From, int To);

    static List<Range> Ranges(List<Word> a, List<Word> b)
    {
        var head = 0;
        while (head < a.Count && head < b.Count && a[head].Text == b[head].Text) head++;
        var tail = 0;
        while (tail < a.Count - head && tail < b.Count - head && a[^(tail + 1)].Text == b[^(tail + 1)].Text) tail++;
        var match = Match([.. a.Skip(head).Take(a.Count - head - tail).Select(w => w.Text)],
            [.. b.Skip(head).Take(b.Count - head - tail).Select(w => w.Text)]);

        var ranges = new List<Range>();
        var (i, j) = (head, head);
        for (var k = 0; k <= match.Length; k++)
        {
            if (k < match.Length && match[k] is null) continue;
            var (oldAt, at) = k < match.Length ? (head + match[k]!.Value, head + k) : (a.Count - tail, b.Count - tail);
            if (oldAt > i || at > j)
            {
                if (ranges is [.., var last] && j - last.To == 1 && b[last.To].IsWord && b[last.To].Text.Length <= ShortWord)
                    ranges[^1] = new Range(last.OldFrom, oldAt, last.From, at);
                else ranges.Add(new Range(i, oldAt, j, at));
            }
            (i, j) = (oldAt + 1, at + 1);
        }
        return ranges;
    }

    public static string OneLine(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    static List<(string Former, string Now, string Core, string NowCore)>? Unambiguous(string old, string changed)
    {
        var (a, b) = (Words(old), Words(changed));
        var ranges = Ranges(a, b);
        var differingOld = ranges.Where(r => r.OldTo > r.OldFrom).ToList();
        var differingNow = ranges.Where(r => r.To > r.From).ToList();
        string Core(Range pair) => differingOld.Where(r => r.OldFrom >= pair.OldFrom && r.OldTo <= pair.OldTo).ToList() is { Count: > 0 } held
            ? Between(old, a, held.Min(r => r.OldFrom), held.Max(r => r.OldTo)) : "";
        string NowCore(Range pair) => differingNow.Where(r => r.From >= pair.From && r.To <= pair.To).ToList() is { Count: > 0 } held
            ? Between(changed, b, held.Min(r => r.From), held.Max(r => r.To)) : "";
        var common = Enumerable.Range(0, a.Count).Where(i => !ranges.Any(r => i >= r.OldFrom && i < r.OldTo))
            .Zip(Enumerable.Range(0, b.Count).Where(j => !ranges.Any(r => j >= r.From && j < r.To)))
            .ToList();
        foreach (var ((i, j), (nextOld, next)) in common.Zip(common.Skip(1)))
            if (nextOld == i + 1 && next == j + 1 && Gap(old, a, nextOld) != Gap(changed, b, next))
                ranges.Add(new Range(nextOld, nextOld, next, next));

        while (true)
        {
            ranges = Joined(ranges);
            var grew = false;
            var ambiguous = false;
            for (var k = 0; k < ranges.Count; k++)
            {
                var r = ranges[k];
                var (former, now) = (Between(old, a, r.OldFrom, r.OldTo), Between(changed, b, r.From, r.To));
                if (former.Length > 0 && now.Length > 0
                    && (r.OldFrom == 0 || r.From == 0 || Gap(old, a, r.OldFrom) == Gap(changed, b, r.From))
                    && (r.OldTo == a.Count || r.To == b.Count || Gap(old, a, r.OldTo) == Gap(changed, b, r.To))
                    && Occurrences(old, former) == 1 && !changed.Contains(former, StringComparison.Ordinal) && Occurrences(changed, now) == 1)
                    continue;

                var left = r.OldFrom > 0 && r.From > 0 ? 1 : 0;
                var right = r.OldTo < a.Count && r.To < b.Count ? 1 : 0;
                if (left + right == 0) ambiguous = true;
                else
                {
                    ranges[k] = new Range(r.OldFrom - left, r.OldTo + right, r.From - left, r.To + right);
                    grew = true;
                }
            }
            if (grew) continue;
            return ambiguous ? null : [.. ranges.Select(r => (Between(old, a, r.OldFrom, r.OldTo), Between(changed, b, r.From, r.To), Core(r), NowCore(r)))];
        }
    }

    static List<Range> Joined(List<Range> ranges)
    {
        var joined = new List<Range>();
        foreach (var r in ranges.OrderBy(r => r.From).ThenBy(r => r.OldFrom))
            if (joined is [.., var last] && (r.From <= last.To || r.OldFrom <= last.OldTo))
                joined[^1] = new Range(last.OldFrom, Math.Max(last.OldTo, r.OldTo), last.From, Math.Max(last.To, r.To));
            else joined.Add(r);
        return joined;
    }

    static string Gap(string text, List<Word> words, int at) => at > 0 && at < words.Count ? text[words[at - 1].End..words[at].Start] : "";

    public static int Occurrences(string text, string phrase)
    {
        var count = 0;
        for (var at = text.IndexOf(phrase, StringComparison.Ordinal); at >= 0; at = text.IndexOf(phrase, at + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    static bool Stands(string phrase, string text)
    {
        var (wanted, words) = (Words(phrase).Select(w => w.Text).ToList(), Words(text).Select(w => w.Text).ToList());
        return wanted.Count > 0 && Enumerable.Range(0, Math.Max(0, words.Count - wanted.Count + 1))
            .Any(at => words.Skip(at).Take(wanted.Count).SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase));
    }

    // Function words (articles, prepositions, conjunctions, auxiliaries) that carry no entity, gender, or register
    // identity; pronouns (he/she/you/I/он/она/вы/ты/я/er/sie/du/il/elle/tu/él) and negations are deliberately excluded.
    static readonly HashSet<string> TrivialStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // English
        "a", "an", "the", "of", "to", "in", "on", "at", "by", "for", "or", "and", "but", "nor", "so", "as", "if",
        "is", "am", "are", "was", "were", "be", "been", "being", "with", "from", "into", "onto", "that", "this",
        "these", "those", "than", "then", "do", "does", "did", "has", "have", "had",
        // Russian
        "в", "во", "на", "с", "со", "к", "ко", "по", "и", "а", "но", "из", "от", "до", "за", "о", "об", "обо",
        "у", "же", "бы", "ли", "для", "при", "про", "как", "что", "или", "без", "под", "над", "через",
        // German
        "der", "die", "das", "den", "dem", "des", "ein", "eine", "einem", "einen", "einer", "eines", "und", "oder",
        "aber", "mit", "von", "vom", "zu", "zum", "zur", "für", "auf", "an", "am", "im", "aus", "bei", "nach",
        "über", "unter", "ist", "sind", "war",
        // French
        "le", "la", "les", "un", "une", "des", "de", "et", "ou", "mais", "à", "au", "aux", "en", "par", "pour",
        "avec", "sur", "dans", "sous", "est", "sont",
        // Spanish
        "el", "los", "las", "una", "unos", "unas", "y", "e", "o", "u", "pero", "con", "para", "sin", "sobre",
        "entre", "es", "son",
    };

    // Polarity-flipping negations: excluded from Standing (so "not" does not produce stop-word StandsIn noise),
    // but never treated as trivial edits so simultaneous name + negation edits do not block R4 propagation.
    static readonly HashSet<string> NegationStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "not", "no", "не", "ни", "nicht", "ne", "pas",
    };

    static bool IsTrivialWord(string word) => TrivialStopWords.Contains(word);

    static bool IsTrivialPhrase(string phrase)
    {
        var words = Words(phrase).Where(w => w.IsWord).ToList();
        return words.Count == 0 || words.All(w => IsTrivialWord(w.Text));
    }

    static bool IsStandingStopPhrase(string phrase)
    {
        var words = Words(phrase).Where(w => w.IsWord).ToList();
        return words.Count == 0 || words.All(w => TrivialStopWords.Contains(w.Text) || NegationStopWords.Contains(w.Text));
    }

    static string Between(string text, List<Word> words, int from, int to) => from == to ? "" : text[words[from].Start..words[to - 1].End];

    /// <summary>One line for each change, in the order of the edited text.</summary>
    public static List<EditChangeLine> Lines(IReadOnlyList<EditDone> basis, IReadOnlyList<EditUnit> units,
        bool inContext = true, bool standing = true, bool unquoted = true)
    {
        var places = Places(basis, units).Select(p => (Place: p, Former: p.Gone.Select(d => new FormerUnit(d)).ToList())).ToList();
        var moved = Moved([.. places.SelectMany(p => p.Place.Now)], [.. places.SelectMany(p => p.Former)]);

        var lines = new List<EditChangeLine>();
        foreach (var (place, gone) in places)
        {
            var now = place.Now.Where(u => !moved.ContainsKey(u.Code)).ToList();
            var former = gone.Where(f => !moved.ContainsValue(f)).ToList();
            var groups = Groups(former, now);
            var rewritten = now.Where(u => !groups.Any(g => g.Now.Contains(u))).ToList();
            var replaced = Replaced(former, rewritten, groups);
            var removed = Removed(former, replaced, now, groups);

            var shown = new List<FormerUnit>();
            var before = place.Before;
            void ShowRemoved(string? after)
            {
                if (shown.Count > 0) lines.Add(RemovedLine(shown, before, after));
                shown.Clear();
            }

            var next = 0;
            foreach (var unit in place.Now)
            {
                var group = groups.FirstOrDefault(g => g.Now.Contains(unit));
                if ((group?.Former[0] ?? replaced.GetValueOrDefault(unit)) is { } was)
                    for (; next < former.IndexOf(was); next++)
                        if (removed.Contains(former[next])) shown.Add(former[next]);
                ShowRemoved(unit.Code);
                if (!inContext) lines.AddRange(LinesOf(unit, group, moved));
                else if (group is null || unit == group.Now[0])
                    lines.AddRange(InContext(unit, group, replaced.GetValueOrDefault(unit), moved, standing ? units : null, unquoted));
                before = unit.Code;
            }
            shown.AddRange(former.Skip(next).Where(removed.Contains));
            ShowRemoved(place.After);
        }
        return lines;
    }

    static Dictionary<string, FormerUnit> Moved(List<EditUnit> now, List<FormerUnit> gone)
    {
        static string Unnumbered(string text) => TextChunker.ListItemRegex().Replace(text, "");
        var moved = new Dictionary<string, FormerUnit>();
        foreach (var same in new Func<string, string>[] { text => text, Unnumbered })
            foreach (var unit in now.Where(u => !moved.ContainsKey(u.Code)))
                if (gone.FindIndex(f => same(f.Source) == same(unit.Source)) is var at and >= 0)
                {
                    moved[unit.Code] = gone[at];
                    gone.RemoveAt(at);
                }
        return moved;
    }

    static List<string> RealWords(string text) => [.. Words(text).Where(w => w.IsWord).Select(w => w.Text)];

    static int Common(List<string> a, List<string> b) => Match(a, b).Count(m => m is not null);

    static List<Group> Groups(List<FormerUnit> former, List<EditUnit> now)
    {
        var old = former.Select(d => RealWords(d.Source)).ToList();
        var changed = now.Select(u => RealWords(u.Source)).ToList();

        var likeness = new double[old.Count, changed.Count];
        for (var i = 0; i < old.Count; i++)
            for (var j = 0; j < changed.Count; j++)
                if (Common(old[i], changed[j]) is var common && common > 0 && common * 2 >= changed[j].Count)
                    likeness[i, j] = 2.0 * common / (old[i].Count + changed[j].Count);

        var best = new double[old.Count + 1, changed.Count + 1];
        for (var i = old.Count - 1; i >= 0; i--)
            for (var j = changed.Count - 1; j >= 0; j--)
                best[i, j] = Math.Max(Math.Max(best[i + 1, j], best[i, j + 1]), likeness[i, j] > 0 ? likeness[i, j] + best[i + 1, j + 1] : 0);

        var groups = new List<Group>();
        for (int i = 0, j = 0; i < old.Count && j < changed.Count;)
        {
            if (likeness[i, j] > 0 && best[i, j] == likeness[i, j] + best[i + 1, j + 1]) groups.Add(new Group([former[i++]], [now[j++]]));
            else if (best[i, j] == best[i + 1, j]) i++;
            else j++;
        }

        foreach (var group in groups)
        {
            Join(group.Former, former, d => d.Source, group.New, group.Old, d => groups.Any(g => g.Former.Contains(d)));
            Join(group.Now, now, u => u.Source, group.Old, group.New, u => groups.Any(g => g.Now.Contains(u)));
        }
        return groups;
    }

    static void Join<T>(List<T> side, List<T> all, Func<T, string> source, string other, string own, Func<T, bool> taken)
    {
        var left = RealWords(other);
        var ownWords = RealWords(own);
        foreach (var at in Match(ownWords, left).Select((match, i) => (match, i)).Where(x => x.match is not null).Reverse().ToList())
            left.RemoveAt(at.i);

        bool Belongs(int i) => i >= 0 && i < all.Count && !taken(all[i]) && RealWords(source(all[i])) is { Count: > 0 } words
            && Common(words, left) * 2 > words.Count;

        while (Belongs(all.IndexOf(side[0]) - 1)) side.Insert(0, all[all.IndexOf(side[0]) - 1]);
        while (Belongs(all.IndexOf(side[^1]) + 1)) side.Add(all[all.IndexOf(side[^1]) + 1]);
    }

    static Dictionary<EditUnit, FormerUnit> Replaced(List<FormerUnit> former, List<EditUnit> rewritten, List<Group> groups)
    {
        var free = former.Where(d => !groups.Any(g => g.Former.Contains(d))).ToList();
        var replaced = new Dictionary<EditUnit, FormerUnit>();
        foreach (var unit in rewritten)
        {
            var words = RealWords(unit.Source.ToLowerInvariant());
            if (free.MaxBy(d => Common(RealWords(d.Source.ToLowerInvariant()), words)) is not { } alike) break;
            replaced[unit] = alike;
            free.Remove(alike);
        }
        return replaced;
    }

    static List<FormerUnit> Removed(List<FormerUnit> former, Dictionary<EditUnit, FormerUnit> replaced, List<EditUnit> now, List<Group> groups)
    {
        var present = string.Join("\n", now.Select(u => u.Source));
        return [.. former.Where(d => !groups.Any(g => g.Former.Contains(d)) && !replaced.ContainsValue(d)
            && !present.Contains(d.Source, StringComparison.Ordinal))];
    }

    static int Length(string text) => text.Count(c => !char.IsWhiteSpace(c));

    static string Quote(string text) => "\"" + text.ReplaceLineEndings(" ").Replace("\"", "\\\"") + "\"";

    static IEnumerable<EditChangeLine> LinesOf(EditUnit unit, Group? group, Dictionary<string, FormerUnit> moved)
    {
        var code = $"[[{unit.Code}]]";
        if (moved.TryGetValue(unit.Code, out var was))
        {
            var kept = was.Source == unit.Source ? "its wording did not change" : "only its list number changed";
            return [new EditChangeLine(unit, was.Source, $"{code} was moved here; {kept}.", [])];
        }
        if (group is null || ExceedsLcsBudget(group.Old, group.New))
            return [new EditChangeLine(unit, "", $"{code} is new or rewritten.", [])];

        var start = group.Now.TakeWhile(u => u != unit).Sum(u => u.Source.Length + u.Separator.Length);
        var end = unit == group.Now[^1] ? int.MaxValue : start + unit.Source.Length + unit.Separator.Length;
        var all = Differences(group.Old, group.New);
        var mine = all.Where(d => d.At >= start && d.At < end).ToList();

        if (mine.Count == 0) return [new EditChangeLine(unit, group.Old, $"In {code}: only the line breaks or spaces changed.", [])];
        if (mine.Sum(d => Math.Max(Length(d.Old), Length(d.Now))) * 2 > Length(unit.Source))
            return [new EditChangeLine(unit, group.Old, $"{code} is new or rewritten.", [])];

        return mine.DistinctBy(d => (d.Old, d.Now)).Select(d =>
        {
            var (old, now) = (Quote(d.Old), Quote(d.Now));
            var (what, quoted) = d.Old.Length == 0 ? ($"{now} was added", new List<string> { now })
                : d.Now.Length == 0 ? ($"{old} was removed", [old])
                : ($"{old} is now {now}", [old, now]);
            return new EditChangeLine(unit, group.Old, $"In {code}: {what}.", quoted);
        });
    }

    static string Unlisted(string text) => string.Join('\n', text.Split('\n').Select(l => TextChunker.ListItemRegex().Replace(l, "")));

    static EditChangeLine Standing(EditChangeLine line, (string Former, string Now, string Core, string NowCore) pair, Group group, IReadOnlyList<EditUnit> units)
    {
        if (IsStandingStopPhrase(pair.Core)) return line;
        var phrase = Stands(pair.Core, Unlisted(group.New)) ? pair.Former : pair.Core;
        var old = Unlisted(group.Old);
        if (!Stands(phrase, old)) phrase = Unlisted(phrase);
        if (!Stands(phrase, old) || IsStandingStopPhrase(phrase)) return line;
        var codes = units.Where(u => u.Previous is not null && Stands(phrase, Unlisted(u.Source))).Select(u => u.Code).ToList();
        if (codes.Count == 0) return line;
        var quoted = Quote(phrase);
        var named = string.Join(", ", codes.Select(code => $"[[{code}]]"));
        return line with
        {
            Text = $"{line.Text} The text still says {quoted} in {named}: there it stays.",
            Quoted = [.. line.Quoted, quoted],
            StandsIn = codes,
        };
    }

    static IEnumerable<EditChangeLine> InContext(EditUnit unit, Group? group, FormerUnit? replaced, Dictionary<string, FormerUnit> moved,
        IReadOnlyList<EditUnit>? units, bool unquoted)
    {
        if (moved.ContainsKey(unit.Code)) return LinesOf(unit, group, moved);
        if (group is null && replaced is null)
            return [new EditChangeLine(unit, "", $"[[{unit.Code}]] is new: nothing stood there before.", [])];

        var codes = string.Join(", ", (group?.Now ?? [unit]).Select(u => $"[[{u.Code}]]"));
        var (old, now) = (OneLine(group?.Old ?? replaced!.Source), OneLine(group?.New ?? unit.Source));
        if (old == now) return [new EditChangeLine(unit, old, $"In {codes}: only the line breaks or spaces changed.", []) { IsTrivial = true }];

        var rewritten = group is null || ExceedsLcsBudget(old, now)
            || Differences(old, now).Sum(d => Math.Max(Length(d.Old), Length(d.Now))) * 2 > Length(now);
        if (!rewritten && Unambiguous(old, now) is { } pairs)
            return pairs.Select(pair =>
            {
                var (former, present) = (Quote(pair.Former), Quote(pair.Now));
                var trivial = IsTrivialPhrase(pair.Core) && IsTrivialPhrase(pair.NowCore);
                var line = new EditChangeLine(unit, old, $"In {codes}: {former} is now {present}.", [former, present]) { IsTrivial = trivial };
                return units is null ? line : Standing(line, pair, group!, units);
            });

        var named = $"{codes} {(group?.Now.Count > 1 ? "are" : "is")} new or rewritten.";
        if (unquoted) return [new EditChangeLine(unit, old, named, [])];
        var (before, after) = (Quote(old), Quote(now));
        return [new EditChangeLine(unit, old, $"{named} Before the edit: {before}. Now: {after}.", [before, after])];
    }

    static EditChangeLine RemovedLine(List<FormerUnit> removed, string? before, string? after)
    {
        var text = string.Concat(removed.Select((d, i) => i < removed.Count - 1 ? d.Source + d.Separator : d.Source));
        var where = before is null && after is null ? "Removed"
            : before is null ? $"Removed at the beginning, before [[{after}]]"
            : after is null ? $"Removed at the end, after [[{before}]]"
            : $"Removed between [[{before}]] and [[{after}]]";
        var quoted = Quote(text);
        return new EditChangeLine(null, text, $"{where}: {quoted}", [quoted]);
    }
}
