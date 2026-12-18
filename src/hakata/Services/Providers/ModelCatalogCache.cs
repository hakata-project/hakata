using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>Cached model catalog lists for a provider endpoint and key, with freshness timestamp.</summary>
internal sealed record CachedCatalogs(
    IReadOnlyList<ModelListing> Chat,
    IReadOnlyList<ModelListing> Speech,
    IReadOnlyList<ModelListing> Sound,
    DateTimeOffset FetchedAtUtc)
{
    internal bool IsFresh(DateTimeOffset now) => now - FetchedAtUtc < ModelCatalogCache.CatalogCacheTtl;
}

/// <summary>
/// Thread-safe in-memory and on-disk cache (<c>models-cache.json</c>) for fetched provider model catalogs.
/// </summary>
internal sealed class ModelCatalogCache
{
    internal static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromHours(24);
    const long MaxCatalogCacheBytes = 16L * 1024 * 1024;
    const int MaxCatalogCacheEntries = 32;

    readonly string dir;
    readonly string cachePath;
    readonly Func<bool> isPersistenceDisabled;
    readonly Func<byte[]?>? getProfileDek;
    readonly Lock cacheLock = new();
    readonly Lock diskWriteLock = new();
    readonly Dictionary<(string Url, string KeyHash), CachedCatalogs> catalogCache = new();
    bool cacheLoaded;

    sealed class DiskCatalogCache
    {
        public int Version { get; set; } = 1;
        public List<DiskCatalogEntry> Entries { get; set; } = [];
    }

    sealed class DiskCatalogEntry
    {
        public string Url { get; set; } = "";
        public string KeyHash { get; set; } = "";
        public DateTimeOffset FetchedAtUtc { get; set; }
        public List<ModelListing> Chat { get; set; } = [];
        public List<ModelListing> Speech { get; set; } = [];
        public List<ModelListing> Sound { get; set; } = [];
    }

    /// <summary>Creates a catalog cache backed by <c>models-cache.json</c> inside <paramref name="dir"/>.</summary>
    internal ModelCatalogCache(string dir, Func<bool> isPersistenceDisabled, Func<byte[]?>? getProfileDek = null)
    {
        this.dir = dir;
        this.isPersistenceDisabled = isPersistenceDisabled;
        this.getProfileDek = getProfileDek;
        cachePath = Path.Combine(dir, "models-cache.json");
    }

    /// <summary>Returns the cached catalog entry for <paramref name="url"/> and <paramref name="apiKey"/>, or null if absent.</summary>
    internal CachedCatalogs? Get(string url, string apiKey)
    {
        var catalogKey = ResolveCatalogKey(out _);
        try
        {
            var key = (NormalizeCacheUrl(url), HashKey(apiKey, catalogKey));
            lock (cacheLock)
            {
                LoadDiskCache(catalogKey);
                return catalogCache.TryGetValue(key, out var cached) ? cached : null;
            }
        }
        finally
        {
            if (catalogKey is not null) CryptographicOperations.ZeroMemory(catalogKey);
        }
    }

    /// <summary>Stores a catalog entry in memory and persists the bounded cache to disk.</summary>
    internal void Set(string url, string apiKey, CachedCatalogs catalogs)
    {
        var catalogKey = ResolveCatalogKey(out var isLockedPassword);
        try
        {
            var key = (NormalizeCacheUrl(url), HashKey(apiKey, catalogKey));
            lock (cacheLock)
            {
                LoadDiskCache(catalogKey);
                catalogCache[key] = catalogs;
            }
            if (!isLockedPassword) SaveDiskCache(catalogKey);
        }
        finally
        {
            if (catalogKey is not null) CryptographicOperations.ZeroMemory(catalogKey);
        }
    }

    /// <summary>Flushes cached entries to disk if entries exist in memory and the cache file is missing.</summary>
    internal void SaveIfMissing()
    {
        bool shouldSave;
        lock (cacheLock)
        {
            shouldSave = catalogCache.Count > 0 && !File.Exists(cachePath);
        }
        if (!shouldSave) return;
        var catalogKey = ResolveCatalogKey(out var isLockedPassword);
        try
        {
            if (!isLockedPassword) SaveDiskCache(catalogKey);
        }
        finally
        {
            if (catalogKey is not null) CryptographicOperations.ZeroMemory(catalogKey);
        }
    }

    byte[]? ResolveCatalogKey(out bool isLockedPassword)
    {
        isLockedPassword = false;
        var dek = getProfileDek?.Invoke();
        if (dek is not null)
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, dek, 32, info: HistoryCrypto.CatalogAad.ToArray());
        var keyRead = HistoryCrypto.ReadKey(dir);
        if (keyRead.Kind == HistoryCrypto.KeyKind.Password)
        {
            isLockedPassword = true;
            return null;
        }
        if (keyRead is { Kind: HistoryCrypto.KeyKind.Machine, Dek: { } diskDek })
        {
            try
            {
                return HKDF.DeriveKey(HashAlgorithmName.SHA256, diskDek, 32, info: HistoryCrypto.CatalogAad.ToArray());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(diskDek);
            }
        }
        return null;
    }

    void LoadDiskCache(byte[]? catalogKey)
    {
        if (cacheLoaded) return;
        cacheLoaded = true;
        if (!File.Exists(cachePath)) return;
        try
        {
            var bytes = StoreFile.ReadAllBytesCapped(cachePath, MaxCatalogCacheBytes);
            if (HistoryCrypto.IsEncrypted(bytes))
            {
                if (catalogKey is null) return;
                bytes = HistoryCrypto.Decrypt(catalogKey, bytes, HistoryCrypto.CatalogAad);
            }
            else if (HistoryCrypto.IsPasswordProtected(dir))
            {
                return;
            }
            var disk = JsonSerializer.Deserialize<DiskCatalogCache>(bytes, AppJson.Options);
            if (disk?.Entries is null) return;
            foreach (var entry in disk.Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Url)) continue;
                var key = (NormalizeCacheUrl(entry.Url), entry.KeyHash ?? "");
                catalogCache[key] = new CachedCatalogs(
                    entry.Chat ?? [],
                    entry.Speech ?? [],
                    entry.Sound ?? [],
                    entry.FetchedAtUtc);
            }
        }
        catch (Exception)
        {
            // A corrupt or unreadable cache is ignored and rebuilt on the next fetch.
        }
    }

    void SaveDiskCache(byte[]? catalogKey)
    {
        if (isPersistenceDisabled() || !Directory.Exists(dir)) return;
        try
        {
            lock (diskWriteLock)
            {
                List<DiskCatalogEntry> entries;
                lock (cacheLock)
                {
                    entries = catalogCache
                        .OrderByDescending(kv => kv.Value.FetchedAtUtc)
                        .Take(MaxCatalogCacheEntries)
                        .Select(kv => new DiskCatalogEntry
                        {
                            Url = kv.Key.Url,
                            KeyHash = kv.Key.KeyHash,
                            FetchedAtUtc = kv.Value.FetchedAtUtc,
                            Chat = kv.Value.Chat.ToList(),
                            Speech = kv.Value.Speech.ToList(),
                            Sound = kv.Value.Sound.ToList(),
                        })
                        .ToList();
                }
                var payload = new DiskCatalogCache
                {
                    Version = 1,
                    Entries = entries,
                };
                var json = JsonSerializer.SerializeToUtf8Bytes(payload, AppJson.Options);
                var toWrite = catalogKey is not null
                    ? HistoryCrypto.Encrypt(catalogKey, json, HistoryCrypto.CatalogAad)
                    : json;
                StoreFile.WriteAtomicRestrictedBytes(cachePath, toWrite);
            }
        }
        catch (Exception)
        {
            // Cache persistence is best-effort and must never interrupt settings usage.
        }
    }

    static string NormalizeCacheUrl(string url) => ProviderUrls.StripQuery(url.Trim()).TrimEnd('/');

    static string HashKey(string apiKey, byte[]? catalogKey)
    {
        var bytes = Encoding.UTF8.GetBytes(apiKey.Trim());
        var hash = catalogKey is not null
            ? HMACSHA256.HashData(catalogKey, bytes)
            : SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}
