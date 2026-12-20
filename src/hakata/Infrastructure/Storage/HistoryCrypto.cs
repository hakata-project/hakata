using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>
/// AES-256-GCM for the history snapshot on disk. The database itself lives in memory; every Save
/// serializes it to a temp file, encrypts that, verifies the ciphertext by decrypting it again, and
/// only then atomically replaces history.db - a crash mid-save leaves the previous file intact.
/// The 32-byte key is random per install: DPAPI-wrapped on Windows (same scheme as the API keys in
/// settings.json), a raw 0600 file off Windows. No SQLCipher/SEE: AES-GCM is in the BCL, so there is
/// no native encryption dependency to license.
/// </summary>
internal static class HistoryCrypto
{
    // file layout: magic + 12-byte GCM nonce + 16-byte GCM tag + ciphertext
    static readonly byte[] MagicV1 = "OTENC1"u8.ToArray();
    static readonly byte[] MagicV2 = "OTENC2"u8.ToArray();
    const int NonceSize = 12;
    const int TagSize = 16;

    internal static ReadOnlySpan<byte> SettingsAad => "hakata:settings:v1"u8;
    internal static ReadOnlySpan<byte> HistoryAad => "hakata:history:v1"u8;
    internal static ReadOnlySpan<byte> SoundAad => "hakata:sound:v1"u8;
    internal static ReadOnlySpan<byte> CatalogAad => "hakata:catalog:v1"u8;

    public static bool IsEncrypted(byte[] file) =>
        file.AsSpan().StartsWith(MagicV2) || file.AsSpan().StartsWith(MagicV1);

    /// <summary>
    /// True when the file at <paramref name="path"/> starts with the magic. Reads only the first
    /// magic bytes, never the whole file, so the posture for an oversized store can
    /// be decided without sizing any buffer from it.
    /// </summary>
    public static bool IsEncryptedAt(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
        var head = new byte[MagicV2.Length];
        return fs.ReadAtLeast(head, MagicV2.Length, throwOnEndOfStream: false) == MagicV2.Length
            && (head.AsSpan().SequenceEqual(MagicV2) || head.AsSpan().SequenceEqual(MagicV1));
    }

    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext) =>
        EncryptCore(key, plaintext, MagicV1, ReadOnlySpan<byte>.Empty);

    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad) =>
        EncryptCore(key, plaintext, MagicV2, aad);

    static byte[] EncryptCore(byte[] key, ReadOnlySpan<byte> plaintext, byte[] magic, ReadOnlySpan<byte> aad)
    {
        var headerLen = magic.Length + NonceSize + TagSize;
        var file = new byte[headerLen + plaintext.Length];
        magic.CopyTo(file, 0);
        var nonce = file.AsSpan(magic.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        var tag = file.AsSpan(magic.Length + NonceSize, TagSize);
        var cipher = file.AsSpan(headerLen, plaintext.Length);
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plaintext, cipher, tag, aad);
        return file;
    }

    /// <summary>Throws <see cref="CryptographicException"/> on a tampered or wrongly-keyed file.</summary>
    public static byte[] Decrypt(byte[] key, byte[] file, ReadOnlySpan<byte> aad = default)
    {
        var headerLen = MagicV2.Length + NonceSize + TagSize;
        if (file.Length < headerLen)
            throw new CryptographicException("not an encrypted history");
        if (file.Length > StoreFile.MaxStoreBytes)
            throw new CryptographicException("encrypted store is over the size cap");
        var plain = new byte[file.Length - headerLen];
        Decrypt(key, file, plain, aad);
        return plain;
    }

    /// <summary>Decrypts <paramref name="file"/> into <paramref name="destination"/> and returns the plaintext byte count.</summary>
    public static int Decrypt(byte[] key, ReadOnlySpan<byte> file, Span<byte> destination, ReadOnlySpan<byte> aad = default)
    {
        // a file cut below magic + nonce + tag is a truncated store: report it as a failed
        // decryption, not as a bad argument, so Load treats it like any tampered store
        var isV2 = file.StartsWith(MagicV2);
        var isV1 = !isV2 && file.StartsWith(MagicV1);
        if ((!isV2 && !isV1) || file.Length < MagicV2.Length + NonceSize + TagSize)
            throw new CryptographicException("not an encrypted history");
        // an oversized file is not a store this app wrote (the history is capped at 200 entries):
        // refuse it before the plaintext buffer below is sized from it, so unauthenticated bytes
        // never drive an allocation even when Decrypt is called directly
        if (file.Length > StoreFile.MaxStoreBytes)
            throw new CryptographicException("encrypted store is over the size cap");
        var magicLen = MagicV2.Length;
        var nonce = file.Slice(magicLen, NonceSize);
        var tag = file.Slice(magicLen + NonceSize, TagSize);
        var cipher = file.Slice(magicLen + NonceSize + TagSize);
        var plain = destination[..cipher.Length];
        using var gcm = new AesGcm(key, TagSize);
        if (isV2) gcm.Decrypt(nonce, cipher, tag, plain, aad);
        else gcm.Decrypt(nonce, cipher, tag, plain);
        return cipher.Length;
    }

    public static string KeyPath(string dir, string fileName = "history.key") => Path.Combine(dir, fileName);

    public enum KeyKind { Missing, Machine, Password, Unreadable }

    /// <summary>How the key file reads: the data key itself when machine-unwrappable, Password when a
    /// password is needed, Unreadable when the file exists but cannot be unwrapped (another user or
    /// machine on Windows, or a corrupt file).</summary>
    public sealed record KeyRead(KeyKind Kind, byte[]? Dek);

    const string PasswordHeaderScheme = "pwd";
    const string PasswordHeaderVersionV1 = "v1";
    const string PasswordHeaderVersionV2 = "v2";
    const string PasswordHeaderPrefixV1 = PasswordHeaderScheme + ":" + PasswordHeaderVersionV1 + ":";
    const string PasswordHeaderPrefixV2 = PasswordHeaderScheme + ":" + PasswordHeaderVersionV2 + ":";

    public static bool IsPasswordHeader(string text) =>
        text.StartsWith(PasswordHeaderPrefixV2, StringComparison.Ordinal) ||
        text.StartsWith(PasswordHeaderPrefixV1, StringComparison.Ordinal);

    /// <summary>True when the key file in <paramref name="dir"/> is password-wrapped. The key file is a
    /// small header; a huge one is refused before it is read (treated as unreadable, i.e. not a password file).</summary>
    public static bool IsPasswordKeyFile(string dir, string fileName = "history.key") =>
        ReadKey(dir, fileName).Kind == KeyKind.Password;

    /// <summary>Exception-safe check for whether <paramref name="dir"/> has a password-wrapped key file.</summary>
    internal static bool IsPasswordProtected(string dir, string fileName = "history.key")
    {
        try { return IsPasswordKeyFile(dir, fileName); }
        catch { return false; }
    }

    internal static byte[]? TryUnwrapPasswordFile(string dir, string password, string fileName = "history.key")
    {
        try
        {
            var header = StoreFile.ReadAllTextCapped(KeyPath(dir, fileName), StoreFile.MaxStoreBytes);
            return UnwrapPassword(header, password, scope: dir);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static KeyRead ReadKey(string dir, string fileName = "history.key")
    {
        var path = KeyPath(dir, fileName);
        if (!File.Exists(path)) return new(KeyKind.Missing, null);
        byte[] raw;
        // the key file is a 32-byte DEK or a small wrap header; a huge one is not ours - refuse it
        // before allocating (StoreFile.MaxStoreBytes bounds the read)
        try { raw = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes); }
        catch (Exception) { return new(KeyKind.Unreadable, null); }
        if (raw.AsSpan().StartsWith("pwd:v2:"u8) || raw.AsSpan().StartsWith("pwd:v1:"u8))
            return new(KeyKind.Password, null);
        if (KeyProtector.HasTestBackend || OperatingSystem.IsMacOS())
        {
            if (raw.AsSpan().StartsWith("enc:v1:"u8))
                return UnwrapProtectedKey(raw);
            return raw.Length == 32 ? new(KeyKind.Machine, raw) : new(KeyKind.Unreadable, null);
        }
        if (OperatingSystem.IsWindows())
            return UnwrapProtectedKey(raw);
        return raw.Length == 32 ? new(KeyKind.Machine, raw) : new(KeyKind.Unreadable, null);
    }

    static KeyRead UnwrapProtectedKey(byte[] raw)
    {
        try
        {
            var encoded = Encoding.UTF8.GetString(raw);
            if (!encoded.StartsWith(KeyProtector.Marker, StringComparison.Ordinal))
                return new(KeyKind.Unreadable, null);
            // Unprotect returns "" when the protected blob belongs to another user or machine, or Keychain is locked
            var dek = KeyProtector.Unprotect(encoded);
            if (dek.Length == 0) return new(KeyKind.Unreadable, null);
            var dekBytes = Convert.FromBase64String(dek);
            if (dekBytes.Length != 32)
            {
                CryptographicOperations.ZeroMemory(dekBytes);
                return new(KeyKind.Unreadable, null);
            }
            return new(KeyKind.Machine, dekBytes);
        }
        catch (Exception)
        {
            // a blob whose unwrapped plaintext is not a valid 32-byte base64 key is unreadable, not an error
            return new(KeyKind.Unreadable, null);
        }
    }

    /// <summary>The machine-unwrappable data key, or null. Never creates the file.</summary>
    public static byte[]? LoadKey(string dir, string fileName = "history.key") =>
        ReadKey(dir, fileName) is { Kind: KeyKind.Machine, Dek: { } dek } ? dek : null;

    /// <summary>The key-file bytes for a machine-bound wrap: DPAPI/Keychain-wrapped when available, raw 0600 fallback otherwise.</summary>
    public static byte[] MachineKeyFileBytes(byte[] dek)
    {
        if (!KeyProtector.Available)
            return dek;

        var wrapped = KeyProtector.Protect(Convert.ToBase64String(dek));
        return wrapped.StartsWith(KeyProtector.Marker, StringComparison.Ordinal)
            ? Encoding.UTF8.GetBytes(wrapped)
            : dek;
    }

    /// <summary>Loads the key, creating a fresh random one (and its file) when none exists yet. A
    /// password-wrapped or unreadable key file is never clobbered: null is returned instead.</summary>
    public static byte[]? LoadOrCreateKey(string dir, string fileName = "history.key")
    {
        var existing = ReadKey(dir, fileName);
        if (existing is { Kind: KeyKind.Machine, Dek: { } dek }) return dek;
        if (existing.Kind != KeyKind.Missing) return null;
        var key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(dir);
        var path = KeyPath(dir, fileName);
        // check-then-create races across processes: write a unique temp and rename WITHOUT overwrite,
        // so two racing creators cannot both win - the loser's rename throws and it adopts the winner's
        // key by re-reading, instead of holding a DEK the store is not encrypted with
        var tmp = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            // 0600 on the handle before the first byte lands - a plain WriteAllBytes would expose the raw DEK in a 0644 window
            StoreFile.WriteRestrictedBytes(tmp, MachineKeyFileBytes(key));
            File.Move(tmp, path, overwrite: false);
            StoreFile.RestrictFile(path);
            return key;
        }
        catch (IOException)
        {
            CryptographicOperations.ZeroMemory(key);
            StoreFile.DeleteQuietly(tmp);
            return ReadKey(dir, fileName) is { Kind: KeyKind.Machine, Dek: { } winner } ? winner : null;
        }
    }

    // envelope wrap: the password never touches the database, it wraps the 32-byte data key, so setting
    // or changing a password rewrites only this small file, and a copied folder + the password unlocks
    // the store on any machine
    const int Pbkdf2Iterations = 600_000;
    // the unlock dialog stays open on a wrong password, so failed attempts are counted per profile
    // directory and, past this cap, refused outright until the process restarts - locking out one
    // profile must not lock out unrelated profiles.
    const int MaxUnlockAttempts = 10;
    static readonly ConcurrentDictionary<string, int> failedUnlockAttemptsByScope = new(StringComparer.OrdinalIgnoreCase);

    static string NormalizeScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return "";
        try { return Path.GetFullPath(scope).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return scope.Trim(); }
    }

    internal static bool IsUnlockLockedOut => IsUnlockLockedOutFor(null);

    internal static bool IsUnlockLockedOutFor(string? scope) =>
        failedUnlockAttemptsByScope.TryGetValue(NormalizeScope(scope), out var count) && count >= MaxUnlockAttempts;

    internal static int RemainingUnlockAttempts(string? scope)
    {
        var count = failedUnlockAttemptsByScope.TryGetValue(NormalizeScope(scope), out var existing) ? existing : 0;
        return Math.Max(0, MaxUnlockAttempts - count);
    }

    internal static void ResetUnlockAttempts() => failedUnlockAttemptsByScope.Clear();

    /// <summary>pwd:v2:salt:iterations:nonce:tag:wrapped - PBKDF2-SHA256 derives the KEK, AES-GCM wraps the DEK with header AAD.</summary>
    public static string WrapPassword(byte[] dek, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var pwBytes = Encoding.UTF8.GetBytes(password);
        byte[]? kek = null;
        try
        {
            kek = Rfc2898DeriveBytes.Pbkdf2(pwBytes, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            var wrapped = new byte[dek.Length];
            var saltB64 = Convert.ToBase64String(salt);
            var nonceB64 = Convert.ToBase64String(nonce);
            var headerPrefix = $"{PasswordHeaderScheme}:{PasswordHeaderVersionV2}:{saltB64}:{Pbkdf2Iterations}:{nonceB64}";
            var aad = Encoding.UTF8.GetBytes(headerPrefix);
            using (var gcm = new AesGcm(kek, TagSize))
                gcm.Encrypt(nonce, dek, wrapped, tag, aad);
            return string.Join(':', headerPrefix, Convert.ToBase64String(tag), Convert.ToBase64String(wrapped));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwBytes);
            if (kek is not null) CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>The data key, or null on a wrong password (the GCM tag fails), a malformed header,
    /// or once too many unlock attempts have failed in this process (lockout until restart).</summary>
    public static byte[]? UnwrapPassword(string header, string password, string? scope = null)
    {
        var key = NormalizeScope(scope);
        if (failedUnlockAttemptsByScope.TryGetValue(key, out var existing) && existing >= MaxUnlockAttempts)
            return null;
        byte[]? dek = null;
        byte[]? pwBytes = null;
        byte[]? kek = null;
        try
        {
            var parts = header.Split(':');
            // the KDF work factor is this build's constant, never the header's count: a crafted
            // key file must not be able to make one unlock grind for seconds of CPU, so a count
            // other than the one this build writes is rejected before any KDF work runs
            if (parts.Length == 7 && parts[0] == "pwd" && (parts[1] == "v2" || parts[1] == "v1")
                && parts[3] == Pbkdf2Iterations.ToString())
            {
                pwBytes = Encoding.UTF8.GetBytes(password);
                kek = Rfc2898DeriveBytes.Pbkdf2(pwBytes,
                    Convert.FromBase64String(parts[2]), Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
                var wrapped = Convert.FromBase64String(parts[6]);
                dek = new byte[wrapped.Length];
                using var gcm = new AesGcm(kek, TagSize);
                if (parts[1] == "v2")
                {
                    var aad = Encoding.UTF8.GetBytes($"{parts[0]}:{parts[1]}:{parts[2]}:{parts[3]}:{parts[4]}");
                    gcm.Decrypt(Convert.FromBase64String(parts[4]), wrapped, Convert.FromBase64String(parts[5]), dek, aad);
                }
                else
                {
                    gcm.Decrypt(Convert.FromBase64String(parts[4]), wrapped, Convert.FromBase64String(parts[5]), dek);
                }
            }
        }
        catch (Exception)
        {
            if (dek is not null) CryptographicOperations.ZeroMemory(dek);
            dek = null;
        }
        finally
        {
            if (pwBytes is not null) CryptographicOperations.ZeroMemory(pwBytes);
            if (kek is not null) CryptographicOperations.ZeroMemory(kek);
        }
        if (dek is null)
            failedUnlockAttemptsByScope.AddOrUpdate(key, 1, (_, prev) => prev + 1);
        else
            failedUnlockAttemptsByScope[key] = 0;
        return dek;
    }
}
