using System;
using System.Security.Cryptography;

namespace Hakata.Infrastructure;

/// <summary>
/// Abstraction for macOS Keychain master-key storage so <see cref="KeyProtector"/> and tests can
/// swap in an isolated in-memory backend without touching the user's Login Keychain.
/// </summary>
internal interface IMacOsKeychainBackend
{
    bool IsAvailable { get; }
    int ProbeStatus();
    byte[]? TryGetMasterKey();
    byte[]? GetOrCreateMasterKey();
}

/// <summary>
/// Native Apple Security.framework Keychain backend storing a single user-scoped 32-byte
/// AES-256-GCM wrapping key under <c>dev.hakata.app</c> / <c>secret-master-v1</c>.
/// </summary>
internal sealed class NativeMacOsKeychainBackend : IMacOsKeychainBackend
{
    public const string ServiceName = "dev.hakata.app";
    public const string AccountName = "secret-master-v1";
    public const int MasterKeyBytes = 32;

    const int ErrSecSuccess = 0;
    const int ErrSecDecode = -26275;
    const int ErrSecDuplicateItem = -25299;
    const int ErrSecItemNotFound = -25300;
    const int ErrSecNotAvailable = -25291;

    public static readonly NativeMacOsKeychainBackend Instance = new();

    NativeMacOsKeychainBackend() { }

    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsMacOS())
                return false;

            var status = ProbeStatus();
            return status is ErrSecSuccess or ErrSecItemNotFound;
        }
    }

    public int ProbeStatus()
    {
        if (!OperatingSystem.IsMacOS())
            return ErrSecNotAvailable;

        var bytes = TryGetMasterKeyInternal(out var status);
        if (bytes is not null)
            CryptographicOperations.ZeroMemory(bytes);
        return status;
    }

    public byte[]? TryGetMasterKey()
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        return TryGetMasterKeyInternal(out _);
    }

    public byte[]? GetOrCreateMasterKey()
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        var existing = TryGetMasterKeyInternal(out var status);
        if (existing is not null)
            return existing;

        if (status != ErrSecItemNotFound)
            return null;

        var created = RandomNumberGenerator.GetBytes(MasterKeyBytes);
        var addStatus = TryAddMasterKey(created);
        if (addStatus == ErrSecSuccess)
            return created;

        CryptographicOperations.ZeroMemory(created);
        if (addStatus == ErrSecDuplicateItem)
            return TryGetMasterKeyInternal(out _);

        return null;
    }

    static byte[]? TryGetMasterKeyInternal(out int status)
    {
        status = ErrSecNotAvailable;
        var sec = MacOsInterop.SecurityHandle;
        if (sec == IntPtr.Zero)
            return null;

        var kSecClass = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecClass");
        var kSecClassGenericPassword = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecClassGenericPassword");
        var kSecAttrService = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrService");
        var kSecAttrAccount = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrAccount");
        var kSecReturnData = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecReturnData");
        var kSecMatchLimit = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecMatchLimit");
        var kSecMatchLimitOne = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecMatchLimitOne");
        var kSecUseAuthenticationUI = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecUseAuthenticationUI");
        var kSecUseAuthenticationUIFail = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecUseAuthenticationUIFail");
        var boolTrue = MacOsInterop.KCFBooleanTrue;

        if (kSecClass == IntPtr.Zero || kSecClassGenericPassword == IntPtr.Zero ||
            kSecAttrService == IntPtr.Zero || kSecAttrAccount == IntPtr.Zero ||
            kSecReturnData == IntPtr.Zero || kSecMatchLimit == IntPtr.Zero ||
            kSecMatchLimitOne == IntPtr.Zero || kSecUseAuthenticationUI == IntPtr.Zero ||
            kSecUseAuthenticationUIFail == IntPtr.Zero || boolTrue == IntPtr.Zero)
        {
            return null;
        }

        var cfService = MacOsInterop.CreateCFString(ServiceName);
        var cfAccount = MacOsInterop.CreateCFString(AccountName);
        var query = IntPtr.Zero;
        var result = IntPtr.Zero;

        try
        {
            if (cfService == IntPtr.Zero || cfAccount == IntPtr.Zero)
                return null;

            query = MacOsInterop.CreateCFDictionary(
                [kSecClass, kSecAttrService, kSecAttrAccount, kSecReturnData, kSecMatchLimit, kSecUseAuthenticationUI],
                [kSecClassGenericPassword, cfService, cfAccount, boolTrue, kSecMatchLimitOne, kSecUseAuthenticationUIFail]);
            if (query == IntPtr.Zero)
                return null;

            status = MacOsInterop.SecItemCopyMatching(query, out result);
            if (status != ErrSecSuccess)
                return null;

            if (result == IntPtr.Zero)
            {
                status = ErrSecDecode;
                return null;
            }

            var bytes = MacOsInterop.CFDataToArray(result);
            if (bytes is null || bytes.Length != MasterKeyBytes)
            {
                if (bytes is not null)
                    CryptographicOperations.ZeroMemory(bytes);
                status = ErrSecDecode;
                return null;
            }

            return bytes;
        }
        finally
        {
            if (result != IntPtr.Zero) MacOsInterop.CFRelease(result);
            if (query != IntPtr.Zero) MacOsInterop.CFRelease(query);
            if (cfAccount != IntPtr.Zero) MacOsInterop.CFRelease(cfAccount);
            if (cfService != IntPtr.Zero) MacOsInterop.CFRelease(cfService);
        }
    }

    static int TryAddMasterKey(byte[] keyBytes)
    {
        var sec = MacOsInterop.SecurityHandle;
        if (sec == IntPtr.Zero)
            return ErrSecNotAvailable;

        var kSecClass = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecClass");
        var kSecClassGenericPassword = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecClassGenericPassword");
        var kSecAttrService = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrService");
        var kSecAttrAccount = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrAccount");
        var kSecAttrAccessible = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrAccessible");
        var kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly");
        var kSecValueData = MacOsInterop.ReadExportedCFTypeRef(sec, "kSecValueData");

        if (kSecClass == IntPtr.Zero || kSecClassGenericPassword == IntPtr.Zero ||
            kSecAttrService == IntPtr.Zero || kSecAttrAccount == IntPtr.Zero ||
            kSecAttrAccessible == IntPtr.Zero || kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly == IntPtr.Zero ||
            kSecValueData == IntPtr.Zero)
        {
            return ErrSecNotAvailable;
        }

        var cfService = MacOsInterop.CreateCFString(ServiceName);
        var cfAccount = MacOsInterop.CreateCFString(AccountName);
        var cfData = MacOsInterop.CreateCFData(keyBytes);
        var attributes = IntPtr.Zero;
        var result = IntPtr.Zero;

        try
        {
            if (cfService == IntPtr.Zero || cfAccount == IntPtr.Zero || cfData == IntPtr.Zero)
                return ErrSecNotAvailable;

            attributes = MacOsInterop.CreateCFDictionary(
                [kSecClass, kSecAttrService, kSecAttrAccount, kSecAttrAccessible, kSecValueData],
                [kSecClassGenericPassword, cfService, cfAccount, kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly, cfData]);
            if (attributes == IntPtr.Zero)
                return ErrSecNotAvailable;

            return MacOsInterop.SecItemAdd(attributes, out result);
        }
        finally
        {
            if (result != IntPtr.Zero) MacOsInterop.CFRelease(result);
            if (attributes != IntPtr.Zero) MacOsInterop.CFRelease(attributes);
            if (cfData != IntPtr.Zero) MacOsInterop.CFRelease(cfData);
            if (cfAccount != IntPtr.Zero) MacOsInterop.CFRelease(cfAccount);
            if (cfService != IntPtr.Zero) MacOsInterop.CFRelease(cfService);
        }
    }
}
