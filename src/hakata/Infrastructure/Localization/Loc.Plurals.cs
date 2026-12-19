using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Hakata.Infrastructure;

public sealed partial class Loc
{
    internal sealed class PluralForms
    {
        public string[] Texts { get; }
        public CompositeFormat?[] Parsed { get; }
        public bool[] ParsedReady { get; }
        public string? ZeroText { get; }
        public CompositeFormat? ZeroParsed { get; set; }
        public bool ZeroParsedReady { get; set; }
        public bool HasZeroForm => ZeroText is not null;

        public PluralForms(string raw)
        {
            var parts = raw.Split('|');
            string? zero = null;
            var regular = new List<string>(parts.Length);
            for (var i = 0; i < parts.Length; i++)
            {
                var trimmed = parts[i].AsSpan().Trim();
                if (zero is null && trimmed.StartsWith("=0:", StringComparison.Ordinal))
                    zero = trimmed[3..].TrimStart().ToString();
                else
                    regular.Add(trimmed.ToString());
            }

            if (regular.Count == 0 && zero is not null)
                regular.Add(zero);

            ZeroText = zero;
            Texts = [.. regular];
            Parsed = new CompositeFormat?[Texts.Length];
            ParsedReady = new bool[Texts.Length];
        }
    }

    public static readonly Func<long, int, int> OneOtherPluralRule = static (count, formCount) =>
        formCount <= 1 ? 0 : Math.Abs(count) == 1 ? 0 : formCount - 1;

    public static readonly Func<long, int, int> ZeroOrOnePluralRule = static (count, formCount) =>
        formCount <= 1 ? 0 : Math.Abs(count) <= 1 ? 0 : formCount - 1;

    public static readonly Func<long, int, int> SingleFormPluralRule = static (_, _) => 0;

    public static readonly Func<long, int, int> EastSlavicPluralRule = static (count, formCount) =>
    {
        if (formCount <= 1) return 0;
        var n = Math.Abs(count);
        var m10 = n % 10;
        var m100 = n % 100;
        if (m10 == 1 && m100 != 11) return 0;
        if (m10 is >= 2 and <= 4 && m100 is < 12 or > 14) return formCount >= 3 ? 1 : formCount - 1;
        return formCount >= 3 ? 2 : formCount - 1;
    };

    static readonly ConcurrentDictionary<string, Func<long, int, int>> PluralRuleMap = new(
        new Dictionary<string, Func<long, int, int>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ja"] = SingleFormPluralRule,
            ["zh"] = SingleFormPluralRule,
            ["ru"] = EastSlavicPluralRule,
            ["fr"] = ZeroOrOnePluralRule,
        },
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Picks the grammatically correct form for <paramref name="count"/> and formats it with the count as <c>{0}</c>.
    /// Supports an optional <c>=0:</c> prefix form and <c>|</c>-separated CLDR forms.
    /// </summary>
    public static string Plural(string key, long count) => Instance.PluralCore(key, count);

    /// <summary>
    /// Picks the grammatically correct form for <paramref name="count"/> and formats it with the count as <c>{0}</c>
    /// and <paramref name="arg0"/> as <c>{1}</c>.
    /// </summary>
    public static string Plural<T0>(string key, long count, T0 arg0) => Instance.PluralCore(key, count, arg0);

    /// <summary>
    /// Picks the grammatically correct form for <paramref name="count"/> and formats it with the count as <c>{0}</c>
    /// followed by <paramref name="extraArgs"/>. Forms live in one resource value separated by <c>|</c> in CLDR
    /// order for the locale (en/es/de/fr: one|other; ru: one|few|many; ja/zh-CN: a single form), with an optional
    /// <c>=0:</c> form for zero. A value without <c>|</c> is used for every count.
    /// </summary>
    public static string Plural(string key, long count, params object?[] extraArgs)
    {
        if (extraArgs.Length == 0)
            return Instance.PluralCore(key, count);
        var args = new object?[extraArgs.Length + 1];
        args[0] = count;
        extraArgs.CopyTo(args, 1);
        return Instance.PluralCore(key, count, args);
    }

    /// <summary>Legacy two-key variant: prefer <see cref="Plural(string, long)"/> with <c>|</c>-separated CLDR forms.</summary>
    public static string Plural(string singularKey, string pluralKey, long count)
    {
        var inst = Instance;
        var state = Volatile.Read(ref inst.activeState);
        if (state.Strings.TryGetValue(pluralKey, out var forms) && forms.Contains('|'))
            return inst.PluralCore(pluralKey, count);
        return inst.Format(state.PluralRule(count, 2) == 0 ? singularKey : pluralKey, count);
    }

    static PluralForms GetOrAddPluralForms(LocaleState state, string key, string raw) =>
        state.Plurals.GetOrAdd(key, static (_, r) => new PluralForms(r), raw);

    bool TrySelectPluralForm(LocaleState state, string key, long count, out string rawText, out CompositeFormat? fmt)
    {
        if (!state.Strings.TryGetValue(key, out var raw))
        {
            ReportMissing(key);
            rawText = key;
            fmt = null;
            return false;
        }

        var forms = GetOrAddPluralForms(state, key, raw);
        if (count == 0 && forms.HasZeroForm)
        {
            if (!forms.ZeroParsedReady)
            {
                try { forms.ZeroParsed = CompositeFormat.Parse(forms.ZeroText!); }
                catch (FormatException) { forms.ZeroParsed = GetNeutralFormat(key); }
                forms.ZeroParsedReady = true;
            }
            rawText = forms.ZeroText!;
            fmt = forms.ZeroParsed;
            return true;
        }

        var index = Math.Min(state.PluralRule(count, forms.Texts.Length), forms.Texts.Length - 1);
        if (!forms.ParsedReady[index])
        {
            try { forms.Parsed[index] = CompositeFormat.Parse(forms.Texts[index]); }
            catch (FormatException) { forms.Parsed[index] = GetNeutralFormat(key); }
            forms.ParsedReady[index] = true;
        }
        rawText = forms.Texts[index];
        fmt = forms.Parsed[index];
        return true;
    }

    string PluralCore(string key, long count)
    {
        var state = Volatile.Read(ref activeState);
        if (!TrySelectPluralForm(state, key, count, out var rawText, out var fmt) || fmt is null)
            return rawText;
        try { return string.Format(state.Culture, fmt, count); }
        catch (FormatException) { return rawText; }
    }

    string PluralCore<T0>(string key, long count, T0 arg0)
    {
        var state = Volatile.Read(ref activeState);
        if (!TrySelectPluralForm(state, key, count, out var rawText, out var fmt) || fmt is null)
            return rawText;
        try { return string.Format(state.Culture, fmt, count, arg0); }
        catch (FormatException) { return rawText; }
    }

    string PluralCore(string key, long count, object?[] args)
    {
        var state = Volatile.Read(ref activeState);
        if (!TrySelectPluralForm(state, key, count, out var rawText, out var fmt) || fmt is null)
            return rawText;
        try { return string.Format(state.Culture, fmt, args); }
        catch (FormatException) { return rawText; }
    }

    /// <summary>
    /// Registers or overrides a CLDR plural rule for a language or culture code (e.g. <c>"pl"</c> or <c>"pt-BR"</c>).
    /// </summary>
    public static void RegisterPluralRule(string cultureOrLanguageCode, Func<long, int, int> rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cultureOrLanguageCode);
        ArgumentNullException.ThrowIfNull(rule);
        PluralRuleMap[cultureOrLanguageCode] = rule;
        foreach (var state in Instance.stateCache.Values)
        {
            if (state.Code.Equals(cultureOrLanguageCode, StringComparison.OrdinalIgnoreCase))
                Instance.stateCache.TryRemove(state.Code, out _);
        }
    }

    static Func<long, int, int> ResolvePluralRule(string code, FrozenDictionary<string, string>? strings = null)
    {
        if (strings is not null && strings.TryGetValue("_PluralRule", out var named))
        {
            if (named.Equals("single", StringComparison.OrdinalIgnoreCase)) return SingleFormPluralRule;
            if (named.Equals("zero_or_one", StringComparison.OrdinalIgnoreCase)) return ZeroOrOnePluralRule;
            if (named.Equals("east_slavic", StringComparison.OrdinalIgnoreCase)) return EastSlavicPluralRule;
            if (named.Equals("one_other", StringComparison.OrdinalIgnoreCase)) return OneOtherPluralRule;
        }

        if (PluralRuleMap.TryGetValue(code, out var exact))
            return exact;

        var dash = code.IndexOfAny('-', '_');
        if (dash > 0 && PluralRuleMap.TryGetValue(code[..dash], out var langRule))
            return langRule;

        return OneOtherPluralRule;
    }

    /// <summary>CLDR plural category index (0=one, 1=few|other, 2=other) limited to <paramref name="formCount"/> forms.</summary>
    internal static int PluralIndex(string code, long count, int formCount) =>
        formCount <= 1 ? 0 : ResolvePluralRule(code)(count, formCount);
}
