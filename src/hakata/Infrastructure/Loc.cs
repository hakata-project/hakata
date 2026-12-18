using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Threading;

namespace Hakata.Infrastructure;

/// <summary>
/// Runtime UI localization engine backed by standard .NET <c>.resx</c> resources
/// (<c>hakata.Resources.Strings</c>). Supports instant live switching across all open windows via
/// <see cref="INotifyPropertyChanged"/> indexer notifications and <see cref="LanguageChanged"/>.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string SystemCode = "system";
    public const string DefaultCode = "en";

    public sealed record LanguageOption(string Code, string NativeName);

    public static IReadOnlyList<LanguageOption> Supported { get; } =
    [
        new("en", "English"),
        new("ja", "日本語"),
        new("zh-CN", "简体中文"),
        new("es", "Español"),
        new("de", "Deutsch"),
        new("fr", "Français"),
        new("ru", "Русский"),
    ];

    static readonly ResourceManager ResManager = new("hakata.Resources.Strings", typeof(Loc).Assembly);
    static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo(DefaultCode);

    static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    static readonly ConcurrentDictionary<string, PropertyChangedEventArgs> PropertyArgsCache = new(StringComparer.Ordinal);

    interface IWeakSubscriber
    {
        bool TryCollect(out object? target);
        void Invoke(object target);
    }

    sealed class WeakActionSubscriber<T>(T target, Action<T> callback) : IWeakSubscriber where T : class
    {
        readonly WeakReference<T> weak = new(target);

        public bool TryCollect(out object? target)
        {
            if (weak.TryGetTarget(out var live))
            {
                target = live;
                return true;
            }
            target = null;
            return false;
        }

        public void Invoke(object target) => callback((T)target);
    }

    sealed class WeakPropertySubscriber(Observable target, PropertyChangedEventArgs[] props) : IWeakSubscriber
    {
        readonly WeakReference<Observable> weak = new(target);

        public bool TryCollect(out object? target)
        {
            if (weak.TryGetTarget(out var live))
            {
                target = live;
                return true;
            }
            target = null;
            return false;
        }

        public void Invoke(object target)
        {
            var vm = (Observable)target;
            for (var i = 0; i < props.Length; i++)
                vm.NotifyArgs(props[i]);
        }
    }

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

    sealed class LocaleState
    {
        public required string Code { get; init; }
        public required CultureInfo Culture { get; init; }
        public required FrozenDictionary<string, string> Strings { get; init; }
        public required Func<long, int, int> PluralRule { get; init; }
        public ConcurrentDictionary<string, CompositeFormat?> Formats { get; } = new(StringComparer.Ordinal);
        /// <summary>Pre-split plural forms per key (and their parsed formats) so Plural() allocates nothing on the hot path.</summary>
        public ConcurrentDictionary<string, PluralForms> Plurals { get; } = new(StringComparer.Ordinal);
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

    public static Loc Instance { get; } = new();

    readonly object gate = new();
    readonly object weakGate = new();
    readonly List<IWeakSubscriber> weakSubscribers = [];
    readonly ConcurrentDictionary<string, LocaleState> stateCache = new(StringComparer.Ordinal);
    readonly Lazy<FrozenDictionary<string, string>> neutralStrings;
    LocaleState activeState;

    Loc()
    {
        neutralStrings = new Lazy<FrozenDictionary<string, string>>(LoadNeutralStrings, LazyThreadSafetyMode.ExecutionAndPublication);
        activeState = GetOrCreateState(DefaultCode);
    }

    internal static ResourceManager Manager => ResManager;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the UI thread (when an Avalonia app is active) after the active locale changes.</summary>
    public event Action? LanguageChanged;

    /// <summary>Resolved active locale code (e.g. "en", "ja", "zh-CN").</summary>
    public string CurrentCode => Volatile.Read(ref activeState).Code;

    /// <summary>Culture matching <see cref="CurrentCode"/> for resource lookup and formatting.</summary>
    public CultureInfo ActiveCulture => Volatile.Read(ref activeState).Culture;

    public string this[string key] => Get(key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string T(string key) => Instance.Get(key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string T<T0>(string key, T0 arg0) => Instance.Format(key, arg0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string T<T0, T1>(string key, T0 arg0, T1 arg1) => Instance.Format(key, arg0, arg1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string T<T0, T1, T2>(string key, T0 arg0, T1 arg1, T2 arg2) => Instance.Format(key, arg0, arg1, arg2);

    public static string T(string key, params object?[] args) => Instance.Format(key, args);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (Volatile.Read(ref activeState).Strings.TryGetValue(key, out var value)) return value;
        ReportMissing(key);
        return key;
    }

    public string Format<T0>(string key, T0 arg0)
    {
        if (arg0 is object?[] arr) return Format(key, arr);
        var state = Volatile.Read(ref activeState);
        if (!state.Strings.TryGetValue(key, out var template))
        {
            ReportMissing(key);
            return key;
        }
        var fmt = GetOrParseFormat(state, key, template);
        if (fmt is not null)
        {
            try { return string.Format(state.Culture, fmt, arg0); }
            catch (FormatException)
            {
                var neutralFmt = GetNeutralFormat(key);
                if (neutralFmt is not null)
                {
                    try { return string.Format(DefaultCulture, neutralFmt, arg0); }
                    catch (FormatException) { }
                }
            }
        }
        return template;
    }

    public string Format<T0, T1>(string key, T0 arg0, T1 arg1)
    {
        var state = Volatile.Read(ref activeState);
        if (!state.Strings.TryGetValue(key, out var template))
        {
            ReportMissing(key);
            return key;
        }
        var fmt = GetOrParseFormat(state, key, template);
        if (fmt is not null)
        {
            try { return string.Format(state.Culture, fmt, arg0, arg1); }
            catch (FormatException)
            {
                var neutralFmt = GetNeutralFormat(key);
                if (neutralFmt is not null)
                {
                    try { return string.Format(DefaultCulture, neutralFmt, arg0, arg1); }
                    catch (FormatException) { }
                }
            }
        }
        return template;
    }

    public string Format<T0, T1, T2>(string key, T0 arg0, T1 arg1, T2 arg2)
    {
        var state = Volatile.Read(ref activeState);
        if (!state.Strings.TryGetValue(key, out var template))
        {
            ReportMissing(key);
            return key;
        }
        var fmt = GetOrParseFormat(state, key, template);
        if (fmt is not null)
        {
            try { return string.Format(state.Culture, fmt, arg0, arg1, arg2); }
            catch (FormatException)
            {
                var neutralFmt = GetNeutralFormat(key);
                if (neutralFmt is not null)
                {
                    try { return string.Format(DefaultCulture, neutralFmt, arg0, arg1, arg2); }
                    catch (FormatException) { }
                }
            }
        }
        return template;
    }

    public string Format(string key, params object?[] args) => FormatCore(key, args);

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
        return inst.Format(count == 1 ? singularKey : pluralKey, count);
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

    /// <summary>Formats a number using <see cref="ActiveCulture"/> without boxing value types.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Number<T>(T value, string? format = "N0") where T : IFormattable =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a currency amount using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Currency(decimal amount, string? format = "C") =>
        amount.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a ratio as a percentage using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Percent(double value, string? format = "P0") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a date using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Date(DateTime value, string? format = "d") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a date using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Date(DateOnly value, string? format = "d") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a date using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Date(DateTimeOffset value, string? format = "d") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a date and time using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string DateTime(DateTime value, string? format = "g") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a date and time using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string DateTime(DateTimeOffset value, string? format = "g") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a time using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Time(DateTime value, string? format = "t") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>Formats a time using <see cref="ActiveCulture"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string Time(TimeOnly value, string? format = "t") =>
        value.ToString(format, Instance.ActiveCulture);

    /// <summary>
    /// Subscribes <paramref name="target"/> to language changes using a weak reference so short-lived
    /// objects never leak and never need manual unsubscription.
    /// </summary>
    public static void SubscribeWeak<T>(T target, Action<T> onChanged) where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(onChanged);
        Instance.AddWeakSubscriber(new WeakActionSubscriber<T>(target, onChanged));
    }

    /// <summary>
    /// Weakly binds <paramref name="propertyNames"/> on <paramref name="target"/> so each property
    /// raises <see cref="INotifyPropertyChanged.PropertyChanged"/> automatically when the UI language changes,
    /// with pre-cached event args and zero allocations per switch.
    /// </summary>
    public static void BindProperties(Observable target, params string[] propertyNames)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (propertyNames.Length == 0) return;

        var args = new PropertyChangedEventArgs[propertyNames.Length];
        for (var i = 0; i < propertyNames.Length; i++)
            args[i] = PropertyArgsCache.GetOrAdd(propertyNames[i], static name => new PropertyChangedEventArgs(name));

        Instance.AddWeakSubscriber(new WeakPropertySubscriber(target, args));
    }

    void AddWeakSubscriber(IWeakSubscriber subscriber)
    {
        lock (weakGate)
            weakSubscribers.Add(subscriber);
    }

    string FormatCore(string key, object?[] args)
    {
        var state = Volatile.Read(ref activeState);
        string template;
        if (state.Strings.TryGetValue(key, out var value)) template = value;
        else
        {
            ReportMissing(key);
            template = key;
        }

        if (args.Length == 0) return template;
        return FormatTemplate(state, key, template, key, args);
    }

    string FormatTemplate(LocaleState state, string cacheKey, string template, string neutralKey, object?[] args)
    {
        var fmt = GetOrParseFormat(state, cacheKey, template);
        if (fmt is not null)
        {
            try
            {
                return string.Format(state.Culture, fmt, args);
            }
            catch (FormatException)
            {
                var neutralFmt = GetNeutralFormat(neutralKey);
                if (neutralFmt is not null)
                {
                    try { return string.Format(CultureInfo.GetCultureInfo(DefaultCode), neutralFmt, args); }
                    catch (FormatException) { }
                }
            }
        }
        return template;
    }

    static readonly ConcurrentDictionary<string, byte> ReportedMissing = new(StringComparer.Ordinal);

    /// <summary>Raised once per unknown key (all builds) so tooling and tests can surface untranslated/typo'd keys.</summary>
    public static event Action<string>? MissingKey;

    static void ReportMissing(string key)
    {
        if (string.IsNullOrEmpty(key) || !ReportedMissing.TryAdd(key, 0)) return;
        System.Diagnostics.Debug.WriteLine($"[Loc] Missing localization key '{key}'");
        MissingKey?.Invoke(key);
    }

    CompositeFormat? GetOrParseFormat(LocaleState state, string key, string template)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (state.Formats.TryGetValue(key, out var cached))
            return cached;

        CompositeFormat? parsed;
        try
        {
            parsed = CompositeFormat.Parse(template);
        }
        catch (FormatException)
        {
            parsed = GetNeutralFormat(key);
        }

        state.Formats.TryAdd(key, parsed);
        return parsed;
    }

    CompositeFormat? GetNeutralFormat(string key)
    {
        var enState = GetOrCreateState(DefaultCode);
        if (enState.Formats.TryGetValue(key, out var cached))
            return cached;

        if (!enState.Strings.TryGetValue(key, out var neutralTemplate))
            return null;

        CompositeFormat? parsed;
        try
        {
            parsed = CompositeFormat.Parse(neutralTemplate);
        }
        catch (FormatException)
        {
            parsed = null;
        }
        enState.Formats.TryAdd(key, parsed);
        return parsed;
    }

    /// <summary>
    /// Resolves a persisted language setting (or <see cref="SystemCode"/>) to one of <see cref="Supported"/>
    /// codes, falling back to <c>"en"</c> when unsupported.
    /// </summary>
    public static string ResolveLanguageCode(string? setting, CultureInfo? uiCulture = null)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return ResolveFromCulture(uiCulture ?? CultureInfo.CurrentUICulture);

        var raw = setting.AsSpan().Trim();
        if (raw.Equals(SystemCode, StringComparison.OrdinalIgnoreCase))
            return ResolveFromCulture(uiCulture ?? CultureInfo.CurrentUICulture);

        if (MatchCanonicalSpan(raw) is { } exact)
            return exact;

        if (raw.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
            return "zh-CN";

        var dash = raw.IndexOfAny('-', '_');
        if (dash > 0 && MatchCanonicalSpan(raw[..dash]) is { } twoLetter)
            return twoLetter;

        return DefaultCode;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static string? MatchCanonicalSpan(ReadOnlySpan<char> code)
    {
        if (code.Length == 2)
        {
            return (char)(code[0] | 0x20) switch
            {
                'e' when (code[1] | 0x20) == 'n' => "en",
                'e' when (code[1] | 0x20) == 's' => "es",
                'j' when (code[1] | 0x20) == 'a' => "ja",
                'd' when (code[1] | 0x20) == 'e' => "de",
                'f' when (code[1] | 0x20) == 'r' => "fr",
                'r' when (code[1] | 0x20) == 'u' => "ru",
                'z' when (code[1] | 0x20) == 'h' => "zh-CN",
                _ => null,
            };
        }

        if (code.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
            code.Equals("zh_CN", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        return null;
    }

    static string ResolveFromCulture(CultureInfo culture)
    {
        if (culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(culture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        return MatchCanonicalSpan(culture.TwoLetterISOLanguageName.AsSpan()) ?? DefaultCode;
    }

    public void Apply(string? languageSetting)
    {
        var resolved = ResolveLanguageCode(languageSetting);
        if (string.Equals(Volatile.Read(ref activeState).Code, resolved, StringComparison.Ordinal))
            return;

        bool changed;
        lock (gate)
        {
            changed = !string.Equals(activeState.Code, resolved, StringComparison.Ordinal);
            if (changed)
                Volatile.Write(ref activeState, GetOrCreateState(resolved));
        }

        if (!changed) return;

        var culture = Volatile.Read(ref activeState).Culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(RaiseChanged);
        else
            RaiseChanged();
    }

    /// <summary>
    /// Loads every supported locale's strings on a background thread so the first live language switch
    /// is as fast as later ones (no resource-set reads on the UI thread).
    /// </summary>
    public static void PreloadAll()
    {
        System.Threading.Tasks.Task.Run(() =>
        {
            foreach (var option in Supported)
            {
                try { Instance.GetOrCreateState(option.Code); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Loc] Preload '{option.Code}' failed: {ex.Message}"); }
            }
        });
    }

    void RaiseChanged()
    {
        var culture = Volatile.Read(ref activeState).Culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        LanguageChanged?.Invoke();

        List<(IWeakSubscriber Subscriber, object Target)>? live = null;
        lock (weakGate)
        {
            if (weakSubscribers.Count > 0)
            {
                live = new List<(IWeakSubscriber, object)>(weakSubscribers.Count);
                var write = 0;
                for (var read = 0; read < weakSubscribers.Count; read++)
                {
                    var sub = weakSubscribers[read];
                    if (sub.TryCollect(out var target))
                    {
                        weakSubscribers[write++] = sub;
                        live.Add((sub, target!));
                    }
                }
                if (write < weakSubscribers.Count)
                    weakSubscribers.RemoveRange(write, weakSubscribers.Count - write);
            }
        }

        if (live is not null)
        {
            for (var i = 0; i < live.Count; i++)
                live[i].Subscriber.Invoke(live[i].Target);
        }
    }

    LocaleState GetOrCreateState(string code) =>
        stateCache.TryGetValue(code, out var state) ? state : stateCache.GetOrAdd(code, CreateState);

    LocaleState CreateState(string code)
    {
        var culture = GetCultureForCode(code);
        var strings = string.Equals(code, DefaultCode, StringComparison.Ordinal)
            ? neutralStrings.Value
            : LoadLocaleStrings(culture);
        return new LocaleState
        {
            Code = code,
            Culture = culture,
            Strings = strings,
            PluralRule = ResolvePluralRule(code, strings),
        };
    }

    static FrozenDictionary<string, string> LoadNeutralStrings()
    {
        var dict = new Dictionary<string, string>(1200, StringComparer.Ordinal);
        ReadResourceSetInto(CultureInfo.InvariantCulture, dict);
        return dict.ToFrozenDictionary(StringComparer.Ordinal);
    }

    FrozenDictionary<string, string> LoadLocaleStrings(CultureInfo culture)
    {
        var neutral = neutralStrings.Value;
        var dict = new Dictionary<string, string>(neutral.Count, StringComparer.Ordinal);
        foreach (var kvp in neutral)
            dict[kvp.Key] = kvp.Value;
        ReadResourceSetInto(culture, dict);
        return dict.ToFrozenDictionary(StringComparer.Ordinal);
    }

    static void ReadResourceSetInto(CultureInfo culture, Dictionary<string, string> target)
    {
        try
        {
            var set = ResManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
            if (set is null) return;
            foreach (DictionaryEntry entry in set)
            {
                if (entry.Key is string key && entry.Value is string value && !string.IsNullOrEmpty(value))
                    target[key] = value;
            }
        }
        catch (MissingManifestResourceException)
        {
        }
    }

    static CultureInfo GetCultureForCode(string code)
    {
        try
        {
            return CultureInfo.GetCultureInfo(code);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo(DefaultCode);
        }
    }
}

/// <summary>A dropdown/picker choice whose <see cref="Label"/> updates dynamically with <see cref="Loc.Instance"/>, or displays a fixed label without subscribing.</summary>
public class LocChoice : Observable
{
    static readonly object RegistryGate = new();
    static readonly List<WeakReference<LocChoice>> Registry = [];
    static bool hooked;

    readonly string? labelKey;
    readonly string? fixedLabel;

    public LocChoice(string? labelKey, string? fixedLabel = null)
    {
        this.labelKey = labelKey;
        this.fixedLabel = fixedLabel;
        if (labelKey is not null)
        {
            lock (RegistryGate)
            {
                Registry.Add(new WeakReference<LocChoice>(this));
                if (!hooked)
                {
                    hooked = true;
                    Loc.Instance.LanguageChanged += RefreshAll;
                }
            }
        }
    }

    // One static subscription with weak references: choices that are no longer used get collected
    // instead of being kept alive (and refreshed) forever by the Loc singleton.
    static void RefreshAll()
    {
        List<LocChoice> live;
        lock (RegistryGate)
        {
            live = new List<LocChoice>(Registry.Count);
            Registry.RemoveAll(w =>
            {
                if (w.TryGetTarget(out var c)) { live.Add(c); return false; }
                return true;
            });
        }
        foreach (var c in live) c.Refresh();
    }

    public string Label => labelKey is not null ? Loc.T(labelKey) : fixedLabel ?? "";

    internal void Refresh() => OnPropertyChanged(nameof(Label));

    public override string ToString() => Label;
}

/// <summary>Typed <see cref="LocChoice"/> carrying a strongly-typed enum or key value.</summary>
public class LocChoice<T> : LocChoice
{
    public LocChoice(T value, string? labelKey, string? fixedLabel = null) : base(labelKey, fixedLabel)
    {
        Value = value;
    }

    public T Value { get; }
}
