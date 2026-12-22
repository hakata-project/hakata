using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Xunit;

namespace Hakata;

public sealed class MacOsPermissionsAndKeychainTests : SelfTestBase
{
    sealed class FakeMacOsPermissionProbe : IMacOsPermissionProbe
    {
        public bool IsMacOs { get; set; } = true;
        public bool IsPackagedAppBundle { get; set; } = true;
        public bool HasMicrophoneUsageDescription { get; set; } = true;
        public bool AccessibilityTrusted { get; set; }
        public int MicrophoneAuthStatus { get; set; } // 0=NotDetermined, 1=Restricted, 2=Denied, 3=Authorized
        public int KeychainStatus { get; set; }
        public bool MicrophoneRequestResult { get; set; }
        public Func<bool>? OnRequestMicrophone { get; set; }
        public bool OpenPrivacyResult { get; set; } = true;

        public int RequestAccessibilityPromptCalls { get; private set; }
        public int RequestMicrophoneAccessCalls { get; private set; }
        public List<MacOsPermissionKind> OpenedPrivacyPanes { get; } = [];

        public bool IsAccessibilityTrusted() => AccessibilityTrusted;

        public void RequestAccessibilityPrompt() => RequestAccessibilityPromptCalls++;

        public int GetMicrophoneAuthorizationStatus() => MicrophoneAuthStatus;

        public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct = default)
        {
            RequestMicrophoneAccessCalls++;
            if (OnRequestMicrophone is not null)
                return Task.FromResult(OnRequestMicrophone());
            return Task.FromResult(MicrophoneRequestResult);
        }

        public int ProbeKeychainAccessStatus() => KeychainStatus;

        public bool OpenPrivacySettings(MacOsPermissionKind kind)
        {
            OpenedPrivacyPanes.Add(kind);
            return OpenPrivacyResult;
        }
    }

    sealed class MemoryKeychainBackend : IMacOsKeychainBackend
    {
        byte[]? masterKey;
        public bool IsAvailable { get; set; } = true;
        public int StatusCode { get; set; }
        public int GetOrCreateCalls { get; private set; }
        /// <summary>Reads that still succeed; after them the user "denies" every next one.</summary>
        public int ReadsLeft { get; set; } = int.MaxValue;

        public int ProbeStatus() => StatusCode;

        public byte[]? TryGetMasterKey() =>
            IsAvailable && masterKey is not null && ReadsLeft-- > 0 ? (byte[])masterKey.Clone() : null;

        public byte[]? GetOrCreateMasterKey()
        {
            GetOrCreateCalls++;
            if (!IsAvailable)
                return null;
            masterKey ??= RandomNumberGenerator.GetBytes(NativeMacOsKeychainBackend.MasterKeyBytes);
            return (byte[])masterKey.Clone();
        }
    }

    [Fact]
    public async Task MacOsPermissionService_Accessibility_CoversAllStatesAndPromptTransitions()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings { PersistenceDisabled = true };
            var settingsService = new SettingsService(settings);
            var probe = new FakeMacOsPermissionProbe();
            bool? lastAccTrusted = null;
            var service = new MacOsPermissionService(probe, settingsService, trusted => lastAccTrusted = trusted);

            // Initial untrusted, unprompted -> NotDetermined
            var initial = service.GetSnapshot();
            Assert.Equal(MacOsPermissionState.NotDetermined, initial.Accessibility.State);
            Assert.True(initial.Accessibility.CanRequestInline);
            Assert.True(initial.Accessibility.CanOpenSettings);
            Assert.False(lastAccTrusted);

            // Request while still untrusted transitions NotDetermined -> Denied via persisted prompt markers
            var accAfterPrompt = await service.RequestAsync(MacOsPermissionKind.Accessibility, ct);
            Assert.Equal(1, probe.RequestAccessibilityPromptCalls);
            Assert.True(settings.AccessibilityPrompted);
            Assert.Equal(MacOsPermissionState.Denied, accAfterPrompt.State);
            Assert.False(accAfterPrompt.CanRequestInline);
            Assert.True(accAfterPrompt.CanOpenSettings);

            // Trust granted -> Granted, and callback notifies Accessibility transition
            probe.AccessibilityTrusted = true;
            var granted = service.GetSnapshot();
            Assert.Equal(MacOsPermissionState.Granted, granted.Accessibility.State);
            Assert.True(lastAccTrusted);

            // Non-macOS host -> Unavailable with no inline/settings actions
            probe.IsMacOs = false;
            var nonMac = service.GetSnapshot();
            Assert.Equal(MacOsPermissionState.Unavailable, nonMac.Accessibility.State);
            Assert.Equal("not-macos", nonMac.Accessibility.DetailCode);
            Assert.False(nonMac.Accessibility.CanRequestInline);
            Assert.False(nonMac.Accessibility.CanOpenSettings);
            Assert.False(service.OpenSystemSettings(MacOsPermissionKind.Accessibility));
        });
    }

    [Fact]
    public async Task MacOsPermissionService_Microphone_CoversAllFiveStatesAndMissingUsageDescriptionGuard()
    {
        var ct = TestContext.Current.CancellationToken;
        var settingsService = new SettingsService(new AppSettings { PersistenceDisabled = true });
        var probe = new FakeMacOsPermissionProbe
        {
            HasMicrophoneUsageDescription = false,
            MicrophoneAuthStatus = 0, // NotDetermined
        };
        var service = new MacOsPermissionService(probe, settingsService, _ => { });

        // Missing NSMicrophoneUsageDescription -> Unavailable without ever calling TCC requestAccessForMediaType
        var missingUsage = service.Check(MacOsPermissionKind.Microphone);
        Assert.Equal(MacOsPermissionState.Unavailable, missingUsage.State);
        Assert.Equal("missing-mic-usage-description", missingUsage.DetailCode);
        Assert.False(missingUsage.CanRequestInline);
        Assert.False(missingUsage.CanOpenSettings);

        var reqMissing = await service.RequestAsync(MacOsPermissionKind.Microphone, ct);
        Assert.Equal(MacOsPermissionState.Unavailable, reqMissing.State);
        Assert.Equal(0, probe.RequestMicrophoneAccessCalls);

        // Present NSMicrophoneUsageDescription + NotDetermined -> requests and transitions to Granted
        probe.HasMicrophoneUsageDescription = true;
        var notDet = service.Check(MacOsPermissionKind.Microphone);
        Assert.Equal(MacOsPermissionState.NotDetermined, notDet.State);
        Assert.True(notDet.CanRequestInline);
        Assert.True(notDet.CanOpenSettings);

        probe.OnRequestMicrophone = () =>
        {
            probe.MicrophoneAuthStatus = 3; // Authorized
            return true;
        };
        var afterGrant = await service.RequestAsync(MacOsPermissionKind.Microphone, ct);
        Assert.Equal(1, probe.RequestMicrophoneAccessCalls);
        Assert.Equal(MacOsPermissionState.Granted, afterGrant.State);

        // Restricted & Denied
        probe.MicrophoneAuthStatus = 1;
        var restricted = service.Check(MacOsPermissionKind.Microphone);
        Assert.Equal(MacOsPermissionState.Restricted, restricted.State);
        Assert.False(restricted.CanRequestInline);
        Assert.True(restricted.CanOpenSettings);

        probe.MicrophoneAuthStatus = 2;
        var denied = service.Check(MacOsPermissionKind.Microphone);
        Assert.Equal(MacOsPermissionState.Denied, denied.State);
        Assert.False(denied.CanRequestInline);
        Assert.True(denied.CanOpenSettings);

        // Unknown raw AVAuthorizationStatus -> Unavailable
        probe.MicrophoneAuthStatus = 99;
        var unknown = service.Check(MacOsPermissionKind.Microphone);
        Assert.Equal(MacOsPermissionState.Unavailable, unknown.State);
    }

    [Theory]
    [InlineData(0, MacOsPermissionState.Granted, null)]
    [InlineData(-25300, MacOsPermissionState.Granted, null)]
    [InlineData(-25308, MacOsPermissionState.Denied, "keychain-locked")]
    [InlineData(-25293, MacOsPermissionState.Denied, "keychain-locked")]
    [InlineData(-25291, MacOsPermissionState.Unavailable, "keychain-unavailable")]
    [InlineData(-25294, MacOsPermissionState.Unavailable, "keychain-unavailable")]
    [InlineData(-25295, MacOsPermissionState.Unavailable, "keychain-unavailable")]
    public void MacOsPermissionService_Keychain_MapsSecurityStatusCodes(
        int osStatus,
        MacOsPermissionState expectedState,
        string? expectedDetail)
    {
        var probe = new FakeMacOsPermissionProbe { KeychainStatus = osStatus };
        var service = new MacOsPermissionService(probe, new SettingsService(new AppSettings { PersistenceDisabled = true }), _ => { });

        var status = service.Check(MacOsPermissionKind.Keychain);
        Assert.Equal(expectedState, status.State);
        Assert.Equal(expectedDetail, status.DetailCode);
        Assert.False(status.CanRequestInline);
        Assert.False(status.CanOpenSettings);
    }

    [Fact]
    public void MacOsSession_PrivacySettingsUrls_AllowlistsOnlyTwoPrivacyPanes()
    {
        Assert.Equal(
            "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility",
            MacOsSession.GetPrivacySettingsUrl(MacOsPermissionKind.Accessibility));
        Assert.Equal(
            "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone",
            MacOsSession.GetPrivacySettingsUrl(MacOsPermissionKind.Microphone));
        Assert.Null(MacOsSession.GetPrivacySettingsUrl(MacOsPermissionKind.Keychain));
        Assert.Null(MacOsSession.GetPrivacySettingsUrl((MacOsPermissionKind)999));

        var opened = new List<MacOsPermissionKind>();
        var session = new MacOsSession(
            isPackagedOverride: () => true,
            hasMicUsageOverride: () => true,
            appNameOverride: () => "Hakata",
            openPrivacyOverride: kind =>
            {
                if (MacOsSession.GetPrivacySettingsUrl(kind) is null)
                    return false;
                opened.Add(kind);
                return true;
            });

        Assert.True(session.IsPackagedAppBundle);
        Assert.True(session.HasMicrophoneUsageDescription);
        Assert.Equal("Hakata", session.CurrentProcessAppName);
        Assert.True(session.OpenPrivacySettings(MacOsPermissionKind.Accessibility));
        Assert.True(session.OpenPrivacySettings(MacOsPermissionKind.Microphone));
        Assert.False(session.OpenPrivacySettings(MacOsPermissionKind.Keychain));
        Assert.Equal(
            [MacOsPermissionKind.Accessibility, MacOsPermissionKind.Microphone],
            opened);

        if (!OperatingSystem.IsMacOS())
            Assert.False(new MacOsSession().OpenPrivacySettings(MacOsPermissionKind.Accessibility));
    }

    [Fact]
    public void KeyProtectorAndHistoryCrypto_MacOsKeychainBackend_EnforcesHeaderTagTamperingAndNonWipingFallback()
    {
        var backend = new MemoryKeychainBackend { IsAvailable = true };
        using var scope = KeyProtector.UseTestBackend(backend);

        Assert.True(KeyProtector.Available);

        const string secret = "sk-macos-keychain-secret-123";
        var sealedValue = KeyProtector.Protect(secret);
        Assert.StartsWith("enc:v1:", sealedValue, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, sealedValue, StringComparison.Ordinal);

        // Verify 0x4B ('K') envelope version header byte
        var envelope = Convert.FromBase64String(sealedValue["enc:v1:".Length..]);
        Assert.True(envelope.Length > 1 + 12 + 16);
        Assert.Equal(0x4B, envelope[0]);
        Assert.Equal(secret, KeyProtector.Unprotect(sealedValue));

        // Tampered ciphertext byte returns ""
        var tamperedCipher = (byte[])envelope.Clone();
        tamperedCipher[^1] ^= 0xFF;
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(tamperedCipher)));

        // Tampered tag byte returns ""
        var tamperedTag = (byte[])envelope.Clone();
        tamperedTag[1 + 12] ^= 0xFF;
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(tamperedTag)));

        // "enc:v1:" missing 0x4B version header returns ""
        var wrongVersion = (byte[])envelope.Clone();
        wrongVersion[0] = 0x4A;
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:" + Convert.ToBase64String(wrongVersion)));
        Assert.Equal("", KeyProtector.Unprotect("enc:v1:bm90IGEgY2lwaGVy"));

        // HistoryCrypto wraps history.key when Keychain is available
        WithTempHome(dir =>
        {
            var createdDek = HistoryCrypto.LoadOrCreateKey(dir);
            Assert.NotNull(createdDek);
            Assert.Equal(32, createdDek!.Length);

            var keyFileBytes = File.ReadAllBytes(HistoryCrypto.KeyPath(dir));
            Assert.True(keyFileBytes.AsSpan().StartsWith("enc:v1:"u8));

            var readOk = HistoryCrypto.ReadKey(dir);
            Assert.Equal(HistoryCrypto.KeyKind.Machine, readOk.Kind);
            Assert.Equal(createdDek, readOk.Dek);

            // Locked/unavailable Keychain: Available == false, ReadKey returns Unreadable without clobbering,
            // and Protect/MachineKeyFileBytes preserve plaintext without generating a conflicting fallback key.
            backend.IsAvailable = false;
            backend.StatusCode = -25308; // errSecInteractionNotAllowed
            Assert.False(KeyProtector.Available);
            Assert.Equal(secret, KeyProtector.Protect(secret));
            Assert.Equal("", KeyProtector.Unprotect(sealedValue));

            var readLocked = HistoryCrypto.ReadKey(dir);
            Assert.Equal(HistoryCrypto.KeyKind.Unreadable, readLocked.Kind);
            Assert.Null(readLocked.Dek);

            var rawDek = RandomNumberGenerator.GetBytes(32);
            Assert.Same(rawDek, HistoryCrypto.MachineKeyFileBytes(rawDek));

            var dirNoKeychain = Path.Combine(dir, "no-keychain");
            var plainDek = HistoryCrypto.LoadOrCreateKey(dirNoKeychain);
            Assert.NotNull(plainDek);
            Assert.Equal(32, File.ReadAllBytes(HistoryCrypto.KeyPath(dirNoKeychain)).Length);
        });

        // Re-unlocking restores full decryption of the previously sealed key & history.key
        backend.IsAvailable = true;
        backend.StatusCode = 0;
        Assert.True(KeyProtector.Available);
        Assert.Equal(secret, KeyProtector.Unprotect(sealedValue));

        var cfg = new ProviderConfig { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = secret };
        var json = JsonSerializer.Serialize(cfg, AppJson.Options);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        var roundTripped = JsonSerializer.Deserialize<ProviderConfig>(json, AppJson.Options)!;
        Assert.Equal(secret, roundTripped.ApiKey);
    }

    [Theory]
    [InlineData("password-profile")]
    [InlineData("denied-after-first-read")]
    [InlineData("raw-history-key")]
    public void SavingWhileKeychainDeniesTheKey_KeepsTheStoredApiKey(string profile)
    {
        var backend = new MemoryKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);
        WithTempHome(dir =>
        {
            Directory.CreateDirectory(dir);
            var dek = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(HistoryCrypto.KeyPath(dir), profile switch
            {
                "password-profile" => Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(dek, "pw")),
                "raw-history-key" => dek,
                _ => HistoryCrypto.MachineKeyFileBytes(dek),
            });
            var original = new AppSettings();
            original.Providers.Add(SampleProvider("sk-secret"));
            new SettingsService(original, dek).Save();

            // the launch that cannot read the Keychain: load, then save as closing the window does
            backend.ReadsLeft = profile == "denied-after-first-read" ? 1 : 0;
            var profileDek = profile == "password-profile" ? dek : HistoryCrypto.LoadKey(dir);
            var denied = SettingsService.Load(profileDek);
            Assert.Equal("", Assert.Single(denied.Providers).ApiKey);
            new SettingsService(denied, profileDek).Save();

            backend.ReadsLeft = int.MaxValue;
            Assert.Equal("sk-secret", Assert.Single(SettingsService.Load(dek).Providers).ApiKey);
        });
    }

    [AvaloniaFact]
    public void SettingsDialogSave_WhileKeychainIsLocked_KeepsTheStoredApiKey()
    {
        var backend = new MemoryKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);
        var settings = SettingsWithLockedKey(backend, "sk-secret");

        using (var vm = new SettingsViewModel(new SettingsService(settings)))
        {
            vm.Providers.Rows[0].Model = "other-model";
            vm.SaveCommand.Execute(null);
        }

        Assert.Equal("other-model", settings.Providers[0].Model);
        Assert.Equal("sk-secret", ReadBackAfterUnlock(backend, settings).ApiKey);
    }

    [AvaloniaFact]
    public void OnboardingRerun_WhileKeychainIsLocked_KeepsTheStoredApiKey()
    {
        var backend = new MemoryKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);
        var settings = SettingsWithLockedKey(backend, "sk-secret");

        using (var vm = new OnboardingViewModel(new SettingsService(settings)))
        {
            // edited and added back, so the provider is rebuilt from the form
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            vm.Model = "other-model";
            vm.AddAnotherProviderCommand.Execute(null);
            Assert.Single(vm.AddedProviders);
            vm.NextCommand.Execute(null);
            vm.NextCommand.Execute(null);
            vm.NextCommand.Execute(null);
            Assert.True(vm.Completed);
        }

        Assert.Equal("other-model", settings.Providers[0].Model);
        Assert.Equal("sk-secret", ReadBackAfterUnlock(backend, settings).ApiKey);
    }

    [AvaloniaTheory]
    [InlineData("https://other.example.org/v1", "")]
    [InlineData("https://api.example.com/v2", "sk-secret")]
    public void LockedKey_StaysWithItsServer_WhenTheAddressIsEdited(string newUrl, string expectedKey)
    {
        var backend = new MemoryKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);

        var fromDialog = SettingsWithLockedKey(backend, "sk-secret");
        using (var vm = new SettingsViewModel(new SettingsService(fromDialog)))
        {
            vm.Providers.Rows[0].BaseUrl = newUrl;
            vm.SaveCommand.Execute(null);
        }
        Assert.Equal(newUrl, fromDialog.Providers[0].BaseUrl);
        Assert.Equal(expectedKey, ReadBackAfterUnlock(backend, fromDialog).ApiKey);

        var fromOnboarding = SettingsWithLockedKey(backend, "sk-secret");
        using (var vm = new OnboardingViewModel(new SettingsService(fromOnboarding)))
        {
            vm.EditAddedProviderCommand.Execute(vm.AddedProviders[0]);
            vm.BaseUrl = newUrl;
            vm.AddAnotherProviderCommand.Execute(null);
            vm.NextCommand.Execute(null);
            vm.NextCommand.Execute(null);
            vm.NextCommand.Execute(null);
            Assert.True(vm.Completed);
        }
        Assert.Equal(newUrl, fromOnboarding.Providers[0].BaseUrl);
        Assert.Equal(expectedKey, ReadBackAfterUnlock(backend, fromOnboarding).ApiKey);
    }

    [AvaloniaFact]
    public void KeyTypedWhileKeychainIsLocked_ReplacesTheStoredOneForGood()
    {
        var backend = new MemoryKeychainBackend();
        using var scope = KeyProtector.UseTestBackend(backend);
        var settings = SettingsWithLockedKey(backend, "sk-old");

        using (var vm = new SettingsViewModel(new SettingsService(settings)))
        {
            vm.Providers.Rows[0].ApiKey = "sk-new";
            vm.SaveCommand.Execute(null);
        }
        Assert.Equal("sk-new", ReadBackAfterUnlock(backend, settings).ApiKey);

        // clearing the new key must not bring the old one back
        using (var vm = new SettingsViewModel(new SettingsService(settings)))
        {
            vm.Providers.Rows[0].ApiKey = "";
            vm.SaveCommand.Execute(null);
        }
        Assert.Equal("", ReadBackAfterUnlock(backend, settings).ApiKey);
    }

    static ProviderConfig SampleProvider(string apiKey) =>
        new() { Name = "p", BaseUrl = "https://api.example.com/v1", ApiKey = apiKey, Model = "m" };

    /// <summary>Settings as loaded from disk while the Keychain refuses to open <paramref name="apiKey"/>.</summary>
    static AppSettings SettingsWithLockedKey(MemoryKeychainBackend backend, string apiKey)
    {
        var json = JsonSerializer.Serialize(SampleProvider(apiKey), AppJson.Options);
        backend.IsAvailable = false;
        var locked = JsonSerializer.Deserialize<ProviderConfig>(json, AppJson.Options)!;
        Assert.Equal("", locked.ApiKey);
        return new AppSettings { PersistenceDisabled = true, Providers = [locked] };
    }

    static ProviderConfig ReadBackAfterUnlock(MemoryKeychainBackend backend, AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings.Providers[0], AppJson.Options);
        backend.IsAvailable = true;
        return JsonSerializer.Deserialize<ProviderConfig>(json, AppJson.Options)!;
    }

    [Fact]
    public void SettingsWithTheRemovedInputMonitoringFlag_StillLoad()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(
            """{ "InputMonitoringPrompted": true, "AccessibilityPrompted": true, "GlobalHotkey": "Ctrl+Alt+Y" }""",
            AppJson.Options)!;

        Assert.True(settings.AccessibilityPrompted);
        Assert.Equal("Ctrl+Alt+Y", settings.GlobalHotkey);
    }

    [AvaloniaFact]
    public void AppSettingsAndLinuxSession_PreserveDefaultsAndWaylandCapabilities()
    {
        var defaults = new AppSettings();
        var expectedHotkeysDefault = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        Assert.Equal(expectedHotkeysDefault, defaults.GlobalHotkeyEnabled);
        Assert.Equal(expectedHotkeysDefault, defaults.DoubleCopyEnabled);
        Assert.False(defaults.AccessibilityPrompted);

        // Explicit Linux override must stay isolated from macOS capability logic
        var waylandCaps = LinuxSession.CreateCapabilities(
            isLinuxOverride: () => true,
            getEnv: k => k switch
            {
                "WAYLAND_DISPLAY" => "wayland-0",
                "XDG_SESSION_TYPE" => "wayland",
                _ => null,
            });
        Assert.Equal(LinuxDisplayServer.Wayland, waylandCaps.DisplayServer);
        Assert.True(waylandCaps.IsNativeWayland);
        Assert.False(waylandCaps.CanSynthesizeInput);

        // SetMacOsAccessibilityTrusted never mutates Wayland capabilities, and only updates DisplayServer.None
        try
        {
            LinuxSession.RefreshFromEnvironment(
                isLinuxOverride: () => true,
                getEnv: k => k == "WAYLAND_DISPLAY" ? "wayland-0" : null);
            var afterOnWayland = LinuxSession.SetMacOsAccessibilityTrusted(true);
            Assert.Equal(LinuxDisplayServer.Wayland, afterOnWayland.DisplayServer);
            Assert.False(afterOnWayland.CanSynthesizeInput);

            LinuxSession.RefreshFromEnvironment(isLinuxOverride: () => false);
            var nonLinuxTrue = LinuxSession.SetMacOsAccessibilityTrusted(true);
            Assert.Equal(LinuxDisplayServer.None, nonLinuxTrue.DisplayServer);
            Assert.True(nonLinuxTrue.CanSynthesizeInput);

            var nonLinuxFalse = LinuxSession.SetMacOsAccessibilityTrusted(false);
            Assert.False(nonLinuxFalse.CanSynthesizeInput);
        }
        finally
        {
            LinuxSession.RefreshFromEnvironment();
        }
    }
}
