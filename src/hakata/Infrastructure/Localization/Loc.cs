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
public sealed partial class Loc : INotifyPropertyChanged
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
    // Capture the process's initial OS UI culture before Apply() mutates CultureInfo.CurrentUICulture,
    // so resolving "system" after previewing or switching locales still returns to the real OS language.
    static readonly CultureInfo SystemUiCulture = CultureInfo.CurrentUICulture;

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

    public static Loc Instance { get; }

    static Loc()
    {
        Instance = new();
    }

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
                    try { return string.Format(DefaultCulture, neutralFmt, args); }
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
            return ResolveFromCulture(uiCulture ?? SystemUiCulture);

        var raw = setting.AsSpan().Trim();
        if (raw.Equals(SystemCode, StringComparison.OrdinalIgnoreCase))
            return ResolveFromCulture(uiCulture ?? SystemUiCulture);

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
