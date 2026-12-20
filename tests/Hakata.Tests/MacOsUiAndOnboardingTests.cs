using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Settings;
using Xunit;

namespace Hakata.Tests;

public sealed class MacOsUiAndOnboardingTests : SelfTestBase
{
    static readonly string[] LocaleCodes = ["en", "ja", "zh-CN", "es", "de", "fr", "ru"];

    static readonly string[] NewMacOsResxKeys =
    [
        "Quick_ToastCopiedMacOsAccessibility",
        "VM_Quick_PasteNeedsAccessibility",
        "Settings_Display_Shortcut_Desc_MacOs",
        "Settings_Display_Shortcut_Placeholder_MacOs",
        "Settings_Display_DoubleCopy_Title_MacOs",
        "Settings_Display_DoubleCopy_Desc_MacOs",
        "Settings_Display_DoubleCopy_Tip_MacOs",
        "Settings_Display_Tray_Header_MacOs",
        "Settings_Display_ShowTray_Title_MacOs",
        "Settings_Display_ShowTray_Desc_MacOs",
        "Settings_Display_ShowTray_Tip_MacOs",
        "Settings_Display_MinToTray_Title_MacOs",
        "Settings_Display_MinToTray_Desc_MacOs",
        "Settings_Display_MinToTray_Tip_MacOs",
        "Settings_Display_StartInTray_Title_MacOs",
        "Settings_Display_StartInTray_Desc_MacOs",
        "Settings_Display_StartInTray_Tip_MacOs",
        "MacOs_Perm_State_Granted",
        "MacOs_Perm_State_Denied",
        "MacOs_Perm_State_Restricted",
        "MacOs_Perm_State_NotDetermined",
        "MacOs_Perm_State_Unavailable",
        "Settings_MacOs_Permissions_Header",
        "Settings_MacOs_Permissions_Desc",
        "Settings_MacOs_RefreshPermissions",
        "Settings_MacOs_RequestAccess",
        "Settings_MacOs_OpenSystemSettings",
        "Settings_MacOs_Accessibility_Title",
        "Settings_MacOs_Accessibility_Desc",
        "Settings_MacOs_InputMonitoring_Title",
        "Settings_MacOs_InputMonitoring_Desc",
        "Settings_MacOs_Microphone_Header",
        "Settings_MacOs_Microphone_Title",
        "Settings_MacOs_Microphone_Desc",
        "Settings_MacOs_Microphone_Detail_Denied",
        "Settings_MacOs_Microphone_Detail_Restricted",
        "Settings_MacOs_Microphone_Detail_MissingUsage",
        "Settings_MacOs_Microphone_Detail_Unavailable",
        "Settings_MacOs_Keychain_Header",
        "Settings_MacOs_Keychain_Title",
        "Settings_MacOs_Keychain_Desc",
        "Settings_MacOs_Keychain_Detail_Granted",
        "Settings_MacOs_Keychain_Detail_Denied",
        "Settings_MacOs_Keychain_Detail_Unavailable",
        "Onboarding_Prefs_DoubleCopyTitle_MacOs",
        "Onboarding_Prefs_DoubleCopyDesc_MacOs",
        "Onboarding_MacOs_Permissions_Header",
        "Onboarding_MacOs_Permissions_Subtitle",
    ];

    [Theory]
    [InlineData(MacOsPermissionState.Granted, true, false, true)]
    [InlineData(MacOsPermissionState.Denied, false, false, true)]
    [InlineData(MacOsPermissionState.Restricted, false, false, true)]
    [InlineData(MacOsPermissionState.NotDetermined, false, true, true)]
    [InlineData(MacOsPermissionState.Unavailable, false, false, false)]
    public void SettingsViewModel_MapsAllFivePermissionStates_AndPlatformNotice(
        MacOsPermissionState state,
        bool expectedGranted,
        bool expectedCanRequest,
        bool expectedCanOpenSettings)
    {
        WithTempHome(_ =>
        {
            var settingsService = new SettingsService(SettingsService.Load());
            settingsService.Settings.GlobalHotkeyEnabled = true;

            var micDetail = state == MacOsPermissionState.Unavailable ? "missing-mic-usage-description" : "";
            var canOpen = state != MacOsPermissionState.Unavailable;
            var probe = new MutableMacOsPermissionService
            {
                Accessibility = new(MacOsPermissionKind.Accessibility, state, CanRequestInline: state == MacOsPermissionState.NotDetermined, CanOpenSettings: canOpen),
                InputMonitoring = new(MacOsPermissionKind.InputMonitoring, state, CanRequestInline: state == MacOsPermissionState.NotDetermined, CanOpenSettings: canOpen),
                Microphone = new(MacOsPermissionKind.Microphone, state, CanRequestInline: state == MacOsPermissionState.NotDetermined, CanOpenSettings: true, DetailCode: micDetail),
                Keychain = new(MacOsPermissionKind.Keychain, state, CanRequestInline: false, CanOpenSettings: canOpen),
            };

            using var http = new HttpClient();
            using var vm = new SettingsViewModel(
                settingsService,
                http,
                macOsPermissions: probe,
                isMacOsOverride: true);

            Assert.True(vm.IsMacOs);
            Assert.Equal(expectedGranted, vm.IsAccessibilityGranted);
            Assert.Equal(expectedCanRequest, vm.CanRequestAccessibility);
            Assert.Equal(expectedCanOpenSettings, vm.CanOpenAccessibilitySettings);
            Assert.Equal(expectedGranted, vm.IsInputMonitoringGranted);
            Assert.Equal(expectedCanRequest, vm.CanRequestInputMonitoring);
            Assert.Equal(expectedCanOpenSettings, vm.CanOpenInputMonitoringSettings);
            Assert.Equal(expectedGranted, vm.IsMicrophoneGranted);
            Assert.Equal(expectedCanRequest, vm.CanRequestMicrophone);
            Assert.Equal(expectedCanOpenSettings || state == MacOsPermissionState.Unavailable, vm.CanOpenMicrophoneSettings);
            Assert.Equal(expectedGranted, vm.IsKeychainGranted);

            Assert.False(string.IsNullOrWhiteSpace(vm.AccessibilityStateLabel));
            Assert.False(string.IsNullOrWhiteSpace(vm.InputMonitoringStateLabel));
            Assert.False(string.IsNullOrWhiteSpace(vm.MicrophoneStateLabel));
            Assert.False(string.IsNullOrWhiteSpace(vm.KeychainStateLabel));
            Assert.False(string.IsNullOrWhiteSpace(vm.KeychainStatusDetail));

            if (state == MacOsPermissionState.Unavailable)
                Assert.Contains("Info.plist", vm.MicrophonePermissionDetail, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(!expectedGranted, vm.ShowPlatformHotkeyNotice);
            if (!expectedGranted)
                Assert.False(string.IsNullOrWhiteSpace(vm.PlatformHotkeyNoticeText));

            // Granting Accessibility and refreshing clears the notice.
            probe.Accessibility = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Granted, false, true);
            vm.RefreshPermissionsCommand.Execute(null);
            Assert.True(vm.IsAccessibilityGranted);
            Assert.False(vm.ShowPlatformHotkeyNotice);
        });
    }

    [Fact]
    public async Task SettingsViewModel_PromptCommands_DoNotDirtySettings_AndOpenPrivacyPaneDelegates()
    {
        await WithTempHomeAsync(async _ =>
        {
            var settingsService = new SettingsService(SettingsService.Load());
            var probe = new MutableMacOsPermissionService
            {
                Accessibility = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.NotDetermined, true, true),
                InputMonitoring = new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.NotDetermined, true, true),
                Microphone = new(MacOsPermissionKind.Microphone, MacOsPermissionState.NotDetermined, true, true),
                Keychain = new(MacOsPermissionKind.Keychain, MacOsPermissionState.Granted, false, true),
                RequestResults =
                {
                    [MacOsPermissionKind.Accessibility] = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Denied, false, true),
                    [MacOsPermissionKind.InputMonitoring] = new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Denied, false, true),
                    [MacOsPermissionKind.Microphone] = new(MacOsPermissionKind.Microphone, MacOsPermissionState.Granted, false, true),
                },
            };

            using var http = new HttpClient();
            using var vm = new SettingsViewModel(
                settingsService,
                http,
                macOsPermissions: probe,
                isMacOsOverride: true);

            Assert.False(vm.IsDirty);

            await vm.RequestAccessibilityCommand.ExecuteAsync(null);
            Assert.Equal(MacOsPermissionState.Denied, vm.AccessibilityPermission.State);
            Assert.False(vm.IsDirty);

            await vm.RequestInputMonitoringCommand.ExecuteAsync(null);
            Assert.Equal(MacOsPermissionState.Denied, vm.InputMonitoringPermission.State);
            Assert.False(vm.IsDirty);

            await vm.RequestMicrophoneCommand.ExecuteAsync(null);
            Assert.Equal(MacOsPermissionState.Granted, vm.MicrophonePermission.State);
            Assert.False(vm.IsDirty);

            vm.OpenPrivacyPaneCommand.Execute(MacOsPermissionKind.Accessibility);
            vm.OpenPrivacyPaneCommand.Execute(MacOsPermissionKind.InputMonitoring);
            Assert.Equal([MacOsPermissionKind.Accessibility, MacOsPermissionKind.InputMonitoring], probe.OpenedKinds);
        });
    }

    [AvaloniaFact]
    public void SettingsSearchIndex_ExcludesMacOsEntriesOnNonMacOs()
    {
        WithTempHome(_ =>
        {
            var macOnlyNames = new HashSet<string>(StringComparer.Ordinal)
            {
                "MacOsPermissionsSection",
                "MacOsMicrophoneSection",
                "MacOsKeychainSection",
                "MacOsAccessibilityRow",
                "MacOsInputMonitoringRow",
                "MacOsMicrophoneRow",
                "MacOsKeychainRow",
            };

            var settingsService = new SettingsService(SettingsService.Load());
            using var http = new HttpClient();
            using var vm = new SettingsViewModel(settingsService, http);
            using var history = new History(null);
            var win = new SettingsWindow(vm, history, settingsService);
            win.Show();
            try
            {
                var tabs = win.GetLogicalDescendants().OfType<TabControl>().First();
                var entries = SettingsSearchIndex.Build(tabs);
                var allNames = entries
                    .Select(e => e.Target.Name)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .ToHashSet(StringComparer.Ordinal);

                if (!OperatingSystem.IsMacOS())
                {
                    Assert.DoesNotContain(macOnlyNames, n => allNames.Contains(n));

                    foreach (var term in new[] { "Accessibility", "Input Monitoring", "Keychain" })
                    {
                        var termHits = SettingsSearchIndex.Search(entries, term)
                            .Select(h => h.Target.Name)
                            .Where(n => !string.IsNullOrEmpty(n) && macOnlyNames.Contains(n!));
                        Assert.Empty(termHits);
                    }
                }
            }
            finally
            {
                win.Close();
            }
        });
    }

    [Fact]
    public async Task OnboardingViewModel_RendersNonBlockingMacOsPermissions_AndPreservesThreeSteps()
    {
        await WithTempHomeAsync(async _ =>
        {
            var settingsService = new SettingsService(SettingsService.Load());
            var probe = new MutableMacOsPermissionService
            {
                Accessibility = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Denied, false, true),
                InputMonitoring = new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.NotDetermined, true, true),
                Microphone = new(MacOsPermissionKind.Microphone, MacOsPermissionState.NotDetermined, true, true),
                Keychain = new(MacOsPermissionKind.Keychain, MacOsPermissionState.Granted, false, true),
                RequestResults =
                {
                    [MacOsPermissionKind.InputMonitoring] = new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.Granted, false, true),
                    [MacOsPermissionKind.Microphone] = new(MacOsPermissionKind.Microphone, MacOsPermissionState.Granted, false, true),
                },
            };

            using var http = new HttpClient();
            using var vm = new OnboardingViewModel(
                settingsService,
                http,
                macOsPermissions: probe,
                isMacOsOverride: true);

            Assert.Equal(3, OnboardingViewModel.TotalSteps);
            Assert.True(vm.IsMacOs);
            Assert.True(vm.ShowPlatformHotkeyNotice);
            Assert.False(vm.IsAccessibilityGranted);
            Assert.True(vm.CanOpenAccessibilitySettings);
            Assert.True(vm.CanRequestInputMonitoring);
            Assert.True(vm.CanRequestMicrophone);

            await vm.RequestInputMonitoringCommand.ExecuteAsync(null);
            await vm.RequestMicrophoneCommand.ExecuteAsync(null);
            Assert.True(vm.IsInputMonitoringGranted);
            Assert.True(vm.IsMicrophoneGranted);

            vm.OpenPrivacyPaneCommand.Execute(MacOsPermissionKind.Microphone);
            Assert.Contains(MacOsPermissionKind.Microphone, probe.OpenedKinds);

            probe.Accessibility = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.Granted, false, true);
            vm.RefreshPermissionsCommand.Execute(null);
            Assert.True(vm.IsAccessibilityGranted);
            Assert.False(vm.ShowPlatformHotkeyNotice);

            // Onboarding can proceed through all 3 steps even without granting permissions beforehand.
            vm.NextCommand.Execute(null);
            vm.SkipCommand.Execute(null);
            Assert.Equal(2, vm.Step);
        });
    }

    [Fact]
    public void LocalizationResx_AllSevenFilesHaveValidXmlParity_UpdatedNotice_AndAllNewMacOsKeys()
    {
        var resourcesDir = FindResourcesDir();
        Assert.Equal(48, NewMacOsResxKeys.Length);

        var maps = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var code in LocaleCodes)
        {
            var fileName = code == "en" ? "Strings.resx" : $"Strings.{code}.resx";
            var path = Path.Combine(resourcesDir, fileName);
            Assert.True(File.Exists(path), $"Missing resource file: {path}");

            var doc = XDocument.Load(path);
            var entries = doc.Root!
                .Elements("data")
                .ToDictionary(
                    el => (string)el.Attribute("name")!,
                    el => (string?)el.Element("value") ?? "",
                    StringComparer.Ordinal);
            maps[code] = entries;
        }

        var enKeys = maps["en"].Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var code in LocaleCodes)
        {
            var current = maps[code];
            var missing = enKeys.Except(current.Keys, StringComparer.Ordinal).ToList();
            var extra = current.Keys.Except(enKeys, StringComparer.Ordinal).ToList();
            Assert.True(missing.Count == 0, $"{code} missing keys: {string.Join(", ", missing)}");
            Assert.True(extra.Count == 0, $"{code} extra keys: {string.Join(", ", extra)}");

            Assert.True(current.TryGetValue("Settings_Quick_MacOsNotice", out var notice) && !string.IsNullOrWhiteSpace(notice));
            foreach (var key in NewMacOsResxKeys)
            {
                Assert.True(current.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val),
                    $"Locale {code} has empty or missing value for {key}");
            }
        }

        // Verify stale pre-macOS wording was replaced in English notice.
        var enNotice = maps["en"]["Settings_Quick_MacOsNotice"];
        Assert.DoesNotContain("Windows only", enNotice, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not yet supported", enNotice, StringComparison.OrdinalIgnoreCase);
    }

    static string FindResourcesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "hakata", "Resources");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/hakata/Resources directory.");
    }

    sealed class MutableMacOsPermissionService : IMacOsPermissionService
    {
        public MacOsPermissionStatus Accessibility { get; set; } = new(MacOsPermissionKind.Accessibility, MacOsPermissionState.NotDetermined, true, true);
        public MacOsPermissionStatus InputMonitoring { get; set; } = new(MacOsPermissionKind.InputMonitoring, MacOsPermissionState.NotDetermined, true, true);
        public MacOsPermissionStatus Microphone { get; set; } = new(MacOsPermissionKind.Microphone, MacOsPermissionState.NotDetermined, true, true);
        public MacOsPermissionStatus Keychain { get; set; } = new(MacOsPermissionKind.Keychain, MacOsPermissionState.Granted, false, true);

        public Dictionary<MacOsPermissionKind, MacOsPermissionStatus> RequestResults { get; } = new();
        public List<MacOsPermissionKind> OpenedKinds { get; } = [];

        public event Action<MacOsPermissionSnapshot>? SnapshotChanged;

        public MacOsPermissionSnapshot GetSnapshot() => new(
            Accessibility,
            InputMonitoring,
            Microphone,
            Keychain,
            IsPackagedBundle: Microphone.DetailCode != "missing-mic-usage-description",
            HasMicUsageDescription: Microphone.DetailCode != "missing-mic-usage-description");

        public MacOsPermissionStatus Check(MacOsPermissionKind kind) => kind switch
        {
            MacOsPermissionKind.Accessibility => Accessibility,
            MacOsPermissionKind.InputMonitoring => InputMonitoring,
            MacOsPermissionKind.Microphone => Microphone,
            MacOsPermissionKind.Keychain => Keychain,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        public Task<MacOsPermissionStatus> RequestAsync(MacOsPermissionKind kind, CancellationToken ct = default)
        {
            if (RequestResults.TryGetValue(kind, out var next))
            {
                switch (kind)
                {
                    case MacOsPermissionKind.Accessibility: Accessibility = next; break;
                    case MacOsPermissionKind.InputMonitoring: InputMonitoring = next; break;
                    case MacOsPermissionKind.Microphone: Microphone = next; break;
                    case MacOsPermissionKind.Keychain: Keychain = next; break;
                }
                SnapshotChanged?.Invoke(GetSnapshot());
                return Task.FromResult(next);
            }
            return Task.FromResult(Check(kind));
        }

        public bool OpenSystemSettings(MacOsPermissionKind kind)
        {
            OpenedKinds.Add(kind);
            return true;
        }
    }
}
