using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Tmds.DBus.Protocol;
using Xunit;

namespace Hakata;

public sealed class LinuxDesktopIntegrationTests : SelfTestBase
{
    sealed class FakePortalDbusChannel : IXdgPortalDbusChannel
    {
        public object ConnectionIdentity { get; } = new();
        public bool HasOwner { get; set; } = true;
        public uint? PortalVersion { get; set; } = 1;
        public Exception? RegistryRegisterException { get; set; }
        public Func<Exception?>? RegistryRegisterExceptionFactory { get; set; }
        public Exception? CreateSessionException { get; set; }
        public uint CreateSessionResponse { get; set; }
        public ObjectPath ReturnedSessionHandle { get; set; } = new("/org/freedesktop/portal/desktop/session/_1_7/hakata_sess_1");
        public uint ListShortcutsResponse { get; set; }
        public Dictionary<string, VariantValue>? ListShortcutsResults { get; set; }
        public uint BindShortcutsResponse { get; set; }
        public Dictionary<string, VariantValue>? BindShortcutsResults { get; set; }

        public List<(string Step, object ConnectionIdentity)> CallSequence { get; } = [];
        public List<(string Destination, string Path, string Interface, string Member, string Signature, string AppId, IReadOnlyDictionary<string, VariantValue> Options)> RegistryRegisterCalls { get; } = [];
        public List<string> BindPreferredTriggers { get; } = [];
        public int CloseSessionCount { get; private set; }

        public Task<bool> NameHasOwnerAsync(string name, CancellationToken ct) => Task.FromResult(HasOwner);

        public Task<uint?> GetPortalGlobalShortcutsVersionAsync(CancellationToken ct) => Task.FromResult(PortalVersion);

        public Task CallRegistryRegisterAsync(
            string destination,
            string path,
            string @interface,
            string member,
            string signature,
            string appId,
            IReadOnlyDictionary<string, VariantValue> options,
            CancellationToken ct)
        {
            CallSequence.Add(("Registry.Register", ConnectionIdentity));
            RegistryRegisterCalls.Add((destination, path, @interface, member, signature, appId, new Dictionary<string, VariantValue>(options)));

            var ex = RegistryRegisterExceptionFactory?.Invoke() ?? RegistryRegisterException;
            if (ex is not null)
                return Task.FromException(ex);

            return Task.CompletedTask;
        }

        public Task<(uint Response, Dictionary<string, VariantValue> Results)> CreateSessionRequestAsync(
            string destination,
            string path,
            string @interface,
            string member,
            string signature,
            string handleToken,
            string sessionHandleToken,
            TimeSpan responseTimeout,
            CancellationToken ct)
        {
            CallSequence.Add(("GlobalShortcuts.CreateSession", ConnectionIdentity));
            if (CreateSessionException is not null)
                return Task.FromException<(uint, Dictionary<string, VariantValue>)>(CreateSessionException);

            var results = CreateSessionResponse == 0
                ? new Dictionary<string, VariantValue>
                {
                    ["session_handle"] = VariantValue.ObjectPath(ReturnedSessionHandle),
                }
                : new Dictionary<string, VariantValue>();

            return Task.FromResult((CreateSessionResponse, results));
        }

        public Task<(uint Response, Dictionary<string, VariantValue> Results)> ListShortcutsRequestAsync(
            string destination,
            string path,
            string @interface,
            string member,
            string signature,
            ObjectPath sessionHandle,
            string handleToken,
            TimeSpan responseTimeout,
            CancellationToken ct)
        {
            CallSequence.Add(("GlobalShortcuts.ListShortcuts", ConnectionIdentity));
            return Task.FromResult((ListShortcutsResponse, ListShortcutsResults ?? new Dictionary<string, VariantValue>()));
        }

        public Task<(uint Response, Dictionary<string, VariantValue> Results)> BindShortcutsRequestAsync(
            string destination,
            string path,
            string @interface,
            string member,
            string signature,
            ObjectPath sessionHandle,
            IReadOnlyList<PortalShortcutInfo> shortcuts,
            string parentWindow,
            string handleToken,
            TimeSpan responseTimeout,
            CancellationToken ct)
        {
            CallSequence.Add(("GlobalShortcuts.BindShortcuts", ConnectionIdentity));
            BindPreferredTriggers.Add(shortcuts[0].TriggerDescription!);
            return Task.FromResult((BindShortcutsResponse, BindShortcutsResults ?? new Dictionary<string, VariantValue>()));
        }

        public Task CloseSessionAsync(
            string destination,
            string path,
            string @interface,
            string member,
            CancellationToken ct)
        {
            CloseSessionCount++;
            CallSequence.Add(("Session.Close", ConnectionIdentity));
            return Task.CompletedTask;
        }

        public Task EnsureSignalSubscriptionsAsync(
            Action<ObjectPath, string, string?> onShortcutActivated,
            Action<ObjectPath, string> onShortcutDeactivated,
            Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>> onShortcutsChanged) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static T WithTempXdgDataHome<T>(Func<string, T> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-xdg-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            return body(dir);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void WithTempXdgDataHome(Action<string> body) =>
        WithTempXdgDataHome<object?>(dir => { body(dir); return null; });

    static LinuxDesktopIntegration CreateTempDesktopIntegration(
        string dataHome,
        string? processPath = "/opt/hakata/Hakata",
        string? appImage = null,
        string? appDir = null,
        bool isLinux = true,
        Func<string, bool>? fileExists = null,
        Func<byte[]?>? getIconBytes = null)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["XDG_DATA_HOME"] = dataHome,
            ["APPIMAGE"] = appImage,
            ["APPDIR"] = appDir,
        };
        return new LinuxDesktopIntegration(
            getEnv: key => env.TryGetValue(key, out var val) ? val : null,
            getHomeDir: () => dataHome,
            getProcessPath: () => processPath,
            isLinux: () => isLinux,
            fileExists: fileExists ?? (_ => false),
            getIconBytes: getIconBytes,
            refreshCaches: (_, _) => { });
    }

    static LinuxDesktopCapabilities CreateWaylandCapabilities(bool globalShortcutsSupported = true) => new(
        DisplayServer: LinuxDisplayServer.Wayland,
        IsNativeWayland: true,
        HasWaylandSocket: true,
        HasX11Display: false,
        GlobalShortcutsSupported: globalShortcutsSupported,
        BackgroundClipboard: WaylandClipboardCapability.AvailableExtDataControl,
        CanCaptureSelection: true,
        CanMonitorDoubleCopy: true,
        CanSynthesizeInput: false,
        TrayWatcherAvailable: true);

    static WaylandDataControlClient CreateDummyWaylandDataControl(DoubleCopyDetector dc, Func<bool> own) =>
        new(dc, own, transport: null, capabilityCallback: _ => { });

    // ---- R1: Portal App ID Registration ----

    [Fact]
    public async Task DbusTransport_RegistersAppIdOnSameConnectionBeforeCreateSession_AndDegradesOrClassifiesErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));

        // 1. Happy path: Registry.Register("hakata", {}) precedes GlobalShortcuts.CreateSession on the exact same channel
        var happyChannel = new FakePortalDbusChannel();
        var channelFactoryCount = 0;
        await using (var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
            _ =>
            {
                channelFactoryCount++;
                return Task.FromResult<IXdgPortalDbusChannel?>(happyChannel);
            },
            isLinuxOverride: true))
        await using (var client = new XdgPortalGlobalShortcutsClient(transport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(binding, ct: ct));
            Assert.Equal(1, channelFactoryCount);
            Assert.Single(happyChannel.RegistryRegisterCalls);

            var reg = happyChannel.RegistryRegisterCalls[0];
            Assert.Equal(XdgPortalGlobalShortcutsClient.PortalBusName, reg.Destination);
            Assert.Equal(XdgPortalGlobalShortcutsClient.PortalObjectPath, reg.Path);
            Assert.Equal(XdgPortalGlobalShortcutsClient.PortalRegistryInterface, reg.Interface);
            Assert.Equal("Register", reg.Member);
            Assert.Equal("sa{sv}", reg.Signature);
            Assert.Equal(LinuxDesktopMetadata.AppId, reg.AppId);
            Assert.Empty(reg.Options);

            Assert.True(happyChannel.CallSequence.Count >= 2);
            Assert.Equal("Registry.Register", happyChannel.CallSequence[0].Step);
            Assert.Equal("GlobalShortcuts.CreateSession", happyChannel.CallSequence[1].Step);
            Assert.Same(happyChannel.ConnectionIdentity, happyChannel.CallSequence[0].ConnectionIdentity);
            Assert.Same(happyChannel.ConnectionIdentity, happyChannel.CallSequence[1].ConnectionIdentity);

            // Second CreateSession on same connection does not redundantly re-register
            var session2 = await transport.CreateSessionAsync("req_2", "sess_2", ct);
            Assert.NotNull(session2);
            Assert.Single(happyChannel.RegistryRegisterCalls);
        }

        // 2. Graceful fallback on UnknownMethod / UnknownInterface (xdg-desktop-portal < 1.20) and AlreadyRegistered
        foreach (var (errorName, errorMsg) in new[]
        {
            ("org.freedesktop.DBus.Error.UnknownMethod", "Method not found"),
            ("org.freedesktop.DBus.Error.UnknownInterface", "Interface not found"),
            ("org.freedesktop.portal.Error.Failed", "App ID already registered"),
        })
        {
            var fallbackChannel = new FakePortalDbusChannel
            {
                RegistryRegisterException = new DBusErrorReplyException(errorName, errorMsg),
            };
            await using var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
                _ => Task.FromResult<IXdgPortalDbusChannel?>(fallbackChannel),
                isLinuxOverride: true);
            await using var client = new XdgPortalGlobalShortcutsClient(transport, _ => { });

            Assert.True(await client.EnsureRegisteredAsync(binding, ct: ct));
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Null(client.RegistrationError);
            Assert.Equal("Registry.Register", fallbackChannel.CallSequence[0].Step);
            Assert.Equal("GlobalShortcuts.CreateSession", fallbackChannel.CallSequence[1].Step);
        }

        // 3. NotAllowed from Registry.Register classifies as MissingDesktopIntegration with null RegistrationError
        var notAllowedChannel = new FakePortalDbusChannel
        {
            RegistryRegisterException = new DBusErrorReplyException("org.freedesktop.portal.Error.NotAllowed", "App ID not found"),
        };
        await using (var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
            _ => Task.FromResult<IXdgPortalDbusChannel?>(notAllowedChannel),
            isLinuxOverride: true))
        await using (var client = new XdgPortalGlobalShortcutsClient(transport, _ => { }))
        {
            Assert.False(await client.EnsureRegisteredAsync(binding, ct: ct));
            Assert.Equal(PortalRegistrationFailureKind.MissingDesktopIntegration, client.FailureKind);
            Assert.Null(client.RegistrationError);
            Assert.Single(notAllowedChannel.CallSequence);
            Assert.Equal("Registry.Register", notAllowedChannel.CallSequence[0].Step);
        }
    }

    // ---- R2: Explicit One-Click Desktop Integration & Silent Refresh ----

    [Fact]
    public void LinuxDesktopIntegration_Lifecycle_RespectsExplicitInstallRefreshAndUnmanagedEntries()
    {
        WithTempXdgDataHome(dataHome =>
        {
            var appImagePath = Path.Combine(dataHome, "AppImages", "Hakata 1.2 %Test.AppImage");
            var appDirPath = "/tmp/.mount_HakataXYZ";
            var innerBinPath = Path.Combine(appDirPath, "usr", "bin", "hakata");
            var integration = CreateTempDesktopIntegration(
                dataHome,
                processPath: innerBinPath,
                appImage: appImagePath,
                appDir: appDirPath,
                isLinux: true,
                fileExists: p => string.Equals(p, appImagePath, StringComparison.Ordinal));

            // 1. Startup / RefreshManagedExecIfOutdated never creates .desktop when missing
            var initialStatus = integration.GetStatus();
            Assert.False(initialStatus.DesktopFileExists);
            Assert.False(initialStatus.IsInstalled);
            Assert.False(integration.RefreshManagedExecIfOutdated());
            Assert.False(File.Exists(initialStatus.DesktopFilePath));
            Assert.False(File.Exists(initialStatus.IconFilePath));

            // 2. Install writes hakata.desktop (with escaped $APPIMAGE Exec) and hakata.png
            var installResult = integration.Install();
            Assert.True(installResult.Success, installResult.ErrorMessage);
            Assert.True(installResult.Status.IsInstalled);
            Assert.True(installResult.Status.IsManagedByHakata);
            Assert.True(installResult.Status.IconExists);
            Assert.False(installResult.Status.NeedsExecRefresh);

            var expectedEscapedAppImage = LinuxDesktopIntegration.FormatDesktopExec(appImagePath);
            Assert.StartsWith("\"", expectedEscapedAppImage, StringComparison.Ordinal);
            Assert.Contains("%%Test", expectedEscapedAppImage, StringComparison.Ordinal);
            Assert.Equal(expectedEscapedAppImage, installResult.Status.ExpectedExec);

            var desktopText = File.ReadAllText(installResult.Status.DesktopFilePath);
            Assert.Contains("Type=Application", desktopText, StringComparison.Ordinal);
            Assert.Contains("StartupWMClass=hakata", desktopText, StringComparison.Ordinal);
            Assert.Contains("Icon=hakata", desktopText, StringComparison.Ordinal);
            Assert.Contains("X-Hakata-Managed=true", desktopText, StringComparison.Ordinal);
            Assert.Contains($"Exec={expectedEscapedAppImage}", desktopText, StringComparison.Ordinal);

            var iconBytes = File.ReadAllBytes(installResult.Status.IconFilePath);
            Assert.True(iconBytes.Length > 8);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, iconBytes[..4]);

            // 3. RefreshManagedExecIfOutdated silently updates Exec= (and restores missing icon) when moved/updated
            var movedBinary = Path.Combine(dataHome, "opt", "Hakata Next", "hakata");
            var movedIntegration = CreateTempDesktopIntegration(
                dataHome,
                processPath: movedBinary,
                appImage: null,
                appDir: null,
                isLinux: true);

            File.Delete(installResult.Status.IconFilePath);
            Assert.True(movedIntegration.GetStatus().NeedsExecRefresh);
            Assert.True(movedIntegration.RefreshManagedExecIfOutdated());

            var refreshedStatus = movedIntegration.GetStatus();
            Assert.False(refreshedStatus.NeedsExecRefresh);
            Assert.True(refreshedStatus.IconExists);
            Assert.Equal(LinuxDesktopIntegration.FormatDesktopExec(movedBinary), refreshedStatus.CurrentExec);

            // 4. Remove deletes managed .desktop + icon
            var removeResult = movedIntegration.Remove();
            Assert.True(removeResult.Success, removeResult.ErrorMessage);
            Assert.False(File.Exists(refreshedStatus.DesktopFilePath));
            Assert.False(File.Exists(refreshedStatus.IconFilePath));

            // 5. Unmanaged .desktop (including X-Hakata-Managed=true outside [Desktop Entry]) is never modified, overwritten, or deleted
            Directory.CreateDirectory(Path.GetDirectoryName(refreshedStatus.DesktopFilePath)!);
            const string unmanagedContent = """
                [Desktop Entry]
                Type=Application
                Name=Hakata Custom
                Exec=/usr/local/bin/hakata-custom

                [Desktop Action Quick]
                Name=Quick Translate
                X-Hakata-Managed=true
                """;
            File.WriteAllText(refreshedStatus.DesktopFilePath, unmanagedContent);

            var unmanagedStatus = movedIntegration.GetStatus();
            Assert.True(unmanagedStatus.DesktopFileExists);
            Assert.False(unmanagedStatus.IsManagedByHakata);
            Assert.False(movedIntegration.RefreshManagedExecIfOutdated());
            Assert.False(movedIntegration.Install().Success);
            Assert.False(movedIntegration.Remove().Success);
            Assert.Equal(unmanagedContent, File.ReadAllText(refreshedStatus.DesktopFilePath));
        });
    }

    [Fact]
    public void LinuxDesktopIntegration_StaticPathResolution_RespectsXdgDataHomeAndAppImage()
    {
        var xdgPath = LinuxDesktopIntegration.GetDataHome(
            getEnv: k => k == "XDG_DATA_HOME" ? "/custom/data/home" : null,
            getHomeDir: () => "/home/ignored");
        Assert.Equal("/custom/data/home", xdgPath);

        var fallbackPath = LinuxDesktopIntegration.GetDataHome(
            getEnv: _ => null,
            getHomeDir: () => "/home/tester");
        Assert.Equal(Path.Combine("/home/tester", ".local", "share"), fallbackPath);

        var resolvedProcess = LinuxDesktopIntegration.ResolveTargetExecutablePath(
            processPath: "/usr/bin/hakata",
            appImageEnv: null,
            appDirEnv: null,
            isLinux: true,
            fileExists: _ => true);
        Assert.Equal("/usr/bin/hakata", resolvedProcess);
    }

    // ---- R3: Honest Error Classification & MainWindow Banner Suppression ----

    [AvaloniaFact]
    public async Task GlobalHotkeyService_And_MainWindow_DistinguishMissingDesktopIntegrationFromGenuineConflict()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows MainWindow attaches hotkeys only to a native window, which headless tests do not have.");
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));

        // 1. Client-level check: RegistrationError is null BEFORE RegistrationStatusChanged fires on NotAllowed
        var notAllowedChannel = new FakePortalDbusChannel
        {
            CreateSessionException = new DBusErrorReplyException("org.freedesktop.portal.Error.NotAllowed", "Missing desktop entry"),
        };
        await using (var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
            _ => Task.FromResult<IXdgPortalDbusChannel?>(notAllowedChannel),
            isLinuxOverride: true))
        await using (var client = new XdgPortalGlobalShortcutsClient(transport, _ => { }))
        {
            PortalRegistrationFailureKind? observedKindInEvent = null;
            string? observedErrorInEvent = "sentinel";
            client.RegistrationStatusChanged += err =>
            {
                observedKindInEvent = client.FailureKind;
                observedErrorInEvent = client.RegistrationError;
                Assert.Null(err);
            };

            Assert.False(await client.EnsureRegisteredAsync(binding, ct: ct));
            Assert.Equal(PortalRegistrationFailureKind.MissingDesktopIntegration, observedKindInEvent);
            Assert.Null(observedErrorInEvent);
            Assert.Null(client.RegistrationError);
        }

        // 2. MainWindow suppresses false red startup banner when desktop integration is missing
        await WithTempHomeAsync(async homeDir =>
        {
            await WithTempXdgDataHome(async dataHome =>
            {
                var integration = CreateTempDesktopIntegration(dataHome);
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    OnboardingCompleted = true,
                    GlobalHotkeyEnabled = true,
                    GlobalHotkey = "Ctrl+Alt+T",
                };
                var settingsService = new SettingsService(settings);

                var missingChannel = new FakePortalDbusChannel
                {
                    CreateSessionException = new DBusErrorReplyException("org.freedesktop.portal.Error.NotAllowed", "No desktop file"),
                };
                var missingStatusFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                using var missingHotkeyService = new GlobalHotkeyService(
                    settingsService,
                    isNativeWaylandOverride: () => true,
                    createWaylandDataControl: CreateDummyWaylandDataControl,
                    createPortalClient: () => new XdgPortalGlobalShortcutsClient(
                        new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
                            _ => Task.FromResult<IXdgPortalDbusChannel?>(missingChannel),
                            isLinuxOverride: true),
                        _ => { },
                        () => integration.GetStatus().IsInstalled),
                    desktopIntegration: integration);

                missingHotkeyService.RegistrationStatusChanged += err =>
                {
                    Assert.Null(err);
                    Assert.Null(missingHotkeyService.RegistrationError);
                    missingStatusFired.TrySetResult();
                };

                using var http = new HttpClient();
                var mainMissing = new MainWindow(
                    settingsService,
                    NewTranslateVm(settings, homeDir, http),
                    () => throw new NotSupportedException(),
                    hotkeyService: missingHotkeyService);
                mainMissing.Show();
                Pump(6);
                try
                {
                    await missingStatusFired.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Pump(4);

                    Assert.True(missingHotkeyService.IsWaylandDesktopIntegrationMissing);
                    Assert.Null(missingHotkeyService.RegistrationError);
                    Assert.False(mainMissing.ViewModel.IsError);
                    Assert.Null(mainMissing.ActiveHotkeyError);
                    Assert.Equal("", mainMissing.ViewModel.Status);
                }
                finally
                {
                    mainMissing.ForceClose();
                }

                // 3. Genuine conflict when desktop integration IS installed sets RegistrationError & MainWindow error banner
                Assert.True(integration.Install().Success);
                var conflictChannel = new FakePortalDbusChannel
                {
                    BindShortcutsResponse = 2,
                };
                var conflictStatusTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

                using var conflictHotkeyService = new GlobalHotkeyService(
                    settingsService,
                    isNativeWaylandOverride: () => true,
                    createWaylandDataControl: CreateDummyWaylandDataControl,
                    createPortalClient: () => new XdgPortalGlobalShortcutsClient(
                        new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
                            _ => Task.FromResult<IXdgPortalDbusChannel?>(conflictChannel),
                            isLinuxOverride: true),
                        _ => { },
                        () => integration.GetStatus().IsInstalled),
                    desktopIntegration: integration);

                conflictHotkeyService.RegistrationStatusChanged += err =>
                {
                    if (!string.IsNullOrEmpty(err))
                        conflictStatusTcs.TrySetResult(err);
                };

                var mainConflict = new MainWindow(
                    settingsService,
                    NewTranslateVm(settings, homeDir, http),
                    () => throw new NotSupportedException(),
                    hotkeyService: conflictHotkeyService);
                mainConflict.Show();
                Pump(6);
                try
                {
                    var expectedErr = Loc.T("Services_Hotkey_RegisterFailed", binding!.Canonical);
                    var observedErr = await conflictStatusTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Pump(4);

                    Assert.Equal(expectedErr, observedErr);
                    Assert.False(conflictHotkeyService.IsWaylandDesktopIntegrationMissing);
                    Assert.Equal(PortalRegistrationFailureKind.ShortcutConflictOrFailed, conflictHotkeyService.WaylandPortalFailureKind);
                    Assert.Equal(expectedErr, mainConflict.ViewModel.Status);
                    Assert.Equal(expectedErr, mainConflict.ActiveHotkeyError);
                    Assert.True(mainConflict.ViewModel.IsError);
                }
                finally
                {
                    mainConflict.ForceClose();
                }
            });
        });
    }

    // ---- R2 + R3 UI/ViewModels: Settings & Onboarding Integration ----

    [AvaloniaFact]
    public async Task SettingsAndOnboardingViewModels_InstallAndRemoveDesktopIntegration_WirePortalAndNotices()
    {
        var ct = TestContext.Current.CancellationToken;

        await WithTempXdgDataHome(async dataHome =>
        {
            var integration = CreateTempDesktopIntegration(dataHome);
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                OnboardingCompleted = false,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
            };
            var settingsService = new SettingsService(settings);
            var channel = new FakePortalDbusChannel();

            using var hotkeyService = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(
                    new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
                        _ => Task.FromResult<IXdgPortalDbusChannel?>(channel),
                        isLinuxOverride: true),
                    _ => { },
                    () => integration.GetStatus().IsInstalled),
                desktopIntegration: integration);

            using var http = new HttpClient();

            // 1. OnboardingViewModel (NeedsOnboarding == true, Wayland with GlobalShortcutsSupported == true & false)
            using (var onboardingVmNoPortal = new OnboardingViewModel(
                settingsService,
                http,
                getCapabilities: () => CreateWaylandCapabilities(globalShortcutsSupported: false),
                hotkeyService: hotkeyService,
                desktopIntegration: integration))
            {
                Assert.True(onboardingVmNoPortal.ShowWaylandDesktopIntegration);
                Assert.Contains("hakata --quick-translate", onboardingVmNoPortal.DesktopIntegrationNoticeText, StringComparison.Ordinal);
            }

            using var onboardingVm = new OnboardingViewModel(
                settingsService,
                http,
                getCapabilities: () => CreateWaylandCapabilities(globalShortcutsSupported: true),
                hotkeyService: hotkeyService,
                desktopIntegration: integration);

            Assert.True(settings.NeedsOnboarding);
            Assert.True(onboardingVm.ShowWaylandDesktopIntegration);
            Assert.True(onboardingVm.CanInstallDesktopIntegration);
            Assert.False(onboardingVm.IsDesktopIntegrationInstalled);
            Assert.Contains("hakata --quick-translate", onboardingVm.DesktopIntegrationNoticeText, StringComparison.Ordinal);

            await onboardingVm.InstallDesktopIntegrationCommand.ExecuteAsync(null);

            Assert.True(onboardingVm.IsDesktopIntegrationInstalled);
            Assert.False(onboardingVm.ShowWaylandDesktopIntegration);
            Assert.Equal("", onboardingVm.DesktopIntegrationError);
            Assert.True(File.Exists(integration.GetStatus().DesktopFilePath));
            Assert.True(File.Exists(integration.GetStatus().IconFilePath));
            Assert.Single(channel.RegistryRegisterCalls);
            Assert.Equal("Registry.Register", channel.CallSequence[0].Step);
            Assert.Contains(channel.CallSequence, c => c.Step == "GlobalShortcuts.BindShortcuts");

            // 2. SettingsViewModel: notice + Remove + Install without marking Settings dirty
            using var settingsVm = new SettingsViewModel(
                settingsService,
                http,
                hotkeyService: hotkeyService,
                getCapabilities: () => CreateWaylandCapabilities(globalShortcutsSupported: true),
                desktopIntegration: integration);

            Assert.True(settingsVm.ShowWaylandDesktopIntegration);
            Assert.True(settingsVm.IsDesktopIntegrationInstalled);
            Assert.True(settingsVm.CanRemoveDesktopIntegration);
            Assert.False(settingsVm.IsDirty);

            await settingsVm.RemoveDesktopIntegrationCommand.ExecuteAsync(null);

            Assert.False(settingsVm.IsDirty);
            Assert.False(settingsVm.IsDesktopIntegrationInstalled);
            Assert.True(settingsVm.CanInstallDesktopIntegration);
            Assert.False(settingsVm.CanRemoveDesktopIntegration);
            Assert.Contains("hakata --quick-translate", settingsVm.DesktopIntegrationNoticeText, StringComparison.Ordinal);
            Assert.False(File.Exists(integration.GetStatus().DesktopFilePath));
            Assert.False(File.Exists(integration.GetStatus().IconFilePath));

            await settingsVm.InstallDesktopIntegrationCommand.ExecuteAsync(null);

            Assert.False(settingsVm.IsDirty);
            Assert.True(settingsVm.IsDesktopIntegrationInstalled);
            Assert.True(settingsVm.CanRemoveDesktopIntegration);
            Assert.Equal("", settingsVm.DesktopIntegrationError);
            Assert.Equal(2, channel.RegistryRegisterCalls.Count);
            Assert.Equal(2, channel.BindPreferredTriggers.Count);
        });
    }

    // ---- R4: Linux Wayland Hotkey Rebinding & Non-Latin Recording Regressions ----

    sealed class RecordingShortcutsTransport : IXdgGlobalShortcutsTransport
    {
        int sessionCounter;
        readonly HashSet<string> boundSessionHandles = new(StringComparer.Ordinal);

        public uint PortalVersion { get; set; } = 1;
        public bool LastBindIncludedShortcutsMetadata { get; set; } = true;
        public Func<ObjectPath, (uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)>? OnListShortcuts { get; set; }
        public Func<ObjectPath, string, (uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)>? OnBindShortcuts { get; set; }
        public bool ConfigureShortcutsResult { get; set; } = true;
        public int CreateSessionCount { get; private set; }
        public int CloseSessionCount { get; private set; }
        public int ListShortcutsCount { get; private set; }
        public int BindShortcutsCount { get; private set; }
        public List<IReadOnlyList<PortalShortcutInfo>> BoundRequests { get; } = [];
        public int ConfigureShortcutsCount { get; private set; }
        public bool SawDuplicateBindOnSameSession { get; private set; }

        public event Action<ObjectPath, string>? ShortcutDeactivated
        {
            add { }
            remove { }
        }

        public event Action<ObjectPath, string, string?>? ShortcutActivated
        {
            add { }
            remove { }
        }
        public event Action<ObjectPath, IReadOnlyList<PortalShortcutInfo>>? ShortcutsChanged;

        public Task<bool> ProbeAvailabilityAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct = default)
        {
            CreateSessionCount++;
            var path = new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{++sessionCounter}");
            return Task.FromResult<ObjectPath?>(path);
        }

        public Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> ListShortcutsAsync(
            ObjectPath sessionHandle,
            string handleToken,
            CancellationToken ct = default)
        {
            ListShortcutsCount++;
            if (OnListShortcuts is not null)
                return Task.FromResult(OnListShortcuts(sessionHandle));
            return Task.FromResult<(uint, IReadOnlyList<PortalShortcutInfo>)>((0u, []));
        }

        public Task<(uint Response, IReadOnlyList<PortalShortcutInfo> Shortcuts)> BindShortcutsAsync(
            ObjectPath sessionHandle,
            IReadOnlyList<PortalShortcutInfo> shortcuts,
            string parentWindow,
            string handleToken,
            CancellationToken ct = default)
        {
            BindShortcutsCount++;
            BoundRequests.Add(shortcuts);
            if (!boundSessionHandles.Add(sessionHandle.ToString()))
            {
                SawDuplicateBindOnSameSession = true;
                // Mirrors xdg-desktop-portal-gnome: "Session already has bound shortcuts" -> Response 2
                return Task.FromResult<(uint, IReadOnlyList<PortalShortcutInfo>)>((2u, []));
            }

            if (OnBindShortcuts is not null)
                return Task.FromResult(OnBindShortcuts(sessionHandle, shortcuts[0].TriggerDescription!));

            return Task.FromResult((0u, shortcuts));
        }

        public Task<bool> ConfigureShortcutsAsync(ObjectPath sessionHandle, string parentWindow, CancellationToken ct = default)
        {
            ConfigureShortcutsCount++;
            return Task.FromResult(ConfigureShortcutsResult);
        }

        public Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct = default)
        {
            CloseSessionCount++;
            return Task.CompletedTask;
        }

        public void RaiseShortcutsChanged(ObjectPath sessionHandle, IReadOnlyList<PortalShortcutInfo> shortcuts) =>
            ShortcutsChanged?.Invoke(sessionHandle, shortcuts);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class FakeGnomeRebinder : ILinuxGnomeGlobalShortcutsRebinder
    {
        public string? StoredGVariant { get; set; }
        public int UpdateCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public string? LastGtkAccelerator { get; private set; }

        public Task<string?> TryUpdateExistingShortcutAsync(
            string appId,
            string shortcutId,
            string gtkAccelerator,
            CancellationToken ct)
        {
            UpdateCalls++;
            LastGtkAccelerator = gtkAccelerator;
            if (StoredGVariant is null)
                return Task.FromResult<string?>(null);

            if (!XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.TryRewriteShortcutsGVariant(
                StoredGVariant, shortcutId, gtkAccelerator, out var updated))
            {
                return Task.FromResult<string?>(null);
            }

            var original = StoredGVariant;
            StoredGVariant = updated;
            return Task.FromResult<string?>(original);
        }

        public Task TryRestoreShortcutsAsync(string appId, string originalGVariant, CancellationToken ct)
        {
            RestoreCalls++;
            StoredGVariant = originalGVariant;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_ForceRebindSameKey_ClosesSessionBeforeBindShortcuts()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Shift+X", out var binding, out _));

        var transport = new RecordingShortcutsTransport();
        await using var client = new XdgPortalGlobalShortcutsClient(transport, _ => { });

        Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
        Assert.Equal(1, transport.CreateSessionCount);
        Assert.Equal(1, transport.BindShortcutsCount);

        // Rebinding with forceRebind=true and the SAME canonical key must close the old session first
        // instead of calling BindShortcuts twice on one session ("Session already has bound shortcuts").
        Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: true, ct: ct));
        Assert.False(transport.SawDuplicateBindOnSameSession);
        Assert.Equal(1, transport.CloseSessionCount);
        Assert.Equal(2, transport.CreateSessionCount);
        Assert.Equal(2, transport.BindShortcutsCount);
        Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
        Assert.Null(client.RegistrationError);
    }

    [Fact]
    public async Task DbusTransport_ForceRegisterAfterFailedRegistry_ReconnectsFreshChannel()
    {
        var ct = TestContext.Current.CancellationToken;
        var failedChannel = new FakePortalDbusChannel
        {
            RegistryRegisterException = new DBusErrorReplyException("org.freedesktop.portal.Error.NotAllowed", "No desktop file yet"),
        };
        var freshChannel = new FakePortalDbusChannel();
        var createdChannels = 0;

        await using var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
            _ =>
            {
                createdChannels++;
                return Task.FromResult<IXdgPortalDbusChannel?>(createdChannels == 1 ? failedChannel : freshChannel);
            },
            isLinuxOverride: true);

        await Assert.ThrowsAsync<DBusErrorReplyException>(() => transport.EnsureAppRegisteredAsync(force: false, ct));
        Assert.Equal(1, createdChannels);
        Assert.Single(failedChannel.RegistryRegisterCalls);

        // After user installs hakata.desktop, force=true must dispose the stale channel and register on a fresh one.
        await transport.EnsureAppRegisteredAsync(force: true, ct);
        Assert.Equal(2, createdChannels);
        Assert.Single(freshChannel.RegistryRegisterCalls);
    }

    [Fact]
    public void XdgPortalGlobalShortcutsClient_TriggerFormattingParsingAndGVariantRewriting_CoverFormatsAndEdgeCases()
    {
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Shift+X", out var ctrlShiftX, out _));
        Assert.Equal("<Control><Shift>x", XdgPortalGlobalShortcutsClient.TryFormatGtkAccelerator(ctrlShiftX));

        Assert.True(GlobalHotkeyParser.TryParse("Win+Alt+Space", out var winAltSpace, out _));
        Assert.Equal("<Alt><Super>space", XdgPortalGlobalShortcutsClient.TryFormatGtkAccelerator(winAltSpace));

        foreach (var (triggerDesc, expectedCanonical) in new[]
        {
            ("Press <Control><Alt>x", "Ctrl+Alt+X"),
            ("Press <Shift><Control>x", "Ctrl+Shift+X"),
            ("Нажмите <Primary><Alt>space", "Ctrl+Alt+Space"),
            ("<Super><Shift>Return", "Shift+Win+Enter"),
            ("<Mod1><Control>Page_Up", "Ctrl+Alt+PageUp"),
            ("Press <Control><Alt>x or <Super>y", "Ctrl+Alt+X"),
            ("Ctrl+Alt+X", "Ctrl+Alt+X"),
            ("CTRL+SHIFT+x", "Ctrl+Shift+X"),
            ("LOGO+F9", "Win+F9"),
            ("CTRL+Prior", "Ctrl+PageUp"),
            ("CTRL+period", "Ctrl+."),
            ("Ctrl+Alt+PgDown", "Ctrl+Alt+PageDown"),
            ("Ctrl+Shift+Backtab", "Ctrl+Shift+Tab"),
            ("Ctrl+Alt+X, Ctrl+Shift+Y", "Ctrl+Alt+X"),
            ("Press Ctrl+Alt+X", "Ctrl+Alt+X"),
            ("Ctrl+Alt+,", "Ctrl+Alt+,"),
            ("Ctrl+Alt+,, Ctrl+Shift+X", "Ctrl+Alt+,"),
        })
        {
            Assert.True(
                XdgPortalGlobalShortcutsClient.TryParseTriggerDescription(triggerDesc, out var parsed),
                $"Failed to parse trigger description '{triggerDesc}'");
            Assert.Equal(expectedCanonical, parsed!.Canonical);
        }

        Assert.True(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.IsGnomeDesktopEnvironment(
            k => k == "XDG_CURRENT_DESKTOP" ? "ubuntu:GNOME" : null));
        Assert.True(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.IsGnomeDesktopEnvironment(
            k => k == "XDG_SESSION_DESKTOP" ? "gnome" : null));
        Assert.False(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.IsGnomeDesktopEnvironment(
            k => k == "XDG_CURRENT_DESKTOP" ? "KDE" : null));
        Assert.False(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.IsGnomeDesktopEnvironment(
            k => k == "XDG_CURRENT_DESKTOP" ? "Hyprland" : null));

        Assert.False(XdgPortalGlobalShortcutsClient.TryParseTriggerDescription("", out _));
        Assert.False(XdgPortalGlobalShortcutsClient.TryParseTriggerDescription("Unassigned", out _));
        Assert.False(XdgPortalGlobalShortcutsClient.TryParseTriggerDescription("Press <UnknownMod>x", out _));

        // GVariant rewriting: single entry
        const string singleGnome = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]";
        Assert.True(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.TryRewriteShortcutsGVariant(
            singleGnome, "quick_translate", "<Control><Shift>x", out var updatedSingle));
        Assert.Equal(
            "[('quick_translate', {'shortcuts': <['<Control><Shift>x']>, 'description': <'Quick translate'>})]",
            updatedSingle);

        // GVariant rewriting: empty typed array <@as []> and escaped quotes in description
        const string clearedGnome = "[('other', {'shortcuts': <['<Super>a']>, 'description': <'It\\'s other'>}), ('quick_translate', {'description': <'Quick\\'s translate'>, 'shortcuts': <@as []>})]";
        Assert.True(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.TryRewriteShortcutsGVariant(
            clearedGnome, "quick_translate", "<Control><Shift>x", out var updatedCleared));
        Assert.Contains("('other', {'shortcuts': <['<Super>a']>, 'description': <'It\\'s other'>})", updatedCleared, StringComparison.Ordinal);
        Assert.Contains("'shortcuts': <['<Control><Shift>x']>", updatedCleared, StringComparison.Ordinal);

        // GVariant rewriting: missing 'shortcuts' key inside existing entry dict inserts it
        const string noKeyGnome = "[('quick_translate', {'description': <'Quick translate'>})]";
        Assert.True(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.TryRewriteShortcutsGVariant(
            noKeyGnome, "quick_translate", "<Control><Shift>x", out var updatedNoKey));
        Assert.Equal(
            "[('quick_translate', {'description': <'Quick translate'>, 'shortcuts': <['<Control><Shift>x']>})]",
            updatedNoKey);

        // GVariant rewriting: missing shortcut_id returns false (never bypasses first-time GNOME consent)
        Assert.False(XdgPortalGlobalShortcutsClient.GnomeGSettingsGlobalShortcutsRebinder.TryRewriteShortcutsGVariant(
            "@a(sa{sv}) []", "quick_translate", "<Control><Shift>x", out _));
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_RebindPersistedDesktopShortcut_HandlesGnomeRollbackPortalV2AndV1Fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+X", out var oldBinding, out _));
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Shift+X", out var newBinding, out _));

        // 1. GNOME v1: BindShortcuts returns stale persisted trigger from GSettings; rebinder updates GSettings and fresh session binds new key.
        var gnomeRebinder = new FakeGnomeRebinder
        {
            StoredGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]",
        };
        var gnomeTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) =>
            {
                var trig = gnomeRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal)
                    ? "Press <Shift><Control>x"
                    : "Press <Control><Alt>x";
                return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(gnomeTransport, _ => { }, null, gnomeRebinder))
        {
            Assert.True(await client.EnsureRegisteredAsync(oldBinding, forceRebind: false, ct: ct));
            Assert.Equal("Ctrl+Alt+X", client.ActiveTriggerCanonical);

            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.False(gnomeTransport.SawDuplicateBindOnSameSession);
            Assert.Equal(1, gnomeRebinder.UpdateCalls);
            Assert.Equal(0, gnomeRebinder.RestoreCalls);
            Assert.Equal("<Control><Shift>x", gnomeRebinder.LastGtkAccelerator);
            Assert.Equal("Ctrl+Shift+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Null(client.RegistrationError);
        }

        // 2. GNOME v1 rollback: if BindShortcuts fails after updating GSettings, original GVariant is restored cleanly.
        const string initialGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]";
        var rollbackRebinder = new FakeGnomeRebinder { StoredGVariant = initialGVariant };
        var bindAttempt = 0;
        var rollbackTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) =>
            {
                bindAttempt++;
                if (bindAttempt == 2)
                    return (2u, []);
                return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>x")]);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(rollbackTransport, _ => { }, null, rollbackRebinder))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, rollbackRebinder.UpdateCalls);
            Assert.Equal(1, rollbackRebinder.RestoreCalls);
            Assert.Equal(initialGVariant, rollbackRebinder.StoredGVariant);
            Assert.True(client.IsBound);
            Assert.Equal("Ctrl+Alt+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.DesktopKeptExistingShortcut, client.FailureKind);
            Assert.Equal(Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", "Ctrl+Alt+X", "Ctrl+Shift+X"), client.RegistrationError);
        }

        // 3. Portal v2 (e.g. KDE Plasma 6.3+ / COSMIC / GNOME 51+): opens native ConfigureShortcuts dialog.
        var v2Transport = new RecordingShortcutsTransport
        {
            PortalVersion = 2,
            OnBindShortcuts = (_, _) => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Ctrl+Alt+X")]),
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(v2Transport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, v2Transport.ConfigureShortcutsCount);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Null(client.RegistrationError);
        }

        // 4. Non-GNOME Portal v1 (no ConfigureShortcuts, no GSettings): keeps session bound and reports DesktopKeptExistingShortcut honestly.
        var v1Transport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Ctrl+Alt+X")]),
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(v1Transport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(0, v1Transport.ConfigureShortcutsCount);
            Assert.True(client.IsBound);
            Assert.Equal("Ctrl+Alt+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.DesktopKeptExistingShortcut, client.FailureKind);
            Assert.Equal(Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", "Ctrl+Alt+X", "Ctrl+Shift+X"), client.RegistrationError);
        }

        // 5. GNOME cleared shortcut (explicit empty shortcuts: []) -> rebinds GSettings instead of fabricating fake trigger.
        var clearedRebinder = new FakeGnomeRebinder
        {
            StoredGVariant = "[('quick_translate', {'description': <'Quick translate'>})]",
        };
        var clearedTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            LastBindIncludedShortcutsMetadata = true,
            OnBindShortcuts = (_, _) =>
            {
                if (clearedRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal))
                    return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Shift><Control>x")]);
                return (0u, []);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(clearedTransport, _ => { }, null, clearedRebinder))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, clearedRebinder.UpdateCalls);
            Assert.Equal(0, clearedRebinder.RestoreCalls);
            Assert.Equal("Ctrl+Shift+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Null(client.RegistrationError);
        }

        // 6. GNOME unparseable existing shortcut (<Control><Alt>bracketleft) -> still triggers GSettings rebind.
        var unparseableRebinder = new FakeGnomeRebinder
        {
            StoredGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>bracketleft']>, 'description': <'Quick translate'>})]",
        };
        var unparseableTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) =>
            {
                var trig = unparseableRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal)
                    ? "Press <Shift><Control>x"
                    : "Press <Control><Alt>bracketleft";
                return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(unparseableTransport, _ => { }, null, unparseableRebinder))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, unparseableRebinder.UpdateCalls);
            Assert.Equal(0, unparseableRebinder.RestoreCalls);
            Assert.Equal("Ctrl+Shift+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
        }

        // 7. GNOME rebind rejected with empty shortcuts AND rollback bind failure -> restores GSettings and reports IsBound=false cleanly.
        const string originalForFail = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]";
        var failRollbackRebinder = new FakeGnomeRebinder { StoredGVariant = originalForFail };
        var failBindAttempt = 0;
        var failRollbackTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            LastBindIncludedShortcutsMetadata = true,
            OnBindShortcuts = (_, _) =>
            {
                failBindAttempt++;
                return failBindAttempt switch
                {
                    1 => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>x")]),
                    2 => (0u, []), // GNOME dropped accelerator on rebind -> must roll back!
                    _ => (2u, []), // Rollback session rebind also failed -> must NOT lie IsBound=true
                };
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(failRollbackTransport, _ => { }, null, failRollbackRebinder))
        {
            Assert.False(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, failRollbackRebinder.UpdateCalls);
            Assert.Equal(1, failRollbackRebinder.RestoreCalls);
            Assert.Equal(originalForFail, failRollbackRebinder.StoredGVariant);
            Assert.False(client.IsBound);
            Assert.Equal(PortalRegistrationFailureKind.ShortcutConflictOrFailed, client.FailureKind);
            Assert.Equal(Loc.T("Services_Hotkey_RegisterFailed", "Ctrl+Shift+X"), client.RegistrationError);
        }

        // 8. Portal v1 kept unparseable shortcut -> displays raw trigger instead of empty "()".
        var v1UnparseableTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>bracketleft")]),
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(v1UnparseableTransport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(PortalRegistrationFailureKind.DesktopKeptExistingShortcut, client.FailureKind);
            Assert.Equal(
                Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", "Press <Control><Alt>bracketleft", "Ctrl+Shift+X"),
                client.RegistrationError);
        }
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandTracksActualPortalTrigger_RebindsOnSaveAndSyncsShortcutsChanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Shift+X",
            };
            var settingsService = new SettingsService(settings);

            var gnomeRebinder = new FakeGnomeRebinder
            {
                StoredGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]",
            };
            var firstBindTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reboundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new RecordingShortcutsTransport
            {
                PortalVersion = 1,
                OnBindShortcuts = (_, _) =>
                {
                    var isShift = gnomeRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal);
                    var trig = isShift ? "Press <Shift><Control>x" : "Press <Control><Alt>x";
                    firstBindTcs.TrySetResult();
                    if (isShift)
                        reboundTcs.TrySetResult();
                    return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
                },
            };

            XdgPortalGlobalShortcutsClient? createdClient = null;
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);

            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () =>
                {
                    createdClient = new XdgPortalGlobalShortcutsClient(transport, _ => { }, null, gnomeRebinder);
                    return createdClient;
                });

            try
            {
                // Startup detects actual portal trigger ("Ctrl+Alt+X") and syncs settings.GlobalHotkey so Settings never lies.
                service.Attach(host);
                await firstBindTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                for (var i = 0; i < 40 && (service.ActiveWaylandHotkey != "Ctrl+Alt+X" || settings.GlobalHotkey != "Ctrl+Alt+X"); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.Equal("Ctrl+Alt+X", service.ActiveWaylandHotkey);
                Assert.Equal("Ctrl+Alt+X", settings.GlobalHotkey);
                Assert.Equal(0, gnomeRebinder.UpdateCalls);

                // Unrelated save (e.g. changing theme/language) does NOT trigger a spurious portal rebind.
                var bindsBeforeUnrelatedSave = transport.BindShortcutsCount;
                settingsService.Save();
                Pump(4);
                await Task.Delay(30, ct);
                Assert.Equal(0, gnomeRebinder.UpdateCalls);
                Assert.Equal(bindsBeforeUnrelatedSave, transport.BindShortcutsCount);

                // Changing GlobalHotkey to "Ctrl+Shift+X" and saving triggers forceRebind and rebinds GNOME!
                settings.GlobalHotkey = "Ctrl+Shift+X";
                settingsService.Save();
                for (var i = 0; i < 40 && !reboundTcs.Task.IsCompleted; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                await reboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                for (var i = 0; i < 20 && service.ActiveWaylandHotkey != "Ctrl+Shift+X"; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.Equal("Ctrl+Shift+X", service.ActiveWaylandHotkey);
                Assert.Null(service.RegistrationError);
                Assert.Equal(1, gnomeRebinder.UpdateCalls);

                // External ShortcutsChanged from desktop syncs settings.GlobalHotkey without triggering another bind loop
                var bindsBeforeSignal = transport.BindShortcutsCount;
                transport.RaiseShortcutsChanged(
                    createdClient!.SessionHandle!.Value,
                    [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>q")]);
                for (var i = 0; i < 20 && settings.GlobalHotkey != "Ctrl+Alt+Q"; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.Equal("Ctrl+Alt+Q", settings.GlobalHotkey);
                Assert.Equal("Ctrl+Alt+Q", service.ActiveWaylandHotkey);
                Assert.Equal(bindsBeforeSignal, transport.BindShortcutsCount);
            }
            finally
            {
                host.Close();
            }
        });
    }

    static GlobalHotkeyBinding ParseHotkey(string hotkey)
    {
        Assert.True(GlobalHotkeyParser.TryParse(hotkey, out var binding, out _));
        return binding!;
    }

    [Fact]
    public async Task PortalClient_BindsBothShortcutsInOneRequest_AndKeepsTheMainOneWhenTheContextOneIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        const string mainId = XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId;
        const string contextId = XdgPortalGlobalShortcutsClient.ContextShortcutId;
        var (main, context) = (ParseHotkey("Ctrl+Alt+T"), ParseHotkey("Ctrl+Alt+K"));

        var transport = new RecordingShortcutsTransport();
        await using (var client = new XdgPortalGlobalShortcutsClient(transport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, contextBinding: context, ct: ct));
            Assert.Equal([(mainId, "CTRL+ALT+t"), (contextId, "CTRL+ALT+k")],
                Assert.Single(transport.BoundRequests).Select(s => (s.Id, s.TriggerDescription!)));
            Assert.Equal(("Ctrl+Alt+T", "Ctrl+Alt+K"), (client.ActiveTriggerCanonical, client.ActiveContextTriggerCanonical));
            Assert.False(client.ContextShortcutRefused);
        }

        var refusing = new RecordingShortcutsTransport();
        refusing.OnBindShortcuts = (_, _) => refusing.BoundRequests[^1].Count == 2 ? (1u, []) : (0u, refusing.BoundRequests[^1]);
        await using (var client = new XdgPortalGlobalShortcutsClient(refusing, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, contextBinding: context, ct: ct));
            Assert.True(client.IsBound && client.ContextShortcutRefused);
            Assert.False(refusing.SawDuplicateBindOnSameSession);
            Assert.Equal("Ctrl+Alt+T", client.ActiveTriggerCanonical);
            Assert.Null(client.ActiveContextTriggerCanonical);
        }

        // the desktop remembers only the main one, so the context one still has to be asked for
        var remembering = new RecordingShortcutsTransport
        {
            OnListShortcuts = _ => (0u, [new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T")]),
        };
        await using (var client = new XdgPortalGlobalShortcutsClient(remembering, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, ct: ct));
            Assert.Equal(0, remembering.BindShortcutsCount);
        }
        await using (var client = new XdgPortalGlobalShortcutsClient(remembering, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, contextBinding: context, ct: ct));
            Assert.Equal(1, remembering.BindShortcutsCount);
        }

        // adding a context shortcut to an already-bound client without forceRebind still binds it
        var addingContext = new RecordingShortcutsTransport();
        await using (var client = new XdgPortalGlobalShortcutsClient(addingContext, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, forceRebind: false, ct: ct));
            Assert.Equal(1, addingContext.BindShortcutsCount);
            Assert.True(await client.EnsureRegisteredAsync(main, forceRebind: false, contextBinding: context, ct: ct));
            Assert.Equal(2, addingContext.BindShortcutsCount);
            Assert.Equal("Ctrl+Alt+K", client.ActiveContextTriggerCanonical);
        }
    }

    [Fact]
    public async Task PortalClient_RebindsContextShortcut_OnGnomeAndPortalV2_AndLeavesMainHealthyOnV1()
    {
        var ct = TestContext.Current.CancellationToken;
        const string mainId = XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId;
        const string contextId = XdgPortalGlobalShortcutsClient.ContextShortcutId;
        var (main, oldCtx, newCtx) = (ParseHotkey("Ctrl+Alt+T"), ParseHotkey("Ctrl+Alt+K"), ParseHotkey("Ctrl+Alt+J"));

        // 1. GNOME v1: rewrites quick_translate_context in GSettings and rebinds on a fresh session.
        var gnomeRebinder = new FakeGnomeRebinder
        {
            StoredGVariant =
                "[('quick_translate', {'shortcuts': <['<Control><Alt>t']>, 'description': <'Quick translate'>}), " +
                "('quick_translate_context', {'shortcuts': <['<Control><Alt>k']>, 'description': <'Context'>})]",
        };
        var gnomeTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) =>
            {
                var ctxTrig = gnomeRebinder.StoredGVariant!.Contains("<Control><Alt>j", StringComparison.Ordinal)
                    ? "Ctrl+Alt+J"
                    : "Ctrl+Alt+K";
                return (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", ctxTrig),
                ]);
            },
        };
        await using (var client = new XdgPortalGlobalShortcutsClient(gnomeTransport, _ => { }, null, gnomeRebinder))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, forceRebind: true, contextBinding: newCtx, ct: ct));
            Assert.Equal(1, gnomeRebinder.UpdateCalls);
            Assert.Equal("<Control><Alt>j", gnomeRebinder.LastGtkAccelerator);
            Assert.Equal(("Ctrl+Alt+T", "Ctrl+Alt+J"), (client.ActiveTriggerCanonical, client.ActiveContextTriggerCanonical));
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
        }

        // 2. Portal v2: opens native ConfigureShortcuts dialog for both a kept old trigger and a previously cleared ("") trigger.
        foreach (var existingTrigger in new[] { oldCtx.Canonical, "" })
        {
            var v2Transport = new RecordingShortcutsTransport
            {
                PortalVersion = 2,
                OnBindShortcuts = (_, _) => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", existingTrigger),
                ]),
            };
            await using var client = new XdgPortalGlobalShortcutsClient(v2Transport, _ => { });
            Assert.True(await client.EnsureRegisteredAsync(main, forceRebind: true, contextBinding: newCtx, ct: ct));
            Assert.Equal(1, v2Transport.ConfigureShortcutsCount);
            Assert.True(client.ContextRebindPendingViaDialog);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
        }

        // 3. Other v1 portal: context-only mismatch does not mark the main shortcut as DesktopKeptExistingShortcut.
        var v1Transport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnBindShortcuts = (_, _) => (0u, [
                new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                new PortalShortcutInfo(contextId, "Context", oldCtx.Canonical),
            ]),
        };
        await using (var client = new XdgPortalGlobalShortcutsClient(v1Transport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(main, forceRebind: true, contextBinding: newCtx, ct: ct));
            Assert.Equal(0, v1Transport.ConfigureShortcutsCount);
            Assert.False(client.ContextRebindPendingViaDialog);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Equal("Ctrl+Alt+K", client.ActiveContextTriggerCanonical);
        }
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandContextHotkey_BindsOnChange_AndIsTurnedOffWhenRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "",
            };
            var settingsService = new SettingsService(settings);
            var transport = new RecordingShortcutsTransport();
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                service.Attach(host);
                await WaitFor(() => service.IsWaylandHotkeyBound);
                Assert.Single(Assert.Single(transport.BoundRequests));

                settings.ContextHotkey = "Ctrl+Alt+K";
                settingsService.Save();
                await WaitFor(() => transport.BoundRequests.Count == 2);
                Assert.Equal(2, transport.BoundRequests[1].Count);

                transport.OnBindShortcuts = (_, _) =>
                    transport.BoundRequests[^1].Count == 2 ? (1u, []) : (0u, transport.BoundRequests[^1]);
                settings.ContextHotkey = "Ctrl+Alt+J";
                settingsService.Save();
                await WaitFor(() => settings.ContextHotkey == "" && service.IsWaylandHotkeyBound);
                Assert.Equal(Loc.T("Services_Hotkey_ContextRegisterFailed", "Ctrl+Alt+J"), service.RegistrationError);

                var binds = transport.BindShortcutsCount;
                settingsService.Save();
                Pump(4);
                await Task.Delay(50, ct);
                Assert.Equal(binds, transport.BindShortcutsCount);

                // the desktop agrees, but gives only the main shortcut
                transport.OnBindShortcuts = (_, _) => (0u, [transport.BoundRequests[^1][0]]);
                settings.ContextHotkey = "Ctrl+Alt+M";
                settingsService.Save();
                await WaitFor(() => settings.ContextHotkey == "" && service.IsWaylandHotkeyBound);
                Assert.Equal(Loc.T("Services_Hotkey_ContextRegisterFailed", "Ctrl+Alt+M"), service.RegistrationError);

                // the user declines the keys: KDE still answers with the shortcut and an empty trigger, GNOME with none
                foreach (var (hotkey, trigger) in new[] { ("Ctrl+Alt+N", ""), ("Ctrl+Alt+O", null) })
                {
                    transport.OnBindShortcuts = (_, _) =>
                        (0u, [transport.BoundRequests[^1][0], transport.BoundRequests[^1][1] with { TriggerDescription = trigger }]);
                    settings.ContextHotkey = hotkey;
                    settingsService.Save();
                    await WaitFor(() => service.RegistrationError == Loc.T("Services_Hotkey_WaylandNoContextKeys", hotkey));
                    Assert.Equal(hotkey, settings.ContextHotkey);
                }

                // the user assigns keys in the system settings, in a form Hakata cannot read
                transport.RaiseShortcutsChanged(
                    new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{transport.CreateSessionCount}"),
                    [transport.BoundRequests[^1][0], transport.BoundRequests[^1][1] with { TriggerDescription = "Strg+Alt+O" }]);
                await WaitFor(() => service.RegistrationError is null);
                Assert.Equal("Ctrl+Alt+O", settings.ContextHotkey);

                // if the desktop reports the same shortcut as the main one, do not corrupt settings with a duplicate
                transport.RaiseShortcutsChanged(
                    new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{transport.CreateSessionCount}"),
                    [transport.BoundRequests[^1][0], transport.BoundRequests[^1][1] with { TriggerDescription = "Ctrl+Alt+T" }]);
                Pump(4);
                Assert.Equal("Ctrl+Alt+O", settings.ContextHotkey);

                // swapping main and context shortcuts in the desktop dialog syncs both cleanly
                transport.RaiseShortcutsChanged(
                    new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{transport.CreateSessionCount}"),
                    [
                        transport.BoundRequests[^1][0] with { TriggerDescription = "Ctrl+Alt+O" },
                        transport.BoundRequests[^1][1] with { TriggerDescription = "Ctrl+Alt+T" },
                    ]);
                await WaitFor(() => settings.GlobalHotkey == "Ctrl+Alt+O" && settings.ContextHotkey == "Ctrl+Alt+T");
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandShortcutsChanged_HandlesContextRemovalAndDuplicateCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "Ctrl+Alt+J",
            };
            var settingsService = new SettingsService(settings);
            var transport = new RecordingShortcutsTransport();
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                service.Attach(host);
                await WaitFor(() => service.IsWaylandHotkeyBound && service.ActiveWaylandContextHotkey == "Ctrl+Alt+J");

                var sessionPath = new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{transport.CreateSessionCount}");

                // Case A: Desktop unassigns context shortcut (empty trigger description).
                transport.RaiseShortcutsChanged(sessionPath, [
                    transport.BoundRequests[^1][0],
                    transport.BoundRequests[^1][1] with { TriggerDescription = "" },
                ]);
                await WaitFor(() => service.RegistrationError == Loc.T("Services_Hotkey_WaylandNoContextKeys", "Ctrl+Alt+J"));
                Assert.True(service.NeedsWaylandContextRebind(settings.ContextHotkey));

                // Case B: Desktop binds context shortcut to the same key as main shortcut -> must report collision, not clear error.
                transport.RaiseShortcutsChanged(sessionPath, [
                    transport.BoundRequests[^1][0] with { TriggerDescription = "Ctrl+Alt+T" },
                    transport.BoundRequests[^1][1] with { TriggerDescription = "Ctrl+Alt+T" },
                ]);
                await WaitFor(() => service.RegistrationError == Loc.T("Services_Hotkey_WaylandDesktopKeptShortcut", "Ctrl+Alt+T", "Ctrl+Alt+J"));
                Assert.Equal("Ctrl+Alt+J", settings.ContextHotkey);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandNeedsRebindOnEmptyTrigger_AndSuspendResumePreservesContextWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "Ctrl+Alt+J",
            };
            var settingsService = new SettingsService(settings);
            var mainId = XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId;
            var contextId = XdgPortalGlobalShortcutsClient.ContextShortcutId;
            var transport = new RecordingShortcutsTransport
            {
                PortalVersion = 2,
                OnListShortcuts = _ => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", ""),
                ]),
                OnBindShortcuts = (_, _) => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", ""),
                ]),
            };
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                service.Attach(host);
                await WaitFor(() => service.IsWaylandHotkeyBound);

                // Even before any forceRebind error, an explicit empty context trigger "" must require rebind.
                Assert.Null(service.RegistrationError);
                Assert.True(service.NeedsWaylandContextRebind("Ctrl+Alt+J"));

                // Force a context rebind on Portal v2 -> sets ContextRebindPendingViaDialog = true.
                service.RequestWaylandRebind();
                service.ApplySettings();
                await WaitFor(() => transport.ConfigureShortcutsCount >= 1 && service.NeedsWaylandContextRebind("Ctrl+Alt+J"));

                // Suspend (e.g. open hotkey recorder) and Resume (press Esc without changing) must NOT lose pending rebind.
                service.SuspendHotkey();
                await WaitFor(() => !service.IsWaylandHotkeyBound);
                service.ResumeHotkey();
                await WaitFor(() => service.IsWaylandHotkeyBound);
                Assert.True(service.NeedsWaylandContextRebind("Ctrl+Alt+J"));

                // Also verify Suspend -> Resume preserves waylandContextError when keys remain unassigned on v1 portal.
                transport.PortalVersion = 1;
                service.RequestWaylandRebind();
                service.ApplySettings();
                await WaitFor(() => service.RegistrationError == Loc.T("Services_Hotkey_WaylandNoContextKeys", "Ctrl+Alt+J"));

                service.SuspendHotkey();
                await WaitFor(() => !service.IsWaylandHotkeyBound);
                service.ResumeHotkey();
                await WaitFor(() => service.IsWaylandHotkeyBound);
                await WaitFor(() => service.RegistrationError == Loc.T("Services_Hotkey_WaylandNoContextKeys", "Ctrl+Alt+J"));

                // Portal v2 with a mismatched context trigger ("Ctrl+Alt+X" vs requested "Ctrl+Alt+J"):
                // Suspend -> Resume while ContextRebindPendingViaDialog is active must NOT overwrite settings.ContextHotkey.
                transport.PortalVersion = 2;
                transport.OnListShortcuts = _ => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", "Ctrl+Alt+X"),
                ]);
                transport.OnBindShortcuts = (_, _) => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                    new PortalShortcutInfo(contextId, "Context", "Ctrl+Alt+X"),
                ]);
                service.RequestWaylandRebind();
                service.ApplySettings();
                await WaitFor(() => service.IsWaylandHotkeyBound && service.ActiveWaylandContextHotkey == "Ctrl+Alt+X");
                Assert.Equal("Ctrl+Alt+J", settings.ContextHotkey);

                service.SuspendHotkey();
                await WaitFor(() => !service.IsWaylandHotkeyBound);
                service.ResumeHotkey();
                await WaitFor(() => service.IsWaylandHotkeyBound && service.ActiveWaylandContextHotkey == "Ctrl+Alt+X");
                Assert.Equal("Ctrl+Alt+J", settings.ContextHotkey);
                Assert.True(service.NeedsWaylandContextRebind(settings.ContextHotkey));

                // A second Suspend -> Resume cycle must STILL preserve ContextRebindPendingViaDialog and not overwrite ContextHotkey.
                service.SuspendHotkey();
                await WaitFor(() => !service.IsWaylandHotkeyBound);
                service.ResumeHotkey();
                await WaitFor(() => service.IsWaylandHotkeyBound && service.ActiveWaylandContextHotkey == "Ctrl+Alt+X");
                Assert.Equal("Ctrl+Alt+J", settings.ContextHotkey);
                Assert.True(service.NeedsWaylandContextRebind(settings.ContextHotkey));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandShortcutsChanged_PreservesHyprlandNullTriggersAndInvalidParseError()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var mainId = XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId;
            var contextId = XdgPortalGlobalShortcutsClient.ContextShortcutId;

            // Case 1: Hyprland omits TriggerDescription (null) for both shortcuts -> must not raise a false missing-keys error.
            var hyprSettings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "Ctrl+Alt+J",
            };
            var hyprTransport = new RecordingShortcutsTransport
            {
                OnListShortcuts = _ => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", null),
                    new PortalShortcutInfo(contextId, "Context", null),
                ]),
                OnBindShortcuts = (_, _) => (0u, [
                    new PortalShortcutInfo(mainId, "Quick translate", null),
                    new PortalShortcutInfo(contextId, "Context", null),
                ]),
            };
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var hyprService = new GlobalHotkeyService(
                new SettingsService(hyprSettings),
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(hyprTransport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                hyprService.Attach(host);
                await WaitFor(() => hyprService.IsWaylandHotkeyBound);
                Assert.Null(hyprService.RegistrationError);

                var hyprSession = new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{hyprTransport.CreateSessionCount}");
                hyprTransport.RaiseShortcutsChanged(hyprSession, [
                    new PortalShortcutInfo(mainId, "Quick translate", null),
                    new PortalShortcutInfo(contextId, "Context", null),
                ]);
                Pump(4);
                await Task.Delay(30, ct);
                Pump(4);
                Assert.Null(hyprService.RegistrationError);

                // Case 2: Invalid ContextHotkey parse error must NOT be overwritten by WaylandNoContextKeys on ShortcutsChanged.
                var invalidSettings = new AppSettings
                {
                    PersistenceDisabled = false,
                    OnboardingCompleted = true,
                    GlobalHotkeyEnabled = true,
                    GlobalHotkey = "Ctrl+Alt+T",
                    ContextHotkey = "NotAValidShortcut",
                };
                var invalidTransport = new RecordingShortcutsTransport();
                using var invalidService = new GlobalHotkeyService(
                    new SettingsService(invalidSettings),
                    isNativeWaylandOverride: () => true,
                    createWaylandDataControl: CreateDummyWaylandDataControl,
                    createPortalClient: () => new XdgPortalGlobalShortcutsClient(invalidTransport, _ => { }));

                invalidService.Attach(host);
                await WaitFor(() => invalidService.IsWaylandHotkeyBound && !string.IsNullOrEmpty(invalidService.RegistrationError));
                var expectedParseError = invalidService.RegistrationError!;
                Assert.NotEqual(Loc.T("Services_Hotkey_WaylandNoContextKeys", "NotAValidShortcut"), expectedParseError);

                var invalidSession = new ObjectPath($"/org/freedesktop/portal/desktop/session/_1_99/sess_{invalidTransport.CreateSessionCount}");
                invalidTransport.RaiseShortcutsChanged(invalidSession, [
                    new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+T"),
                ]);
                Pump(4);
                await Task.Delay(30, ct);
                Pump(4);
                Assert.Equal(expectedParseError, invalidService.RegistrationError);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandDualDesktopKeptAndContextError_JoinsBothErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var mainId = XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId;
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "NotAValidShortcut",
            };
            var settingsService = new SettingsService(settings);
            var transport = new RecordingShortcutsTransport
            {
                PortalVersion = 1,
                OnListShortcuts = _ => (0u, [new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+X")]),
                OnBindShortcuts = (_, _) => (0u, [new PortalShortcutInfo(mainId, "Quick translate", "Ctrl+Alt+X")]),
            };
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                service.Attach(host);
                await WaitFor(() => service.IsWaylandHotkeyBound);

                // Force rebind to a new main shortcut that v1 portal refuses to change -> DesktopKeptExistingShortcut
                // while ContextHotkey is invalid -> RegistrationError must join BOTH errors.
                settings.GlobalHotkey = "Ctrl+Alt+Y";
                service.RequestWaylandRebind();
                service.ApplySettings();
                await WaitFor(() => service.WaylandPortalFailureKind == PortalRegistrationFailureKind.DesktopKeptExistingShortcut);

                Assert.NotNull(service.RegistrationError);
                Assert.Contains("Ctrl+Alt+Y", service.RegistrationError);
                Assert.Contains("\n", service.RegistrationError);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandInvalidContextHotkey_SurfacesParseError()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "NotAValidShortcut",
            };
            var settingsService = new SettingsService(settings);
            var transport = new RecordingShortcutsTransport();
            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);
            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }));

            async Task WaitFor(Func<bool> condition)
            {
                for (var i = 0; i < 300 && !condition(); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(condition());
            }

            try
            {
                service.Attach(host);
                await WaitFor(() => service.IsWaylandHotkeyBound);
                await WaitFor(() => !string.IsNullOrEmpty(service.RegistrationError));
                Assert.False(string.IsNullOrWhiteSpace(service.RegistrationError));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandReEnablingAfterDisabledStartup_RebindsPersistedShortcut()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = false,
                GlobalHotkey = "Ctrl+Alt+X",
                ContextHotkey = "", // the default on Wayland
            };
            var settingsService = new SettingsService(settings);

            var gnomeRebinder = new FakeGnomeRebinder
            {
                StoredGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>x']>, 'description': <'Quick translate'>})]",
            };
            var reboundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new RecordingShortcutsTransport
            {
                PortalVersion = 1,
                OnBindShortcuts = (_, _) =>
                {
                    var isShift = gnomeRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal);
                    var trig = isShift ? "Press <Shift><Control>x" : "Press <Control><Alt>x";
                    if (isShift)
                        reboundTcs.TrySetResult();
                    return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
                },
            };

            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);

            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }, null, gnomeRebinder));

            try
            {
                service.Attach(host);
                Pump(4);
                await Task.Delay(40, ct);
                Assert.Null(service.ActiveWaylandHotkey);
                Assert.Equal(0, transport.BindShortcutsCount);

                // User enables GlobalHotkey with a new shortcut and saves: must forceRebind even though appliedWaylandHotkey was null.
                settings.GlobalHotkey = "Ctrl+Shift+X";
                settings.GlobalHotkeyEnabled = true;
                settingsService.Save();

                for (var i = 0; i < 40 && !reboundTcs.Task.IsCompleted; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                await reboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                for (var i = 0; i < 20 && service.ActiveWaylandHotkey != "Ctrl+Shift+X"; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.Equal("Ctrl+Shift+X", service.ActiveWaylandHotkey);
                Assert.Equal(1, gnomeRebinder.UpdateCalls);
                Assert.Null(service.RegistrationError);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void QuickTranslatePage_TryFormatAvaloniaHotkey_FallsBackToPhysicalKeyForNonLatinLayouts()
    {
        // Linux Wayland/X11 Russian layout: logical Key is Key.None, PhysicalKey holds the physical key.
        Assert.True(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.None, KeyModifiers.Control | KeyModifiers.Shift, out var ctrlShiftX, PhysicalKey.X));
        Assert.Equal("Ctrl+Shift+X", ctrlShiftX);

        Assert.True(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.None, KeyModifiers.Control | KeyModifiers.Alt, out var ctrlAltF9, PhysicalKey.F9));
        Assert.Equal("Ctrl+Alt+F9", ctrlAltF9);

        Assert.True(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.None, KeyModifiers.Meta, out var winSpace, PhysicalKey.Space));
        Assert.Equal("Win+Space", winSpace);

        // Bare physical key without modifiers is still rejected.
        Assert.False(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.None, KeyModifiers.None, out _, PhysicalKey.X));

        // Unknown logical + unknown physical key is rejected.
        Assert.False(Hakata.Views.Settings.QuickTranslatePage.TryFormatAvaloniaHotkey(
            Key.None, KeyModifiers.Control, out _, PhysicalKey.None));
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_ListShortcutsUnparseableOrEmptyTrigger_DoesNotCacheRequestedCanonicalAndRebindsOnForceRebind()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Shift+X", out var newBinding, out _));

        // 1. ListShortcuts returns an unparseable TriggerDescription on forceRebind=false:
        //    must NOT cache boundCanonical = binding.Canonical, so subsequent forceRebind=false re-queries ListShortcuts.
        var unparseableTrigger = "Press <Control><Alt>bracketleft";
        var unparseableTransport = new RecordingShortcutsTransport
        {
            OnListShortcuts = _ => (0u, [new PortalShortcutInfo(
                XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId,
                "Quick translate",
                unparseableTrigger)]),
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(unparseableTransport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.True(client.IsBound);
            Assert.Null(client.ActiveTriggerCanonical);
            Assert.Equal("Press <Control><Alt>bracketleft", client.ActiveTriggerDescription);
            Assert.Equal(1, unparseableTransport.ListShortcutsCount);
            Assert.Equal(0, unparseableTransport.BindShortcutsCount);

            // Desktop updates to a parseable trigger matching binding; second call must re-query ListShortcuts instead of short-circuiting.
            unparseableTrigger = "Press <Control><Alt>t";
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Equal(2, unparseableTransport.ListShortcutsCount);
            Assert.Equal("Ctrl+Alt+T", client.ActiveTriggerCanonical);

            // Now boundCanonical matches binding.Canonical -> third call short-circuits cleanly without re-querying.
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Equal(2, unparseableTransport.ListShortcutsCount);

            // External ShortcutsChanged clearing trigger to "" must clear cached boundCanonical so next call re-queries.
            unparseableTrigger = "";
            unparseableTransport.RaiseShortcutsChanged(
                client.SessionHandle!.Value,
                [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "")]);
            Assert.Null(client.ActiveTriggerCanonical);
            Assert.Equal("", client.ActiveTriggerDescription);

            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Equal(3, unparseableTransport.ListShortcutsCount);
        }

        // 2. ListShortcuts returns empty TriggerDescription ("") on forceRebind=false vs forceRebind=true (GNOME v1):
        var gnomeRebinder = new FakeGnomeRebinder
        {
            StoredGVariant = "[('quick_translate', {'shortcuts': <@as []>, 'description': <'Quick translate'>})]",
        };
        var emptyTriggerTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnListShortcuts = _ =>
            {
                var trig = gnomeRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal)
                    ? "Press <Shift><Control>x"
                    : "";
                return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
            },
            OnBindShortcuts = (_, _) =>
            {
                var trig = gnomeRebinder.StoredGVariant!.Contains("<Control><Shift>x", StringComparison.Ordinal)
                    ? "Press <Shift><Control>x"
                    : "";
                return (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", trig)]);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(emptyTriggerTransport, _ => { }, null, gnomeRebinder))
        {
            // forceRebind=false: early-returns without popping BindShortcuts, leaves ActiveTriggerCanonical=null, does not cache binding.Canonical.
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.True(client.IsBound);
            Assert.Null(client.ActiveTriggerCanonical);
            Assert.Equal("", client.ActiveTriggerDescription);
            Assert.Equal(1, emptyTriggerTransport.ListShortcutsCount);
            Assert.Equal(0, emptyTriggerTransport.BindShortcutsCount);

            // Second forceRebind=false re-queries ListShortcuts (proving boundCanonical was not falsely set to binding.Canonical).
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Equal(2, emptyTriggerTransport.ListShortcutsCount);
            Assert.Equal(0, emptyTriggerTransport.BindShortcutsCount);

            // forceRebind=true: bypasses ListShortcuts early-return, detects empty trigger mismatch, rebinds GNOME GSettings cleanly.
            Assert.True(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, gnomeRebinder.UpdateCalls);
            Assert.Equal(0, gnomeRebinder.RestoreCalls);
            Assert.Equal("Ctrl+Shift+X", client.ActiveTriggerCanonical);
            Assert.Equal(PortalRegistrationFailureKind.None, client.FailureKind);
            Assert.Null(client.RegistrationError);
        }

        // 3. ListShortcuts & BindShortcuts return empty TriggerDescription ("") on forceRebind=true without GNOME rebinder / Portal v2:
        var v1EmptyTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            OnListShortcuts = _ => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "")]),
            OnBindShortcuts = (_, _) => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "")]),
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(v1EmptyTransport, _ => { }))
        {
            Assert.False(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.False(client.IsBound);
            Assert.Equal(PortalRegistrationFailureKind.ShortcutConflictOrFailed, client.FailureKind);
            Assert.Equal(Loc.T("Services_Hotkey_RegisterFailed", "Ctrl+Shift+X"), client.RegistrationError);
        }
    }

    [AvaloniaFact]
    public void QuickTranslatePage_RecordHotkeyButton_CancelsRecordingOnPhysicalEscape()
    {
        var page = new Hakata.Views.Settings.QuickTranslatePage();
        var host = new Window { Width = 600, Height = 400, Content = page };
        host.Show();
        Pump(4);
        try
        {
            var box = page.FindControl<TextBox>("GlobalHotkeyBox")!;
            var button = page.FindControl<Hakata.Controls.IconButton>("RecordHotkeyButton")!;
            box.Text = "Ctrl+Alt+T";

            // Start recording via RecordHotkeyButton click.
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump(4);
            Assert.True(page.IsRecordingHotkey);
            Assert.Equal("", box.Text);

            // Simulate non-Latin layout Escape while focus is on RecordHotkeyButton: logical Key is Key.None, PhysicalKey is PhysicalKey.Escape.
            button.Focus();
            Pump(2);
            var escArgs = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.None,
                PhysicalKey = PhysicalKey.Escape,
                Source = button,
            };
            button.RaiseEvent(escArgs);
            Pump(4);

            Assert.True(escArgs.Handled);
            Assert.False(page.IsRecordingHotkey);
            Assert.Equal("Ctrl+Alt+T", box.Text);
        }
        finally
        {
            host.Close();
        }
    }

    [Fact]
    public async Task XdgPortalGlobalShortcutsClient_MissingIdBindEmptyRollbackAndListMetadata_AreHandledCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Alt+T", out var binding, out _));
        Assert.True(GlobalHotkeyParser.TryParse("Ctrl+Shift+X", out var newBinding, out _));

        // 1. BindShortcuts returning non-empty shortcuts that omit QuickTranslateShortcutId on forceRebind=false
        //    must NOT falsely cache boundCanonical = binding.Canonical.
        var bindCalls = 0;
        var missingIdTransport = new RecordingShortcutsTransport
        {
            OnBindShortcuts = (_, _) =>
            {
                bindCalls++;
                return bindCalls == 1
                    ? (0u, [new PortalShortcutInfo("other_shortcut", "Other", "Ctrl+Alt+Z")])
                    : (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>t")]);
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(missingIdTransport, _ => { }))
        {
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Null(client.ActiveTriggerCanonical);
            Assert.Null(client.ActiveTriggerDescription);
            Assert.Equal(1, missingIdTransport.BindShortcutsCount);

            // Second forceRebind=false must NOT short-circuit; it must retry on a fresh session.
            Assert.True(await client.EnsureRegisteredAsync(binding, forceRebind: false, ct: ct));
            Assert.Equal(2, missingIdTransport.BindShortcutsCount);
            Assert.Equal("Ctrl+Alt+T", client.ActiveTriggerCanonical);
        }

        // 2. GNOME rollback where rollback BindShortcuts returns bindResp=0 with explicitly empty shortcuts: []
        //    must NOT falsely claim IsBound=true / DesktopKeptExistingShortcut with staleCanonical.
        const string originalGVariant = "[('quick_translate', {'shortcuts': <['<Control><Alt>t']>, 'description': <'Quick translate'>})]";
        var emptyRbRebinder = new FakeGnomeRebinder { StoredGVariant = originalGVariant };
        var emptyRbAttempt = 0;
        var emptyRbTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            LastBindIncludedShortcutsMetadata = true,
            OnBindShortcuts = (_, _) =>
            {
                emptyRbAttempt++;
                return emptyRbAttempt switch
                {
                    1 => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>t")]),
                    2 => (0u, []), // Rebind dropped accelerator -> rollback
                    _ => (0u, []), // Rollback also returned explicitly empty shortcuts -> must NOT claim bound
                };
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(emptyRbTransport, _ => { }, null, emptyRbRebinder))
        {
            Assert.False(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.Equal(1, emptyRbRebinder.UpdateCalls);
            Assert.Equal(1, emptyRbRebinder.RestoreCalls);
            Assert.Equal(originalGVariant, emptyRbRebinder.StoredGVariant);
            Assert.False(client.IsBound);
            Assert.Equal(PortalRegistrationFailureKind.ShortcutConflictOrFailed, client.FailureKind);
            Assert.Equal(Loc.T("Services_Hotkey_RegisterFailed", "Ctrl+Shift+X"), client.RegistrationError);
        }

        // 3. GNOME rollback where rollback BindShortcuts returns cleared trigger "" must also fail cleanly.
        var clearedRbRebinder = new FakeGnomeRebinder { StoredGVariant = originalGVariant };
        var clearedRbAttempt = 0;
        var clearedRbTransport = new RecordingShortcutsTransport
        {
            PortalVersion = 1,
            LastBindIncludedShortcutsMetadata = true,
            OnBindShortcuts = (_, _) =>
            {
                clearedRbAttempt++;
                return clearedRbAttempt switch
                {
                    1 => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "Press <Control><Alt>t")]),
                    2 => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "")]),
                    _ => (0u, [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "")]),
                };
            },
        };

        await using (var client = new XdgPortalGlobalShortcutsClient(clearedRbTransport, _ => { }, null, clearedRbRebinder))
        {
            Assert.False(await client.EnsureRegisteredAsync(newBinding, forceRebind: true, ct: ct));
            Assert.False(client.IsBound);
            Assert.Equal(PortalRegistrationFailureKind.ShortcutConflictOrFailed, client.FailureKind);
        }

        // 4. DbusXdgGlobalShortcutsTransport.ListShortcutsAsync must NOT overwrite LastBindIncludedShortcutsMetadata.
        var dbusChannel = new FakePortalDbusChannel
        {
            BindShortcutsResults = new Dictionary<string, VariantValue>
            {
                ["shortcuts"] = VariantValue.Array(Array.Empty<string>()),
            },
            ListShortcutsResults = new Dictionary<string, VariantValue>(),
        };

        await using (var transport = new XdgPortalGlobalShortcutsClient.DbusXdgGlobalShortcutsTransport(
            _ => Task.FromResult<IXdgPortalDbusChannel?>(dbusChannel),
            isLinuxOverride: true))
        {
            var session = await transport.CreateSessionAsync("req_1", "sess_1", ct);
            Assert.NotNull(session);

            var (bindResp, _) = await transport.BindShortcutsAsync(
                session.Value,
                [new PortalShortcutInfo(XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId, "Quick translate", "CTRL+ALT+t")],
                "",
                "req_2",
                ct);
            Assert.Equal(0u, bindResp);
            Assert.True(transport.LastBindIncludedShortcutsMetadata);

            var (listResp, _) = await transport.ListShortcutsAsync(session.Value, "req_3", ct);
            Assert.Equal(0u, listResp);
            Assert.True(transport.LastBindIncludedShortcutsMetadata);
        }
    }

    [AvaloniaFact]
    public async Task GlobalHotkeyService_WaylandStartupEmptyListTrigger_RebindsSameHotkeyViaSettingsSaveAndClearsActiveOnDisable()
    {
        var ct = TestContext.Current.CancellationToken;
        await WithTempHomeAsync(async _ =>
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = false,
                OnboardingCompleted = true,
                GlobalHotkeyEnabled = true,
                GlobalHotkey = "Ctrl+Alt+T",
                ContextHotkey = "", // the default on Wayland
                Providers =
                [
                    new ProviderConfig
                    {
                        Name = "OpenAI",
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "sk-test",
                        Model = "gpt-4o-mini",
                    },
                ],
                BasicModel = "gpt-4o-mini",
                StandardModel = "gpt-4o-mini",
                BestModel = "gpt-4o-mini",
            };
            var settingsService = new SettingsService(settings);

            var gnomeRebinder = new FakeGnomeRebinder
            {
                StoredGVariant = "[('quick_translate', {'shortcuts': <@as []>, 'description': <'Quick translate'>})]",
            };
            var firstListTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reboundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new RecordingShortcutsTransport
            {
                PortalVersion = 1,
                OnListShortcuts = _ =>
                {
                    var isBound = gnomeRebinder.StoredGVariant!.Contains("<Control><Alt>t", StringComparison.Ordinal);
                    firstListTcs.TrySetResult();
                    return (0u, [new PortalShortcutInfo(
                        XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId,
                        "Quick translate",
                        isBound ? "Press <Control><Alt>t" : "")]);
                },
                OnBindShortcuts = (_, _) =>
                {
                    var isBound = gnomeRebinder.StoredGVariant!.Contains("<Control><Alt>t", StringComparison.Ordinal);
                    if (isBound)
                        reboundTcs.TrySetResult();
                    return (0u, [new PortalShortcutInfo(
                        XdgPortalGlobalShortcutsClient.QuickTranslateShortcutId,
                        "Quick translate",
                        isBound ? "Press <Control><Alt>t" : "")]);
                },
            };

            var host = new Window { Width = 200, Height = 120 };
            host.Show();
            Pump(4);

            using var service = new GlobalHotkeyService(
                settingsService,
                isNativeWaylandOverride: () => true,
                createWaylandDataControl: CreateDummyWaylandDataControl,
                createPortalClient: () => new XdgPortalGlobalShortcutsClient(transport, _ => { }, null, gnomeRebinder));
            using var http = new HttpClient();

            try
            {
                // 1. Startup with ListShortcuts returning TriggerDescription == "":
                //    avoids startup BindShortcuts prompt, leaves ActiveWaylandHotkey == null and IsWaylandHotkeyBound == false.
                service.Attach(host);
                await firstListTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Pump(4);
                await Task.Delay(30, ct);
                Assert.Null(service.ActiveWaylandHotkey);
                Assert.False(service.IsWaylandHotkeyBound);
                Assert.Equal(0, transport.BindShortcutsCount);
                Assert.Equal(0, gnomeRebinder.UpdateCalls);

                // 2. Unrelated direct settingsService.Save() (e.g. main window language switch) does NOT force-rebind.
                settingsService.Save();
                Pump(4);
                await Task.Delay(30, ct);
                Assert.Equal(0, transport.BindShortcutsCount);
                Assert.Equal(0, gnomeRebinder.UpdateCalls);

                // 3. Saving the SAME hotkey string ("Ctrl+Alt+T") via SettingsViewModel signals RequestWaylandRebind()
                //    and rebinds GNOME cleanly!
                using (var vm = new SettingsViewModel(
                    settingsService,
                    http,
                    hotkeyService: service,
                    getCapabilities: () => CreateWaylandCapabilities(globalShortcutsSupported: true)))
                {
                    Assert.Equal("Ctrl+Alt+T", vm.GlobalHotkey);
                    vm.SaveCommand.Execute(null);
                    Assert.Equal("", vm.Error);
                }

                for (var i = 0; i < 40 && !reboundTcs.Task.IsCompleted; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                await reboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                for (var i = 0; i < 20 && service.ActiveWaylandHotkey != "Ctrl+Alt+T"; i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.Equal("Ctrl+Alt+T", service.ActiveWaylandHotkey);
                Assert.True(service.IsWaylandHotkeyBound);
                Assert.Equal(1, gnomeRebinder.UpdateCalls);
                Assert.Null(service.RegistrationError);

                // 4. Disabling GlobalHotkeyEnabled and saving closes the portal session and clears ActiveWaylandHotkey.
                var closesBeforeDisable = transport.CloseSessionCount;
                settings.GlobalHotkeyEnabled = false;
                settingsService.Save();
                for (var i = 0; i < 40 && (transport.CloseSessionCount == closesBeforeDisable || service.ActiveWaylandHotkey is not null); i++)
                {
                    Pump(1);
                    await Task.Delay(10, ct);
                }
                Assert.True(transport.CloseSessionCount > closesBeforeDisable);
                Assert.Null(service.ActiveWaylandHotkey);
                Assert.False(service.IsWaylandHotkeyBound);
            }
            finally
            {
                host.Close();
            }
        });
    }
}
