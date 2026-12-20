using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>
/// Rendered speech clips, one file per history entry and variant. The same text through the same
/// provider, model and voice plays back without a request; a file is named after its entry, so the
/// retention policy can drop the audio of entries that age out of the keep list.
/// Clips are AES-256-GCM encrypted at rest with the cache's own key (cache.key in the folder,
/// DPAPI-wrapped on Windows, 0600 elsewhere) - a copied folder yields no plaintext audio - and the
/// file name is an HMAC of the content hash, so it does not even leak a verifiable hash of the text.
/// </summary>
public sealed class SoundCache
{
    readonly string folder;
    readonly Func<byte[]?>? getProfileDek;
    readonly Func<bool>? isLocked;
    readonly Lock cacheLock = new();

    public SoundCache(string folder) : this(folder, null, null) { }

    internal SoundCache(string folder, Func<byte[]?>? getProfileDek, Func<bool>? isLocked = null)
    {
        this.folder = folder;
        this.getProfileDek = getProfileDek;
        this.isLocked = isLocked;
    }

    public string Folder => folder;

    /// <summary>One key per distinct render: provider, endpoint, model, voice and text.</summary>
    public static string Key(string baseUrl, string url, string model, string voice, string text)
    {
        var input = string.Join('\n', baseUrl.Trim(), url.Trim(), model, voice, text);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(input), hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    byte[]? DeriveProfileSoundKey()
    {
        if (isLocked?.Invoke() == true) return null;
        var dek = getProfileDek?.Invoke();
        if (dek is null) return null;
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, dek, 32, info: HistoryCrypto.SoundAad.ToArray());
    }

    /// <summary>The clip for this entry and variant, or null when it was never rendered (or cannot be read).</summary>
    public (byte[] Audio, string MimeType)? Get(string entryId, string key)
    {
        lock (cacheLock)
        {
            try
            {
                if (isLocked?.Invoke() == true) return null;

                var derived = DeriveProfileSoundKey();
                if (derived is not null)
                {
                    try
                    {
                        if (TryReadClip(entryId, key, derived) is { } hit)
                            return hit;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(derived);
                    }
                }

                // Graceful fallback for standalone SoundCache or pre-upgrade clips under cache.key.
                var legacy = HistoryCrypto.LoadKey(folder, "cache.key");
                if (legacy is null) return null;
                try
                {
                    return TryReadClip(entryId, key, legacy);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(legacy);
                }
            }
            catch (Exception)
            {
                return null; // an unreadable or missing cache is a miss, never an error
            }
        }
    }

    (byte[] Audio, string MimeType)? TryReadClip(string entryId, string key, byte[] k)
    {
        var path = PathOf(entryId, key, k);
        if (!File.Exists(path)) return null;
        // a clip is capped at write time; a bigger file is refused before it is read and
        // simply counts as a cache miss, like any unreadable clip
        var bytes = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes);
        if (!HistoryCrypto.IsEncrypted(bytes)) return null;
        var plainBuf = ArrayPool<byte>.Shared.Rent(bytes.Length);
        var plainLen = 0;
        try
        {
            plainLen = HistoryCrypto.Decrypt(k, bytes, plainBuf, HistoryCrypto.SoundAad);
            var plain = plainBuf.AsSpan(0, plainLen);
            var split = plain.IndexOf((byte)'\n');
            if (split <= 0) return null;
            return (plain[(split + 1)..].ToArray(), Encoding.UTF8.GetString(plain[..split]));
        }
        finally
        {
            if (plainLen > 0) CryptographicOperations.ZeroMemory(plainBuf.AsSpan(0, plainLen));
            ArrayPool<byte>.Shared.Return(plainBuf);
        }
    }

    public void Put(string entryId, string key, byte[] audio, string mimeType)
    {
        lock (cacheLock)
        {
            try
            {
                if (isLocked?.Invoke() == true) return;
                StoreFile.EnsurePrivateDir(folder); // clips are private; an env-mode dir may exist wider (S1.8)
                var k = DeriveProfileSoundKey() ?? (getProfileDek is null ? HistoryCrypto.LoadOrCreateKey(folder, "cache.key") : null);
                if (k is null) return; // a locked key cannot encrypt: the write is a miss, not an error
                try
                {
                    var mimeByteCount = Encoding.UTF8.GetByteCount(mimeType);
                    var totalLen = mimeByteCount + 1 + audio.Length;
                    var plainBuf = ArrayPool<byte>.Shared.Rent(totalLen);
                    try
                    {
                        var plain = plainBuf.AsSpan(0, totalLen);
                        Encoding.UTF8.GetBytes(mimeType, plain);
                        plain[mimeByteCount] = (byte)'\n';
                        audio.CopyTo(plain[(mimeByteCount + 1)..]);
                        var path = PathOf(entryId, key, k);
                        // a clip of the user's text is private, like the history: the mode is set on the file
                        // handle before the first byte lands, so the clip is never briefly world-readable
                        StoreFile.WriteRestrictedBytes(path, HistoryCrypto.Encrypt(k, plain, HistoryCrypto.SoundAad));
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plainBuf.AsSpan(0, totalLen));
                        ArrayPool<byte>.Shared.Return(plainBuf);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(k);
                }
            }
            catch (Exception)
            {
                // a cache that cannot write costs a request, not the feature
            }
        }
    }

    /// <summary>The files this cache wrote, as (path, entryId): only names shaped <entryId>-<32 hex>.audio.
    /// Empty when the folder does not exist.</summary>
    static IEnumerable<(string Path, string EntryId)> OwnClips(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.audio"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var cut = name.IndexOf('-');
            // only a file this cache wrote is its to delete: <entryId>-<32 hex>.audio (prune's rule, too)
            if (cut <= 0 || !IsCacheKey(name[(cut + 1)..])) continue;
            yield return (path, name[..cut]);
        }
    }

    /// <summary>Deletes every clip whose entry is not in the keep list; that is the whole retention policy.</summary>
    public void Prune(IReadOnlyCollection<string> keepEntryIds)
    {
        lock (cacheLock)
        {
            try
            {
                var keep = new HashSet<string>(keepEntryIds, StringComparer.Ordinal);
                foreach (var (path, entryId) in OwnClips(folder))
                {
                    if (keep.Contains(entryId)) continue;
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // a cache that cannot prune just grows; the next press tries again
            }
        }
    }

    // GetFileName keeps an entry id with separators from walking out of the folder; the name is a keyed
    // MAC of the content hash, so the folder does not reveal a verifiable hash of the text
    string PathOf(string entryId, string key, byte[] cacheKey)
    {
        var mac = Convert.ToHexString(HMACSHA256.HashData(cacheKey, Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
        return Path.Combine(folder, Path.GetFileName(entryId) + "-" + mac + ".audio");
    }

    static bool IsCacheKey(string value) =>
        value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
