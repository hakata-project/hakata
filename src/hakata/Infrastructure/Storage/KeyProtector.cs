using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Hakata.Infrastructure;

/// <summary>
/// The API key as it sits in settings.json. On Windows it is encrypted with DPAPI for the current
/// user. On macOS it is sealed with AES-256-GCM under a single user-scoped 32-byte Keychain master
/// key when Keychain is accessible; when Keychain is unavailable or locked, plaintext keys are
/// preserved in owner-only (0600) storage rather than generating a conflicting fallback key file.
/// On Linux keys are stored in owner-only (0600) files. A plain value is still read everywhere,
/// so existing files and hand-typed keys keep working.
/// </summary>
public static class KeyProtector
{
    /// <summary>Marks an encrypted value; anything else is a plain key from a file written before this.</summary>
    internal const string Marker = "enc:v1:";

    const byte MacOsEnvelopeVersion = 0x4B; // 'K'
    const int NonceSize = 12;
    const int TagSize = 16;

    // entropy binds the Windows DPAPI ciphertext to this app
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("hakata.settings.v1");
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    static readonly AsyncLocal<IMacOsKeychainBackend?> TestBackendSlot = new();

    internal static bool HasTestBackend => TestBackendSlot.Value is not null;

    internal static IDisposable UseTestBackend(IMacOsKeychainBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var previous = TestBackendSlot.Value;
        TestBackendSlot.Value = backend;
        return new TestBackendScope(previous);
    }

    sealed class TestBackendScope(IMacOsKeychainBackend? previous) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                TestBackendSlot.Value = previous;
        }
    }

    /// <summary>Whether this platform can keep the key encrypted at rest at all.</summary>
    public static bool Available
    {
        get
        {
            if (TestBackendSlot.Value is { } testBackend)
                return testBackend.IsAvailable;
            if (OperatingSystem.IsWindows())
                return true;
            if (OperatingSystem.IsMacOS())
                return NativeMacOsKeychainBackend.Instance.IsAvailable;
            return false;
        }
    }

    public static string Protect(string key)
    {
        if (key.Length == 0) return key;

        if (TestBackendSlot.Value is { } testBackend)
            return ProtectWithMacOsKeychain(key, testBackend);

        if (OperatingSystem.IsWindows())
        {
            return Marker + Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
        }

        if (OperatingSystem.IsMacOS())
            return ProtectWithMacOsKeychain(key, NativeMacOsKeychainBackend.Instance);

        return key;
    }

    /// <summary>
    /// The key back, or empty when the ciphertext belongs to another user, machine, app, or is invalid.
    /// An empty key is visible as a 401 from the provider; sending the ciphertext as a bearer token would not be.
    /// </summary>
    public static string Unprotect(string stored)
    {
        if (!stored.StartsWith(Marker, StringComparison.Ordinal)) return stored;

        if (TestBackendSlot.Value is { } testBackend)
            return UnprotectWithMacOsKeychain(stored, testBackend);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(stored[Marker.Length..]), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex)
            {
                return Undecrypted(ex);
            }
        }

        if (OperatingSystem.IsMacOS())
            return UnprotectWithMacOsKeychain(stored, NativeMacOsKeychainBackend.Instance);

        return Undecrypted();
    }

    static string Undecrypted(Exception? ex = null)
    {
        Log.Warn("a stored key (of a provider or of the profile) could not be decrypted", ex);
        return "";
    }

    static string ProtectWithMacOsKeychain(string key, IMacOsKeychainBackend backend)
    {
        if (!ReferenceEquals(backend, NativeMacOsKeychainBackend.Instance) && !backend.IsAvailable)
            return key;

        var masterKey = backend.GetOrCreateMasterKey();
        if (masterKey is null || masterKey.Length != NativeMacOsKeychainBackend.MasterKeyBytes)
        {
            if (masterKey is not null)
                CryptographicOperations.ZeroMemory(masterKey);
            return key;
        }

        byte[]? plainBytes = null;
        try
        {
            plainBytes = Encoding.UTF8.GetBytes(key);
            var envelope = new byte[1 + NonceSize + TagSize + plainBytes.Length];
            envelope[0] = MacOsEnvelopeVersion;
            var nonce = envelope.AsSpan(1, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            var tag = envelope.AsSpan(1 + NonceSize, TagSize);
            var cipher = envelope.AsSpan(1 + NonceSize + TagSize);
            using var gcm = new AesGcm(masterKey, TagSize);
            gcm.Encrypt(nonce, plainBytes, cipher, tag);
            return Marker + Convert.ToBase64String(envelope);
        }
        catch (Exception)
        {
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            if (plainBytes is not null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    static string UnprotectWithMacOsKeychain(string stored, IMacOsKeychainBackend backend)
    {
        byte[] envelope;
        try
        {
            envelope = Convert.FromBase64String(stored[Marker.Length..]);
        }
        catch (Exception ex)
        {
            return Undecrypted(ex);
        }

        if (envelope.Length < 1 + NonceSize + TagSize || envelope[0] != MacOsEnvelopeVersion)
            return Undecrypted();

        var masterKey = backend.TryGetMasterKey();
        if (masterKey is null || masterKey.Length != NativeMacOsKeychainBackend.MasterKeyBytes)
        {
            if (masterKey is not null)
                CryptographicOperations.ZeroMemory(masterKey);
            return Undecrypted();
        }

        var cipherLen = envelope.Length - (1 + NonceSize + TagSize);
        var plainBytes = new byte[cipherLen];
        try
        {
            var nonce = envelope.AsSpan(1, NonceSize);
            var tag = envelope.AsSpan(1 + NonceSize, TagSize);
            var cipher = envelope.AsSpan(1 + NonceSize + TagSize);
            using var gcm = new AesGcm(masterKey, TagSize);
            gcm.Decrypt(nonce, cipher, tag, plainBytes);
            return StrictUtf8.GetString(plainBytes);
        }
        catch (Exception ex)
        {
            return Undecrypted(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }
}
