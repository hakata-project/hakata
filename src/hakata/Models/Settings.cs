using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hakata.Infrastructure;
using Hakata.Services;

namespace Hakata.Models;

/// <summary>File format of settings.json: indented, enums as their lowercase token.</summary>
public static class AppJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        // raw ints are rejected: "Tier": 99 must not load as an undefined enum value
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };
}

/// <summary>Per-1M-token pricing pair for one model on a provider.</summary>
public sealed class ModelPrice
{
    public double Input { get; set; }
    public double Output { get; set; }
}

/// <summary>One provider: a named OpenAI-compatible connection with its own default model.</summary>
public sealed class ProviderConfig
{
    public string Name { get; set; } = "";  // what the per-slot pickers show, and how a route finds it
    public string BaseUrl { get; set; } = "";

    // the key in memory is always the plain one; only what lands in settings.json is encrypted
    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    string unreadableKey = "";

    /// <summary>The ciphertext of a stored key that could not be decrypted, e.g. while the macOS Keychain
    /// denies access. Saving writes it back unchanged, so the key works again once it can be read.
    /// Empty when there is a usable key: a newly typed one replaces it.</summary>
    internal string UnreadableKey
    {
        get => ApiKey.Length == 0 ? unreadableKey : "";
        init => unreadableKey = value;
    }

    /// <summary><see cref="UnreadableKey"/> for a copy of this provider with <paramref name="newBaseUrl"/>:
    /// empty for another server, which must never receive this key.</summary>
    internal string UnreadableKeyFor(string newBaseUrl) =>
        OpenAiCompatibleProvider.SameOrigin(BaseUrl, newBaseUrl) ? UnreadableKey : "";

    /// <summary>The same key as the file carries it: ciphertext, or the plain value of an older file.</summary>
    [JsonPropertyName("ApiKey")]
    public string StoredKey
    {
        get => ApiKey.Length == 0 ? unreadableKey : KeyProtector.Protect(ApiKey);
        set
        {
            var stored = value ?? "";
            ApiKey = KeyProtector.Unprotect(stored);
            unreadableKey = ApiKey.Length == 0 ? stored : "";
        }
    }

    // the model a slot that names this provider and no model sends
    public string Model { get; set; } = "";

    // hand-entered model ids the provider accepts but its /models listing may not show; offered in the
    // model pickers only - nothing retries or falls back to them on its own
    public List<string> ExtraModels { get; set; } = [];

    // per-model prices (per 1M tokens) for models on this provider; empty key ("") applies when a route has no model id
    public Dictionary<string, ModelPrice> ModelPrices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Looks up a configured price for <paramref name="model"/> on this provider (case-insensitive).</summary>
    public bool TryGetPrice(string? model, out ModelPrice price)
    {
        price = null!;
        if (ModelPrices is null || ModelPrices.Count == 0) return false;
        var key = model?.Trim() ?? "";
        if (ModelPrices.TryGetValue(key, out var direct) && direct is not null)
        {
            price = direct;
            return true;
        }
        foreach (var (k, v) in ModelPrices)
        {
            if (v is not null && string.Equals(k.Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                price = v;
                return true;
            }
        }
        return false;
    }

    /// <summary>Sets the price for <paramref name="model"/> on this provider.</summary>
    public void SetPrice(string? model, double input, double output)
    {
        ModelPrices ??= new(StringComparer.OrdinalIgnoreCase);
        var key = model?.Trim() ?? "";
        if (ModelPrices.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            var normalized = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in ModelPrices)
                if (v is not null) normalized[k.Trim()] = v;
            ModelPrices = normalized;
        }
        ModelPrices[key] = new ModelPrice { Input = input, Output = output };
    }

    /// <summary>Case-insensitive match on the trimmed name; the one rule every name comparison uses.</summary>
    public static bool SameName(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>First item whose label matches <paramref name="name"/> (SameName), else the first item,
    /// else <paramref name="fallback"/> when the list is empty.</summary>
    public static T? FirstNamed<T>(IReadOnlyList<T> items, string? name, Func<T, string?> label, T? fallback) where T : class
    {
        var wanted = name?.Trim() ?? "";
        if (wanted.Length > 0)
        {
            var named = items.FirstOrDefault(item => SameName(label(item), wanted));
            if (named is not null) return named;
        }
        return items.Count > 0 ? items[0] : fallback;
    }
}

/// <summary>One user-defined HTTP header sent on provider requests.</summary>
public sealed class CustomHeader
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>Where one request goes: the connection it is sent to, the model and the reasoning effort.</summary>
public enum QuickTranslateAction
{
    ShowPopup,
    PasteResult,
}

/// <summary>Which releases the update check offers.</summary>
public enum UpdateChannel
{
    /// <summary>Never chosen: a beta build follows betas, a stable build follows stable releases.</summary>
    Default,
    Stable,
    Beta,
}

/// <summary>Language used for Word Insights categories, contextual notes, and nuance explanations.</summary>
public enum InsightExplanationLanguage
{
    Ui,
    Source,
    Target,
    English,
}

/// <summary>Auto-detect language routing rule: when detected source language matches <see cref="SourceIso"/>,
/// automatically route translation to <see cref="TargetIso"/>.</summary>
public sealed class LanguageRouteRule
{
    public bool Enabled { get; set; } = true;
    public string SourceIso { get; set; } = "";
    public string TargetIso { get; set; } = "";
}

public sealed record ProviderRoute(
    string Provider,
    string BaseUrl,
    string ApiKey,
    string Model,
    string Effort,
    double InputPricePerMTok = 0,
    double OutputPricePerMTok = 0);

/// <summary>User's own providers plus app state that outlives a run.</summary>
public sealed class AppSettings
{
    // the providers, all equal; a slot that names none uses the first one
    public List<ProviderConfig> Providers { get; set; } = [];

    public string BasicModel { get; set; } = "";     // optional per-tier overrides
    public string StandardModel { get; set; } = "";
    public string BestModel { get; set; } = "";

    // provider a tier or a speech slot sends to; empty means the first provider
    public string BasicProvider { get; set; } = "";
    public string StandardProvider { get; set; } = "";
    public string BestProvider { get; set; } = "";
    public string SpeechProvider { get; set; } = "";
    public string SoundProvider { get; set; } = "";

    // speech-to-text model sent to /audio/transcriptions by the mic button; empty lets the provider use its default
    public string SpeechModel { get; set; } = "";

    // transcription endpoint; empty means "derive it from BaseUrl" (ProviderUrls.AudioUrl)
    public string SpeechUrl { get; set; } = "";

    // text-to-speech model sent to /audio/speech by the sound button; empty lets the provider use its default
    public string SoundModel { get; set; } = "";

    // voice name; empty lets the provider use its own default voice
    public string SoundVoice { get; set; } = "";

    // speech endpoint; empty means "derive it from BaseUrl" (ProviderUrls.SpeakUrl)
    public string SoundUrl { get; set; } = "";

    // manual speech prices for providers that publish no rate and no usage cost; 0 = unset.
    // Used only when the response's usage.cost and the published catalog rate are both missing.
    public double SpeechPricePerMinute { get; set; }
    public double SoundPricePerMChars { get; set; }

    // keep the rendered clips on disk: the same translation plays without a new request
    public bool CacheSound { get; set; } = true;

    public const int MaxSoundCacheEntries = 200;

    // how many of the newest history entries keep their audio besides the favorites; 0 keeps none
    public int SoundCacheEntries { get; set; } = 20;

    // reasoning effort sent as reasoning_effort; empty = let the provider decide
    public string ReasoningEffort { get; set; } = "";
    public string BasicEffort { get; set; } = "";     // optional per-tier overrides
    public string StandardEffort { get; set; } = "";
    public string BestEffort { get; set; } = "";

    // request and network parameters
    public const double DefaultTemperature = 0.2;
    public double Temperature { get; set; } = DefaultTemperature;

    public static double ClampTemperature(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 2.0) : DefaultTemperature;
    public int MaxTokens { get; set; }
    public int ChunkThreshold { get; set; } = Services.TextChunker.LongInputThreshold;
    public int LocalChunkThreshold { get; set; } = Services.TextChunker.LocalLongInputThreshold;
    public bool TranslateOnlyChangedCloud { get; set; }
    public bool TranslateOnlyChangedLocal { get; set; }

    /// <summary>The length above which a text for <paramref name="route"/> is split, or 0 when splitting is off.</summary>
    public int ChunkThresholdFor(ProviderRoute route) =>
        SecretGuard.IsLocalEndpoint(route.BaseUrl) ? Math.Min(ChunkThreshold, LocalChunkThreshold) : ChunkThreshold;

    /// <summary>Whether an edited text for <paramref name="route"/> reuses unchanged parts of the previous translation.</summary>
    public bool TranslateOnlyChangedFor(ProviderRoute route) =>
        SecretGuard.IsLocalEndpoint(route.BaseUrl) ? TranslateOnlyChangedLocal : TranslateOnlyChangedCloud;

    public string ProxyUrl { get; set; } = "";
    public List<CustomHeader> CustomHeaders { get; set; } = [];

    // ui state
    public string SourceLang { get; set; } = "auto";
    public string TargetLang { get; set; } = "en";
    public List<string> FavoriteLanguages { get; set; } = [];
    public List<string> FavoriteModels { get; set; } = [];
    // follow the OS until the user picks a side: the header button then cycles light → dark → system
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public string UiLanguage { get; set; } = Loc.SystemCode;
    public bool OptionsVisible { get; set; }
    public bool SidebarVisible { get; set; } = true;
    public const double DefaultSidebarWidth = 210;
    public const double MinSidebarWidth = 150; // the splitter and the settings input clamp to these
    public const double MaxSidebarWidth = 420;
    public double SidebarWidth { get; set; } = DefaultSidebarWidth; // dragged width of the history sidebar
    public const int ExperimentalTabIndex = 10; // hidden outside Hakata Midnight
    public const int AboutTabIndex = 11;
    public const int SettingsTabCount = 12; // the TabItems of SettingsWindow.axaml
    public const string AnyOtherLanguageIso = "*";
    public int SettingsTab { get; set; } // the tab the settings dialog opens on, remembered across runs
    public bool OnboardingCompleted { get; set; } // true once the user completes or skips the first-run wizard
    public QualityTier Tier { get; set; } = QualityTier.Standard;

    // a Latin-letter line under texts in a non-Latin script, one extra request for each such text
    public bool Transliteration { get; set; } = true;

    // romanising a long text reads as noise, so the line stops past this many source characters
    public int TransliterationMaxChars { get; set; } = 400;

    // false leaves the source pane alone and romanises only the translation
    public bool TransliterationOnSource { get; set; } = true;

    // false spends no request on text in the language of the interface, which the user can read
    public bool TransliterationOnUiLanguage { get; set; }

    /// <summary>Whether this source text gets a transliteration at all.</summary>
    public bool WantsTransliteration(string source) =>
        Transliteration && TransliterationMaxChars > 0 && source.Length <= TransliterationMaxChars;

    // alternatives and word insights ride the history entry, so a restore shows them without a new
    // request; false keeps them on screen only and never writes them to the history
    public bool SaveExtras { get; set; } = true;

    // word insights ("nuance variants for individual words") configuration
    public const int DefaultAutoInsightsMaxChars = 400;
    public const int DefaultInsightsMaxWords = 4;
    public const int MinInsightsMaxWords = 1;
    public const int MaxInsightsMaxWords = 6;
    public const int DefaultInsightsVariantsPerWord = 3;
    public const int MinInsightsVariantsPerWord = 2;
    public const int MaxInsightsVariantsPerWord = 5;

    public bool AutoInsights { get; set; }
    /// <summary>The user has answered the offer to turn on <see cref="AutoInsights"/>, which is then not repeated.</summary>
    public bool AutoInsightsAsked { get; set; }
    public int AutoInsightsMaxChars { get; set; } = DefaultAutoInsightsMaxChars;
    // the provider, model and reasoning effort of word insights; all empty means the route that writes the translation
    public string InsightsProvider { get; set; } = "";
    public string InsightsModel { get; set; } = "";
    public string InsightsEffort { get; set; } = "";
    public int InsightsMaxWords { get; set; } = DefaultInsightsMaxWords;
    public int InsightsVariantsPerWord { get; set; } = DefaultInsightsVariantsPerWord;
    public InsightExplanationLanguage InsightsExplanationLanguage { get; set; } = InsightExplanationLanguage.Ui;

    /// <summary>Whether this source text automatically requests word insights after translation.</summary>
    public bool WantsAutoInsights(string source) =>
        AutoInsights && AutoInsightsMaxChars > 0 && source.Length <= AutoInsightsMaxChars;

    // read the release feed quietly at launch; only a newer release shows itself (header button)
    public bool CheckUpdatesOnLaunch { get; set; } = true;

    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Default;

    // the release the user chose to ignore: the launch check stays quiet until a different one appears
    public string IgnoredUpdateTag { get; set; } = "";

    // open the release notes once after an update; needs CheckUpdatesOnLaunch, as both ask GitHub
    public bool ShowNotesAfterUpdate { get; set; } = true;

    // what goes to the profile's logs folder; Max also records the texts sent to the provider
    public LogLevel LogLevel { get; set; } = LogLevel.Normal;

    // the version whose release notes this profile has already been offered; empty in settings from 1.4.2 and older
    public string LastNotesVersion { get; set; } = "";

    // global hotkeys and quick-translate popup (Windows, Linux Wayland, and macOS)
    public const string DefaultGlobalHotkey = "Ctrl+Alt+T";
    // On Wayland a new shortcut makes the desktop ask the user, so there it waits until they choose one.
    public static string DefaultContextHotkey => LinuxSession.IsNativeWayland ? "" : "Ctrl+Alt+J";
    public bool GlobalHotkeyEnabled { get; set; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
    public string GlobalHotkey { get; set; } = DefaultGlobalHotkey;
    // takes the selected text as context for Quick Translate; empty turns it off
    public string ContextHotkey { get; set; } = DefaultContextHotkey;
    public bool DoubleCopyEnabled { get; set; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
    public bool AccessibilityPrompted { get; set; }
    public bool QuickTranslateProtectSecrets { get; set; } = true;
    public bool ProtectSecretsInMainWindow { get; set; } = true;
    public SecretProtectionLevel SecretProtectionLevel { get; set; } = SecretProtectionLevel.Standard;
    public bool SkipSecretCheckForLocalProviders { get; set; }

    /// <summary>Builds <see cref="SecretGuardOptions"/> from the persisted protection level.</summary>
    public SecretGuardOptions BuildSecretGuardOptions() => new(SecretProtectionLevel);

    /// <summary>
    /// True when secret protection should run for the given surface and target provider URL(s).
    /// When <see cref="SkipSecretCheckForLocalProviders"/> is enabled, scanning is skipped only if
    /// every route that may receive the text is local.
    /// </summary>
    public bool ShouldProtectSecrets(bool isQuickTranslate, string? providerBaseUrl, params ReadOnlySpan<string?> additionalRouteUrls)
    {
        if (SecretProtectionLevel == SecretProtectionLevel.Off)
            return false;
        if (isQuickTranslate ? !QuickTranslateProtectSecrets : !ProtectSecretsInMainWindow)
            return false;
        if (!SkipSecretCheckForLocalProviders)
            return true;
        if (!SecretGuard.IsLocalEndpoint(providerBaseUrl))
            return true;
        foreach (var extraUrl in additionalRouteUrls)
        {
            if (!SecretGuard.IsLocalEndpoint(extraUrl))
                return true;
        }
        return false;
    }
    public QuickTranslateAction QuickTranslateAction { get; set; } = QuickTranslateAction.ShowPopup;
    public bool QuickTranslatePinByDefault { get; set; }
    public string QuickTranslateTargetLang { get; set; } = "";
    public string QuickTranslateFallbackLang { get; set; } = "";
    public string QuickTranslatePresetId { get; set; } = "";
    public QualityTier QuickTranslateTier { get; set; } = QualityTier.Standard;
    public string QuickTranslateProvider { get; set; } = "";
    public string QuickTranslateModel { get; set; } = "";
    public string QuickTranslateEffort { get; set; } = "";
    public bool LanguageRulesInQuickTranslate { get; set; } = true;
    public bool LanguageRulesInMainWindow { get; set; } = true;
    public List<LanguageRouteRule> LanguageRouteRules { get; set; } = [];

    /// <summary>Returns the configured target language ISO for <paramref name="detectedIso"/> when an
    /// explicit auto-detect language routing rule matches (exact match first, then "*" wildcard), or null otherwise.</summary>
    public string? ResolveLanguageRouteRule(string? detectedIso, bool isQuickTranslate = true)
    {
        if (isQuickTranslate ? !LanguageRulesInQuickTranslate : !LanguageRulesInMainWindow)
            return null;
        var src = detectedIso?.Trim() ?? "";
        if (src.Length == 0 || string.Equals(src, "auto", StringComparison.OrdinalIgnoreCase))
            return null;
        if (LanguageRouteRules is not { Count: > 0 })
            return null;
        string? familyTarget = null;
        string? wildcardTarget = null;
        foreach (var rule in LanguageRouteRules)
        {
            if (rule is null || !rule.Enabled) continue;
            var ruleSrc = rule.SourceIso?.Trim() ?? "";
            var ruleTgt = rule.TargetIso?.Trim() ?? "";
            if (ruleSrc.Length == 0 || ruleTgt.Length == 0) continue;
            if (Languages.SameLanguageFamily(ruleTgt, src)) continue;
            if (string.Equals(ruleSrc, src, StringComparison.OrdinalIgnoreCase))
                return ruleTgt;
            if (familyTarget is null && Languages.SameLanguageFamily(ruleSrc, src))
                familyTarget = ruleTgt;
            if (wildcardTarget is null && string.Equals(ruleSrc, AnyOtherLanguageIso, StringComparison.Ordinal))
                wildcardTarget = ruleTgt;
        }
        return familyTarget ?? wildcardTarget;
    }

    /// <summary>True when Quick Translate has a dedicated provider, model, or reasoning-effort override.</summary>
    [JsonIgnore]
    public bool HasQuickTranslateModelOverride =>
        !string.IsNullOrWhiteSpace(QuickTranslateProvider) ||
        !string.IsNullOrWhiteSpace(QuickTranslateModel) ||
        !string.IsNullOrWhiteSpace(QuickTranslateEffort);

    // system tray and background launch
    public bool ShowTrayIcon { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartInTray { get; set; }

    // window geometry, restored on the next run
    public const double DefaultWindowWidth = 1040;
    public const double DefaultWindowHeight = 700;
    public double WindowWidth { get; set; } = DefaultWindowWidth;
    public double WindowHeight { get; set; } = DefaultWindowHeight;
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool WindowMaximized { get; set; }

    // translation options
    public TranslationOptions Options { get; set; } = new();

    // legacy/fallback cost estimate per 1M tokens; per-model prices live on ProviderConfig.ModelPrices
    public double InputPricePerMTok { get; set; }
    public double OutputPricePerMTok { get; set; }

    /// <summary>True when at least one provider already carries per-model prices.</summary>
    [JsonIgnore]
    internal bool HasPerModelPrices =>
        Providers.Any(p => p.ModelPrices is { Count: > 0 });

    /// <summary>True when <paramref name="route"/> has an explicit entry in its provider's <see cref="ProviderConfig.ModelPrices"/>.</summary>
    public bool HasExplicitPrice(ProviderRoute route) =>
        Providers.Count > 0 && Connection(route.Provider).TryGetPrice(route.Model, out _);

    /// <summary>Resolved per-1M-token prices for <paramref name="route"/>: the provider's per-model price when set,
    /// else (0, 0) once per-model pricing is in use, else the legacy global fallback.</summary>
    public (double Input, double Output) PricesFor(ProviderRoute route) =>
        ResolvePrices(Providers.Count > 0 ? Connection(route.Provider) : null, route.Model);

    /// <summary>Resolved per-1M-token prices for <paramref name="tier"/>.</summary>
    public (double Input, double Output) PricesFor(QualityTier tier) => PricesFor(Route(tier));

    /// <summary>True once any provider has a base URL; a first run has none.</summary>
    [JsonIgnore]
    public bool HasProvider =>
        Providers.Any(p => !string.IsNullOrWhiteSpace(p.BaseUrl));

    /// <summary>True when this profile should show the first-run onboarding wizard on launch.</summary>
    [JsonIgnore]
    public bool NeedsOnboarding => !OnboardingCompleted && !HasProvider;

    /// <summary>
    /// Where a quality tier sends: its own provider and model when set, else the shared defaults.
    /// Detect and transliteration stay on the basic route; alternatives follow the tier the window is set to,
    /// so they come from the route that wrote the translation. So do insights without a model of their own,
    /// see <see cref="InsightsRoute"/>.
    /// </summary>
    public ProviderRoute Route(QualityTier tier)
    {
        var (provider, model, effort) = tier switch
        {
            QualityTier.Basic => (BasicProvider, BasicModel, BasicEffort),
            QualityTier.Best => (BestProvider, BestModel, BestEffort),
            _ => (StandardProvider, StandardModel, StandardEffort),
        };
        var connection = Connection(provider);
        return MakeRoute(connection, FirstNonEmpty(model, connection.Model).Trim(),
            FirstNonEmpty(effort, ReasoningEffort).Trim());
    }

    /// <summary>
    /// Route for Quick Translate when its dedicated override slot is configured; falls back to
    /// <see cref="Route(QualityTier)"/> for any unspecified field so partial overrides (e.g. model-only
    /// or effort-only) inherit the rest from <paramref name="fallbackTier"/>.
    /// </summary>
    public ProviderRoute QuickTranslateRoute(QualityTier fallbackTier)
    {
        var fallback = Route(fallbackTier);
        if (!HasQuickTranslateModelOverride)
            return fallback;
        var hasProvider = !string.IsNullOrWhiteSpace(QuickTranslateProvider);
        var hasModel = !string.IsNullOrWhiteSpace(QuickTranslateModel);
        var connection = hasProvider ? Connection(QuickTranslateProvider) : Connection(fallback.Provider);
        var model = FirstNonEmpty(QuickTranslateModel, hasProvider ? connection.Model : fallback.Model).Trim();
        // Do not leak a tier's reasoning effort (e.g. BestEffort="high") onto a different Quick Translate provider/model.
        var effortFallback = (hasProvider || hasModel) ? ReasoningEffort : fallback.Effort;
        var effort = FirstNonEmpty(QuickTranslateEffort, effortFallback).Trim();
        return MakeRoute(connection, model, effort);
    }

    /// <summary>Where word insights are asked for: their own provider and model when set, else
    /// <paramref name="translationRoute"/>. Their own reasoning effort applies to either.</summary>
    public ProviderRoute InsightsRoute(ProviderRoute translationRoute)
    {
        var followsTranslation = string.IsNullOrWhiteSpace(InsightsProvider) && string.IsNullOrWhiteSpace(InsightsModel);
        var route = followsTranslation ? translationRoute : RouteFor(InsightsProvider, InsightsModel, effort: null);
        return string.IsNullOrWhiteSpace(InsightsEffort) ? route : route with { Effort = InsightsEffort.Trim() };
    }

    /// <summary>Builds a route for an explicit provider and model (used by the Quick Translate flyout switcher).</summary>
    public ProviderRoute RouteFor(string? providerName, string? model, string? effort = null)
    {
        var connection = Connection(providerName);
        var resolvedModel = FirstNonEmpty(model, connection.Model).Trim();
        var resolvedEffort = FirstNonEmpty(effort, ReasoningEffort).Trim();
        return MakeRoute(connection, resolvedModel, resolvedEffort);
    }

    /// <summary>The connection the mic uploads to; the speech model never falls back to the chat model.</summary>
    [JsonIgnore]
    public ProviderRoute SpeechRoute => RouteFor(SpeechProvider, SpeechModel);

    /// <summary>The connection the sound button posts to.</summary>
    [JsonIgnore]
    public ProviderRoute SoundRoute => RouteFor(SoundProvider, SoundModel);

    /// <summary>
    /// The provider a name refers to. A slot that names none, or names one that is gone, uses the first
    /// provider on the list.
    /// </summary>
    public ProviderConfig Connection(string? providerName) =>
        ProviderConfig.FirstNamed(Providers, providerName, p => p.Name, new ProviderConfig())!;

    ProviderRoute RouteFor(string? providerName, string? model)
    {
        return MakeRoute(Connection(providerName), model?.Trim() ?? "", "");
    }

    (double Input, double Output) ResolvePrices(ProviderConfig? connection, string? model)
    {
        if (connection is not null && connection.TryGetPrice(model, out var modelPrice))
            return (modelPrice.Input, modelPrice.Output);
        return HasPerModelPrices ? (0, 0) : (InputPricePerMTok, OutputPricePerMTok);
    }

    ProviderRoute MakeRoute(ProviderConfig connection, string model, string effort)
    {
        var (input, output) = ResolvePrices(connection, model);
        return new(connection.Name?.Trim() ?? "", connection.BaseUrl?.Trim() ?? "",
            connection.ApiKey?.Trim() ?? "", model, effort, input, output);
    }

    /// <summary>The model the current quality tier will actually send, overrides included.</summary>
    [JsonIgnore]
    public string EffectiveModel => Route(Tier).Model;

    /// <summary>The transcription model to upload to; empty omits it so the provider picks its own default.</summary>
    [JsonIgnore]
    public string EffectiveSpeechModel => SpeechRoute.Model;

    /// <summary>The text-to-speech model to post to; empty omits it so the provider picks its own default.</summary>
    [JsonIgnore]
    public string EffectiveSoundModel => SoundRoute.Model;

    /// <summary>The voice to ask for; empty lets the provider pick its own default.</summary>
    [JsonIgnore]
    public string EffectiveSoundVoice =>
        string.IsNullOrWhiteSpace(SoundVoice) ? "" : SoundVoice.Trim();

    [JsonIgnore]
    public string ProviderLabel
    {
        get
        {
            var route = Route(Tier);
            var where = route.Provider.Length > 0 ? route.Provider
                : route.BaseUrl.Length > 0 ? HostOf(route.BaseUrl)
                : "no provider";
            return route.Model.Length > 0 ? $"{where} · {route.Model}" : $"{where} · no model set";
        }
    }

    static string FirstNonEmpty(string? preferred, string? fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback ?? "" : preferred;

    static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    // settings and history share one directory
    /// <summary>Set by Program.Main to the resolved profile dir. Wins over HAKATA_HOME so the
    /// env var keeps its original meaning (user-set custom home) for Profiles.BaseDir and the dir-mode
    /// check - publishing the profile dir into the env var would make BaseDir return the profile itself.</summary>
    public const string HomeEnvVar = "HAKATA_HOME";
    public static string DefaultBaseDir =>
        Environment.GetEnvironmentVariable(HomeEnvVar) is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hakata");

    internal static string? DirOverride;

    public static string Dir =>
        DirOverride is { Length: > 0 } profileDir ? profileDir : DefaultBaseDir;

    public static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>True when this run could not read the store: writing is disabled so defaults never
    /// land on the user's data, and the caller can say so on the status line.</summary>
    [JsonIgnore]
    public bool PersistenceDisabled { get; internal set; }

    /// <summary>What happened while loading, for the status line: null when the store read fine.</summary>
    [JsonIgnore]
    public string? RecoveryNotice { get; internal set; }
}

