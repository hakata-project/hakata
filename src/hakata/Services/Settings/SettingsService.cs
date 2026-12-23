using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// The only writer of settings.json. Save points, and nothing else: main window close, settings
/// dialog save (theme included), the theme toggle, preset edits and an auto-filled price.
/// </summary>
public sealed class SettingsService : IDisposable
{
    public AppSettings Settings { get; }

    /// <summary>Runtime-only cache of the latest release found during this session; never persisted.</summary>
    internal UpdateResponse? DiscoveredUpdate { get; set; }

    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this instance
    // must keep writing the profile's settings.json it was built for, never the new profile's
    readonly string dir = AppSettings.Dir;
    readonly string filePath = AppSettings.FilePath;
    readonly ModelCatalogCache catalogCache;
    readonly object dekGate = new();
    byte[]? dek;
    bool disposed;

    public SettingsService(AppSettings settings) : this(settings, dek: null) { }

    internal SettingsService(AppSettings settings, byte[]? dek)
    {
        Settings = settings;
        this.dek = dek is null ? null : (byte[])dek.Clone();
        catalogCache = new ModelCatalogCache(dir, () => Settings.PersistenceDisabled, CloneDek, ownsDek: true);
    }

    byte[]? CloneDek()
    {
        lock (dekGate)
            return disposed || dek is null ? null : (byte[])dek.Clone();
    }

    internal CachedCatalogs? GetCachedCatalogs(string url, string apiKey) =>
        catalogCache.Get(url, apiKey);

    internal void SetCachedCatalogs(string url, string apiKey, CachedCatalogs catalogs) =>
        catalogCache.Set(url, apiKey, catalogs);

    internal void AdoptKey(byte[] key)
    {
        lock (dekGate)
        {
            if (disposed) return;
            var copy = (byte[])key.Clone();
            if (dek is not null)
                CryptographicOperations.ZeroMemory(dek);
            dek = copy;
        }
    }

    public void Dispose()
    {
        lock (dekGate)
        {
            if (disposed) return;
            disposed = true;
            if (dek is not null)
            {
                CryptographicOperations.ZeroMemory(dek);
                dek = null;
            }
        }
    }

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

    internal enum SettingsReadStatus
    {
        Ok,
        NotFound,
        PlaintextRefused,
        PasswordProtected,
        KeyUnreadable,
        KeyMismatch,
        Corrupt,
        IoError,
    }

    internal readonly record struct SettingsReadResult(
        SettingsReadStatus Status,
        AppSettings? Settings,
        bool IsEncrypted,
        HistoryCrypto.KeyRead? KeyRead,
        Exception? Error = null);

    /// <summary>
    /// Reads, decrypts (or refuses plaintext when a key exists), deserializes, and normalizes
    /// <c>settings.json</c> in <paramref name="dir"/>, enforcing symlink and size caps without
    /// modifying files on disk.
    /// </summary>
    internal static SettingsReadResult ReadFromDir(string dir, byte[]? dek = null)
    {
        var path = Path.Combine(dir, "settings.json");
        if (!File.Exists(path))
            return new(SettingsReadStatus.NotFound, null, false, default);
        try
        {
            // settings.json is KB-scale; a huge one (or symlink) is refused before it is read
            var bytes = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes);
            var isEncrypted = HistoryCrypto.IsEncrypted(bytes);
            var diskKeyRead = !isEncrypted || dek is null ? HistoryCrypto.ReadKey(dir) : null;
            var keyRead = dek is not null
                ? new HistoryCrypto.KeyRead(HistoryCrypto.KeyKind.Machine, dek)
                : diskKeyRead;

            if (!isEncrypted && diskKeyRead is not null && diskKeyRead.Kind != HistoryCrypto.KeyKind.Missing)
                return new(SettingsReadStatus.PlaintextRefused, null, false, keyRead);

            if (isEncrypted)
            {
                var key = dek ?? (keyRead?.Kind == HistoryCrypto.KeyKind.Machine ? keyRead.Dek : null);
                if (key is null)
                {
                    var status = keyRead?.Kind == HistoryCrypto.KeyKind.Password
                        ? SettingsReadStatus.PasswordProtected
                        : SettingsReadStatus.KeyUnreadable;
                    return new(status, null, true, keyRead);
                }
                try
                {
                    bytes = HistoryCrypto.Decrypt(key, bytes, HistoryCrypto.SettingsAad);
                }
                catch (CryptographicException ex)
                {
                    return new(SettingsReadStatus.KeyMismatch, null, true, keyRead, ex);
                }
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options);
            if (settings is null)
                return new(SettingsReadStatus.Corrupt, null, isEncrypted, keyRead);
            Normalize(settings);
            return new(SettingsReadStatus.Ok, settings, isEncrypted, keyRead);
        }
        catch (JsonException ex)
        {
            return new(SettingsReadStatus.Corrupt, null, false, default, ex);
        }
        catch (Exception ex)
        {
            return new(SettingsReadStatus.IoError, null, false, default, ex);
        }
    }

    public static AppSettings Load() => Load(dek: null);

    internal static AppSettings Load(byte[]? dek)
    {
        // a data root this user cannot write may be owned by another local user: never read a
        // planted settings.json from it (Program.Main refuses such a root at startup; this guards
        // every direct load) - defaults plus a notice, and nothing is ever written back
        if (StoreFile.DirNotWritableByCurrentUser(AppSettings.Dir))
        {
            Log.Warn("settings.json was not read: the data folder is not writable by this user");
            return Transient(Loc.T("Services_Settings_DirNotWritable", AppSettings.Dir));
        }

        var result = ReadFromDir(AppSettings.Dir, dek);
        if (result.Status is not (SettingsReadStatus.Ok or SettingsReadStatus.NotFound))
            Log.Warn($"settings.json was not read ({result.Status})", result.Error);
        switch (result.Status)
        {
            case SettingsReadStatus.NotFound:
                return SettingsNormalizer.FreshInstall();
            case SettingsReadStatus.PlaintextRefused:
                return Transient(Loc.T("Services_Settings_PlaintextRefused"));
            case SettingsReadStatus.PasswordProtected:
                return Transient(Loc.T("Services_Settings_PasswordProtected"));
            case SettingsReadStatus.KeyUnreadable:
                return Transient(Loc.T("Services_Settings_KeyUnreadable"));
            case SettingsReadStatus.KeyMismatch:
                return Transient(Loc.T("Services_Settings_KeyMismatch"));
            case SettingsReadStatus.Corrupt:
                return Corrupt();
            case SettingsReadStatus.IoError:
                // locked or denied right now: the file is the user's, so it stays untouched and
                // writing is disabled for this run instead of overwriting it with defaults
                return Transient();
        }

        var settings = result.Settings!;
        try
        {
            StoreFile.RestrictFile(AppSettings.FilePath);
        }
        catch (Exception)
        {
            return Transient();
        }
        if (result.IsEncrypted) return settings;

        // legacy plaintext settings.json: load seamlessly and migrate in-place to encrypted storage
        if (!settings.PersistenceDisabled)
        {
            try
            {
                var key = dek ?? (result.KeyRead?.Kind == HistoryCrypto.KeyKind.Machine
                    ? result.KeyRead.Dek
                    : result.KeyRead?.Kind == HistoryCrypto.KeyKind.Missing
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

    /// <summary>Issue #0015: a valid file can still carry null graphs; normalize so consumers cannot NRE.</summary>
    internal static void Normalize(AppSettings settings) => SettingsNormalizer.Normalize(settings);

    static AppSettings Corrupt()
    {
        var settings = SettingsNormalizer.WithoutOldNotes();
        settings.RecoveryNotice = StoreFile.MoveAside(AppSettings.FilePath, ".bad") is { } name
            ? Loc.T("Services_Settings_CorruptKept", name)
            : Loc.T("Services_Settings_CorruptLost");
        return settings;
    }

    static AppSettings Transient(string? notice = null) =>
        new()
        {
            PersistenceDisabled = true,
            RecoveryNotice = notice ?? Loc.T("Services_Settings_TransientNotice"),
        };

    public void Save()
    {
        if (Settings.PersistenceDisabled) return; // a store this run could not read is never overwritten
        StoreFile.EnsurePrivateDir(dir);
        byte[] keyCopy;
        lock (dekGate)
        {
            if (disposed) return;
            dek ??= HistoryCrypto.LoadOrCreateKey(dir);
            if (dek is null)
                throw new InvalidOperationException(Loc.T("Services_Settings_ProfileKeyLocked"));
            keyCopy = (byte[])dek.Clone();
        }
        try
        {
            // write beside the file and rename, so a crash mid-save cannot truncate settings.json
            WriteEncrypted(filePath, keyCopy, Settings);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }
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
            (s, list) => s.FavoriteLanguages = SettingsNormalizer.NormalizeFavoriteLanguages(list),
            Loc.T("Services_Settings_SaveFavoriteLanguagesFailed"),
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
            (s, list) => s.FavoriteModels = SettingsNormalizer.NormalizeFavoriteModels(list),
            Loc.T("Services_Settings_SaveFavoriteModelsFailed"),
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
        input = SettingsNormalizer.SanitizePrice(input);
        output = SettingsNormalizer.SanitizePrice(output);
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
        catch (Exception ex)
        {
            Log.Warn("saving the model price failed", ex);
            return false;
        }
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
        Log.Warn("saving the settings failed", ex);
        if (report is not null && !Settings.PersistenceDisabled) report(couldNotSave + ex.Message);
    }
}
