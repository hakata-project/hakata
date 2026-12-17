using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// The only writer of settings.json. Save points, and nothing else: main window close, settings
/// dialog save (theme included), the theme toggle, preset edits and an auto-filled price.
/// </summary>
public sealed class SettingsService
{
    public AppSettings Settings { get; }

    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this instance
    // must keep writing the profile's settings.json it was built for, never the new profile's
    readonly string dir = AppSettings.Dir;
    readonly string filePath = AppSettings.FilePath;
    readonly ModelCatalogCache catalogCache;
    byte[]? dek;

    internal static readonly TimeSpan CatalogCacheTtl = ModelCatalogCache.CatalogCacheTtl;

    internal sealed record CachedCatalogs(
        IReadOnlyList<ModelListing> Chat,
        IReadOnlyList<ModelListing> Speech,
        IReadOnlyList<ModelListing> Sound,
        DateTimeOffset FetchedAtUtc)
    {
        internal bool IsFresh(DateTimeOffset now) => now - FetchedAtUtc < CatalogCacheTtl;
    }

    public SettingsService(AppSettings settings) : this(settings, dek: null) { }

    internal SettingsService(AppSettings settings, byte[]? dek)
    {
        Settings = settings;
        this.dek = dek;
        catalogCache = new ModelCatalogCache(dir, () => Settings.PersistenceDisabled, () => this.dek);
    }

    internal CachedCatalogs? GetCachedCatalogs(string url, string apiKey) =>
        catalogCache.Get(url, apiKey);

    internal void SetCachedCatalogs(string url, string apiKey, CachedCatalogs catalogs) =>
        catalogCache.Set(url, apiKey, catalogs);

    internal void AdoptKey(byte[] key) => dek = key;

    /// <summary>Encrypts a legacy plaintext settings.json in <paramref name="profileDir"/> if present
    /// (no-op when missing, already encrypted, or unreadable).</summary>
    internal static void EncryptPlaintextIfPresent(string profileDir, byte[] key)
    {
        var path = Path.Combine(profileDir, "settings.json");
        try
        {
            if (!File.Exists(path) || HistoryCrypto.IsEncryptedAt(path)) return;
            var bytes = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes);
            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options);
            if (settings is null) return;
            Normalize(settings);
            WriteEncrypted(path, key, settings);
        }
        catch (Exception)
        {
            // leave unreadable or locked files untouched
        }
    }

    public static AppSettings Load() => Load(dek: null);

    internal static AppSettings Load(byte[]? dek)
    {
        // a data root this user cannot write may be owned by another local user: never read a
        // planted settings.json from it (Program.Main refuses such a root at startup; this guards
        // every direct load) — defaults plus a notice, and nothing is ever written back
        if (StoreFile.DirNotWritableByCurrentUser(AppSettings.Dir))
            return Transient($"the data directory {AppSettings.Dir} is not writable by this user (owned by someone else?); using defaults, changes are not saved");
        if (!File.Exists(AppSettings.FilePath)) return FreshInstall();
        try
        {
            // settings.json is KB-scale; a huge one is refused before it is read, and the
            // transient posture below keeps it untouched (writing disabled this run)
            var bytes = StoreFile.ReadAllBytesCapped(AppSettings.FilePath, StoreFile.MaxStoreBytes);
            var diskKeyRead = HistoryCrypto.ReadKey(AppSettings.Dir);
            var keyRead = dek is not null
                ? new HistoryCrypto.KeyRead(HistoryCrypto.KeyKind.Machine, dek)
                : diskKeyRead;

            var isEncrypted = HistoryCrypto.IsEncrypted(bytes);
            if (!isEncrypted && diskKeyRead.Kind != HistoryCrypto.KeyKind.Missing)
            {
                return Transient("plaintext settings.json refused because a profile key already exists; changes are not saved this run");
            }
            if (isEncrypted)
            {
                var key = dek ?? (keyRead.Kind == HistoryCrypto.KeyKind.Machine ? keyRead.Dek : null);
                if (key is null)
                {
                    return Transient(keyRead.Kind == HistoryCrypto.KeyKind.Password
                        ? "settings.json is password-protected — unlock the profile to load it"
                        : "settings.json is encrypted but history.key could not be read (another user or machine); changes are not saved this run");
                }
                try
                {
                    bytes = HistoryCrypto.Decrypt(key, bytes, HistoryCrypto.SettingsAad);
                }
                catch (CryptographicException)
                {
                    return Transient("settings.json does not match history.key (replaced key file or moved store); changes are not saved this run");
                }
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options) ?? Corrupt();
            Normalize(settings);
            StoreFile.RestrictFile(AppSettings.FilePath);
            if (isEncrypted) return settings;

            // legacy plaintext settings.json: load seamlessly and migrate in-place to encrypted storage
            if (!settings.PersistenceDisabled)
            {
                try
                {
                    var key = dek ?? (keyRead.Kind == HistoryCrypto.KeyKind.Machine
                        ? keyRead.Dek
                        : keyRead.Kind == HistoryCrypto.KeyKind.Missing
                            ? HistoryCrypto.LoadOrCreateKey(AppSettings.Dir)
                            : null);
                    if (key is not null)
                        WriteEncrypted(AppSettings.FilePath, key, settings);
                }
                catch (Exception)
                {
                    // read-only or locked file during silent migration: keep loaded settings for this run
                }
            }
            return settings;
        }
        catch (JsonException)
        {
            return Corrupt();
        }
        catch (Exception)
        {
            // locked or denied right now: the file is the user's, so it stays untouched and
            // writing is disabled for this run instead of overwriting it with defaults
            return Transient();
        }
    }

    /// <summary>Issue #0015: a valid file can still carry null graphs; normalize so consumers cannot NRE.</summary>
    internal static void Normalize(AppSettings settings)
    {
        settings.Providers ??= [];
        settings.Providers.RemoveAll(p => p is null);
        foreach (var provider in settings.Providers)
        {
            provider.Name ??= "";
            provider.BaseUrl ??= "";
            provider.Model ??= "";
            provider.ExtraModels ??= [];
            provider.ExtraModels = provider.ExtraModels.Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        settings.Options ??= new TranslationOptions();
        settings.Options.Context ??= "";
        settings.Options.Preset ??= "";
        // nameless presets cannot be shown in the picker and are dropped here
        settings.Options.Presets.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.Name));
        foreach (var preset in settings.Options.Presets)
        {
            if (string.IsNullOrEmpty(preset.Id)) preset.Id = Guid.NewGuid().ToString("n");
            preset.Context ??= "";
        }
        // a preset deleted since the last save leaves a dangling id here: clear it
        settings.Options.Preset = settings.Options.ActivePreset?.Id ?? "";
        // glossary entries without a source term (or TranslateAs without a target) are dropped here
        settings.Options.Glossary.RemoveAll(g =>
            g is null || string.IsNullOrWhiteSpace(g.Source) ||
            (g.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(g.Target)));
        foreach (var entry in settings.Options.Glossary)
        {
            if (string.IsNullOrEmpty(entry.Id)) entry.Id = Guid.NewGuid().ToString("n");
            if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
            entry.Source = entry.Source.Trim();
            entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate ? "" : entry.Target.Trim();
            entry.From = NormalizeGlossaryLang(entry.From);
            entry.To = NormalizeGlossaryLang(entry.To);
        }
        // null strings in hand-edited json must not NRE consumers
        settings.BasicModel ??= "";
        settings.StandardModel ??= "";
        settings.BestModel ??= "";
        settings.BasicProvider ??= "";
        settings.StandardProvider ??= "";
        settings.BestProvider ??= "";
        settings.SpeechProvider ??= "";
        settings.SoundProvider ??= "";
        settings.SpeechModel ??= "";
        settings.SpeechUrl ??= "";
        settings.SoundModel ??= "";
        settings.SoundVoice ??= "";
        settings.SoundUrl ??= "";
        settings.ReasoningEffort ??= "";
        settings.BasicEffort ??= "";
        settings.StandardEffort ??= "";
        settings.BestEffort ??= "";
        settings.IgnoredUpdateTag ??= "";
        if (string.IsNullOrWhiteSpace(settings.SourceLang) ||
            string.Equals(settings.SourceLang, "url", StringComparison.OrdinalIgnoreCase))
            settings.SourceLang = "auto";
        if (string.IsNullOrWhiteSpace(settings.TargetLang)) settings.TargetLang = "en";
        settings.FavoriteLanguages = NormalizeFavoriteLanguages(settings.FavoriteLanguages);
        settings.FavoriteModels = NormalizeFavoriteModels(settings.FavoriteModels);
        // hand-edited json must not carry an undefined tier/theme or absurd geometry/prices into the run
        if (!Enum.IsDefined(settings.Tier)) settings.Tier = QualityTier.Standard;
        if (!Enum.IsDefined(settings.Theme)) settings.Theme = ThemeMode.System;
        settings.GlobalHotkey ??= AppSettings.DefaultGlobalHotkey;
        settings.QuickTranslateTargetLang = NormalizeQuickLang(settings.QuickTranslateTargetLang);
        settings.QuickTranslateFallbackLang = NormalizeQuickLang(settings.QuickTranslateFallbackLang);
        settings.QuickTranslatePresetId ??= "";
        if (settings.QuickTranslatePresetId.Length > 0 &&
            settings.QuickTranslatePresetId is not (QuickTranslatePresets.ConciseId or QuickTranslatePresets.FormalId or QuickTranslatePresets.CasualId) &&
            !settings.Options.Presets.Any(p => string.Equals(p.Id, settings.QuickTranslatePresetId, StringComparison.Ordinal)))
        {
            settings.QuickTranslatePresetId = "";
        }
        if (!Enum.IsDefined(settings.QuickTranslateAction)) settings.QuickTranslateAction = QuickTranslateAction.ShowPopup;
        if (!Enum.IsDefined(settings.QuickTranslateTier)) settings.QuickTranslateTier = QualityTier.Standard;
        settings.InputPricePerMTok = SanitizePrice(settings.InputPricePerMTok);
        settings.OutputPricePerMTok = SanitizePrice(settings.OutputPricePerMTok);
        SanitizeProviderPrices(settings);
        MigrateLegacyPrices(settings);
        settings.SpeechPricePerMinute = SanitizePrice(settings.SpeechPricePerMinute);
        settings.SoundPricePerMChars = SanitizePrice(settings.SoundPricePerMChars);
        settings.SoundCacheEntries = Math.Max(0, settings.SoundCacheEntries);
        settings.TransliterationMaxChars = Math.Max(0, settings.TransliterationMaxChars);
        settings.Temperature = AppSettings.ClampTemperature(settings.Temperature);
        settings.MaxTokens = Math.Max(0, settings.MaxTokens);
        settings.ChunkThreshold = settings.ChunkThreshold <= 0 ? 0 : Math.Clamp(settings.ChunkThreshold, 500, 1_000_000);
        settings.ProxyUrl = settings.ProxyUrl?.Trim() ?? "";
        settings.CustomHeaders ??= [];
        settings.CustomHeaders.RemoveAll(h => h is null || string.IsNullOrWhiteSpace(h.Name));
        foreach (var header in settings.CustomHeaders)
        {
            header.Name = header.Name.Trim();
            header.Value = header.Value ?? "";
        }
        if (!double.IsFinite(settings.SidebarWidth)) settings.SidebarWidth = AppSettings.DefaultSidebarWidth;
        settings.SidebarWidth = Math.Clamp(settings.SidebarWidth, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        if (!double.IsFinite(settings.WindowWidth) || settings.WindowWidth <= 0) settings.WindowWidth = AppSettings.DefaultWindowWidth;
        if (!double.IsFinite(settings.WindowHeight) || settings.WindowHeight <= 0) settings.WindowHeight = AppSettings.DefaultWindowHeight;
        settings.SettingsTab = Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
    }

    static List<string> NormalizeFavoriteLanguages(IEnumerable<string>? favorites) =>
        NormalizeFavorites(favorites, Languages.CanonicalIso);

    static List<string> NormalizeFavoriteModels(IEnumerable<string>? favorites) =>
        NormalizeFavorites(favorites, id => string.IsNullOrWhiteSpace(id) ? null : id.Trim());

    static List<string> NormalizeFavorites(IEnumerable<string>? favorites, Func<string?, string?> normalize)
    {
        var result = new List<string>();
        if (favorites is null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in favorites)
        {
            if (normalize(raw) is { } canonical && seen.Add(canonical))
                result.Add(canonical);
        }
        return result;
    }

    static string NormalizeGlossaryLang(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        return trimmed is "auto" or "*" ? "" : trimmed;
    }

    static string NormalizeQuickLang(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        if (trimmed.Length == 0 ||
            string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "url", StringComparison.OrdinalIgnoreCase))
            return "";
        return Languages.CanonicalIso(trimmed) ?? trimmed;
    }

    static double SanitizePrice(double value) =>
        double.IsFinite(value) && value > 0 ? Math.Min(value, 1_000_000_000d) : 0;

    /// <summary>A first start seeds four deletable presets so the picker is not empty; they are ordinary
    /// presets and land in settings.json on the first save like anything else. A file that exists — even
    /// without presets — is never seeded.</summary>
    static AppSettings FreshInstall()
    {
        var settings = new AppSettings();
        settings.Options.Presets.AddRange(
        [
            new TranslationPreset
            {
                Name = "In-game chat",
                Context = "Short player chat in an online game, where slang, abbreviations and missing punctuation are normal.",
                Formality = Formality.Informal,
                Complexity = Complexity.Simple,
            },
            new TranslationPreset
            {
                Name = "Legal contract",
                Context = "A legal contract, where defined terms and clause numbering must stay exactly as written.",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
            },
            new TranslationPreset
            {
                Name = "Academic abstract",
                Context = "An academic abstract, where the terminology must stay precise and the argument intact.",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
            },
            new TranslationPreset
            {
                Name = "Customer support reply",
                Context = "A customer support reply, which should be friendly, clear and answer the question directly.",
                Formality = Formality.Formal,
                Complexity = Complexity.Simple,
            },
        ]);
        return settings;
    }

    static AppSettings Corrupt()
    {
        var settings = new AppSettings();
        settings.RecoveryNotice = StoreFile.MoveAside(AppSettings.FilePath, ".bad") is { } name
            ? $"settings.json was not readable and was kept as {name}"
            : "settings.json was not readable and could not be kept";
        return settings;
    }

    static AppSettings Transient(string notice = "settings.json could not be read (locked or denied); changes are not saved this run") =>
        new()
        {
            PersistenceDisabled = true,
            RecoveryNotice = notice,
        };

    public void Save()
    {
        if (Settings.PersistenceDisabled) return; // a store this run could not read is never overwritten
        StoreFile.EnsurePrivateDir(dir);
        dek ??= HistoryCrypto.LoadOrCreateKey(dir);
        if (dek is null)
            throw new InvalidOperationException("profile key is locked or unreadable");
        // write beside the file and rename, so a crash mid-save cannot truncate settings.json
        WriteEncrypted(filePath, dek, Settings);
        catalogCache.SaveIfMissing();
        Saved?.Invoke();
    }

    internal static void WriteEncryptedSettings(string path, byte[] key, AppSettings settings) =>
        WriteEncrypted(path, key, settings);

    static void WriteEncrypted(string path, byte[] key, AppSettings settings)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(settings, AppJson.Options);
        var encrypted = HistoryCrypto.Encrypt(key, plain, HistoryCrypto.SettingsAad);
        StoreFile.WriteAtomicRestrictedBytes(path, encrypted);
    }

    /// <summary>Raised after a price write lands, so the cost label and the price flyout re-read it.</summary>
    public event Action? PricesChanged;

    /// <summary>Raised after Save() writes settings.json, so live listeners (such as global hotkeys) can re-read.</summary>
    public event Action? Saved;

    /// <summary>Raised after favorite languages change, so live pickers rebuild their lists.</summary>
    public event Action? FavoriteLanguagesChanged;

    /// <summary>Raised after favorite models change, so live pickers rebuild their lists.</summary>
    public event Action? FavoriteModelsChanged;

    /// <summary>
    /// Adds or removes <paramref name="iso"/> from <see cref="AppSettings.FavoriteLanguages"/>,
    /// saves, and notifies listeners. Returns whether the language is now a favorite, or null when invalid.
    /// </summary>
    public bool? ToggleFavoriteLanguage(string? iso, Action<string>? report, out bool saveFailed)
    {
        if (Languages.CanonicalIso(iso) is not { } canonical)
        {
            saveFailed = false;
            return null;
        }
        var added = ToggleFavoriteCore(
            canonical,
            s => s.FavoriteLanguages,
            (s, list) => s.FavoriteLanguages = NormalizeFavoriteLanguages(list),
            "Could not save favorite languages: ",
            report,
            out saveFailed);
        FavoriteLanguagesChanged?.Invoke();
        return added;
    }

    /// <summary>
    /// Adds or removes <paramref name="modelId"/> from <see cref="AppSettings.FavoriteModels"/>,
    /// saves, and notifies listeners. Returns whether the model is now a favorite, or null when blank.
    /// </summary>
    public bool? ToggleFavoriteModel(string? modelId, Action<string>? report, out bool saveFailed)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            saveFailed = false;
            return null;
        }
        var added = ToggleFavoriteCore(
            modelId.Trim(),
            s => s.FavoriteModels,
            (s, list) => s.FavoriteModels = NormalizeFavoriteModels(list),
            "Could not save favorite models: ",
            report,
            out saveFailed);
        FavoriteModelsChanged?.Invoke();
        return added;
    }

    bool ToggleFavoriteCore(
        string canonical,
        Func<AppSettings, List<string>> getList,
        Action<AppSettings, List<string>> setNormalized,
        string errorPrefix,
        Action<string>? report,
        out bool saveFailed)
    {
        var added = false;
        var failed = false;
        TryMutate(s =>
        {
            setNormalized(s, getList(s));
            var list = getList(s);
            var idx = list.FindIndex(l => string.Equals(l, canonical, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                list.RemoveAt(idx);
                added = false;
            }
            else
            {
                list.Add(canonical);
                added = true;
            }
        }, errorPrefix, msg =>
        {
            failed = true;
            report?.Invoke(msg);
        });
        saveFailed = failed;
        return added;
    }

    /// <summary>
    /// The only way a price changes outside the settings dialog: apply both, save (unless
    /// <paramref name="save"/> is false), and tell the bindings.
    /// A view model guarding a value it does not own is what shipped #0068/#0069.
    /// </summary>
    public void SetPrices(double input, double output, bool onlyIfUntouched = false, bool save = true) =>
        SetPrices(Settings.Route(Settings.Tier), input, output, onlyIfUntouched, save);

    /// <summary>Applies a price pair to a specific <paramref name="route"/> (its provider + model),
    /// or to the legacy global pair when no providers are configured yet.</summary>
    public void SetPrices(ProviderRoute route, double input, double output, bool onlyIfUntouched = false, bool save = true)
    {
        input = SanitizePrice(input);
        output = SanitizePrice(output);
        if (Settings.Providers.Count == 0)
        {
            // a pair the user typed wins over a published one
            if (onlyIfUntouched && (Settings.InputPricePerMTok > 0 || Settings.OutputPricePerMTok > 0)) return;
            if (Settings.InputPricePerMTok == input && Settings.OutputPricePerMTok == output) return;
            Settings.InputPricePerMTok = input;
            Settings.OutputPricePerMTok = output;
            if (save) Save();
            PricesChanged?.Invoke();
            return;
        }

        var connection = Settings.Connection(route.Provider);
        var hasExplicit = connection.TryGetPrice(route.Model, out var existing);
        var (curIn, curOut) = hasExplicit ? (existing.Input, existing.Output) : Settings.PricesFor(route);
        // a pair the user typed wins over a published one
        if (onlyIfUntouched && (hasExplicit || curIn > 0 || curOut > 0)) return;
        if (hasExplicit && curIn == input && curOut == output) return;
        connection.SetPrice(route.Model, input, output);
        Settings.InputPricePerMTok = 0;
        Settings.OutputPricePerMTok = 0;
        if (save) Save();
        PricesChanged?.Invoke();
    }

    /// <summary>Sets prices for the active tier's route without throwing if saving to disk fails.</summary>
    public bool TrySetPrices(double input, double output, bool onlyIfUntouched = false) =>
        TrySetPrices(Settings.Route(Settings.Tier), input, output, onlyIfUntouched);

    /// <summary>Sets prices for <paramref name="route"/> without throwing if saving to disk fails.</summary>
    public bool TrySetPrices(ProviderRoute route, double input, double output, bool onlyIfUntouched = false)
    {
        try
        {
            SetPrices(route, input, output, onlyIfUntouched);
            return true;
        }
        catch
        {
            return false;
        }
    }

    static void SanitizeProviderPrices(AppSettings settings)
    {
        foreach (var provider in settings.Providers)
        {
            var normalized = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
            if (provider.ModelPrices is not null)
            {
                foreach (var (rawKey, rawPrice) in provider.ModelPrices)
                {
                    if (rawPrice is null) continue;
                    var key = rawKey?.Trim() ?? "";
                    normalized[key] = new ModelPrice
                    {
                        Input = SanitizePrice(rawPrice.Input),
                        Output = SanitizePrice(rawPrice.Output),
                    };
                }
            }
            provider.ModelPrices = normalized;
        }
    }

    /// <summary>Moves legacy global InputPricePerMTok/OutputPricePerMTok onto a non-local provider's model
    /// so local servers (Ollama, LM Studio) never inherit cloud tariffs.</summary>
    static void MigrateLegacyPrices(AppSettings settings)
    {
        if (settings.Providers.Count == 0) return;
        if (settings.InputPricePerMTok <= 0 && settings.OutputPricePerMTok <= 0) return;
        if (!settings.HasPerModelPrices)
        {
            var activeRoute = settings.Route(settings.Tier);
            if (!string.IsNullOrWhiteSpace(activeRoute.BaseUrl) && !SecretGuard.IsLocalEndpoint(activeRoute.BaseUrl))
            {
                settings.Connection(activeRoute.Provider)
                    .SetPrice(activeRoute.Model, settings.InputPricePerMTok, settings.OutputPricePerMTok);
            }
            else if (settings.Providers.FirstOrDefault(p =>
                         !string.IsNullOrWhiteSpace(p.BaseUrl) && !SecretGuard.IsLocalEndpoint(p.BaseUrl)) is { } cloud)
            {
                cloud.SetPrice(cloud.Model, settings.InputPricePerMTok, settings.OutputPricePerMTok);
            }
        }
        settings.InputPricePerMTok = 0;
        settings.OutputPricePerMTok = 0;
    }

    /// <summary>Applies a live setting and saves it in the same step, so a toggle cannot forget the
    /// save. Window geometry and the settings dialog keep writing directly: they save once, on purpose.</summary>
    public void Mutate(Action<AppSettings> apply)
    {
        apply(Settings);
        Save();
    }

    /// <summary>The one swallow-and-report around a settings write: a failed save (locked file, full
    /// disk) is reported through the caller's status line, never thrown out of a setter or command.
    /// A store this run could not read (<see cref="AppSettings.PersistenceDisabled"/>) already says so
    /// in its recovery notice, so it is not reported twice.</summary>
    public void TryMutate(Action<AppSettings> apply, string couldNotSave, Action<string>? report)
    {
        try { Mutate(apply); }
        catch (Exception ex) { ReportSaveFailure(couldNotSave, ex, report); }
    }

    /// <summary>A bare save (no change to apply), reported the same way.</summary>
    public void TrySave(string couldNotSave, Action<string>? report)
    {
        try { Save(); }
        catch (Exception ex) { ReportSaveFailure(couldNotSave, ex, report); }
    }

    void ReportSaveFailure(string couldNotSave, Exception ex, Action<string>? report)
    {
        if (report is not null && !Settings.PersistenceDisabled) report(couldNotSave + ex.Message);
    }
}
