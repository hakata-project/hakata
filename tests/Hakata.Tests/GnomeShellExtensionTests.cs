using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Xunit;

namespace Hakata;

/// <summary>Never touches the GNOME settings and extensions of the user who runs the tests.</summary>
public sealed class GnomeShellExtensionTests : SelfTestBase, IDisposable
{
    sealed class NoopProvider : StubTranslationProvider;

    const string OtherExtension = "dash@example.org";

    readonly string dataHome = Directory.CreateTempSubdirectory("hakata-gnome-").FullName;
    readonly Dictionary<string, string> gnomeSettings = new()
    {
        ["enabled-extensions"] = $"['{OtherExtension}']\n",
        ["disabled-extensions"] = "@as []\n",
    };
    string desktop = "ubuntu:GNOME";
    string? shellVersion = "GNOME Shell 50.1\n";
    bool canChangeSettings = true;
    DateTime loginTime = DateTime.Now.AddHours(-1);

    static string BundledDirectory => Path.Combine(AppContext.BaseDirectory, "integrations", "gnome-shell-extension");
    string InstalledDirectory => Path.Combine(dataHome, "gnome-shell", "extensions", GnomeShellExtension.Uuid);
    string InstalledScript => Path.Combine(InstalledDirectory, "extension.js");

    public void Dispose() => Directory.Delete(dataHome, recursive: true);

    GnomeShellExtension CreateExtension() => new(GetEnv, runTool: RunTool, getLoginTime: () => loginTime);

    LinuxDesktopIntegration CreateIntegration() => new(
        getEnv: GetEnv,
        getHomeDir: () => dataHome,
        getProcessPath: () => "/opt/hakata/hakata",
        isLinux: () => true,
        refreshCaches: (_, _) => { },
        shellExtension: CreateExtension());

    string? GetEnv(string name) => name switch
    {
        "XDG_DATA_HOME" => dataHome,
        "XDG_CURRENT_DESKTOP" => desktop,
        _ => null,
    };

    string? RunTool(string tool, string[] arguments)
    {
        if (tool == "gnome-shell")
            return shellVersion;

        Assert.Equal("gsettings", tool);
        Assert.Equal("org.gnome.shell", arguments[1]);
        if (arguments[0] == "get")
            return gnomeSettings[arguments[2]];
        if (!canChangeSettings)
            return null;
        gnomeSettings[arguments[2]] = arguments[3];
        return "";
    }

    [Fact]
    public void Install_CopiesAndTurnsOn_WithoutLosingOtherExtensions()
    {
        gnomeSettings["disabled-extensions"] = $"['{GnomeShellExtension.Uuid}', '{OtherExtension}']\n";
        var extension = CreateExtension();
        Assert.True(extension.CanInstall);

        extension.Install();

        Assert.False(extension.CanInstall);
        Assert.Equal($"['{OtherExtension}', '{GnomeShellExtension.Uuid}']", gnomeSettings["enabled-extensions"]);
        Assert.Equal($"['{OtherExtension}']", gnomeSettings["disabled-extensions"]);
        foreach (var file in new[] { "extension.js", "placement.js", "metadata.json" })
            Assert.Equal(File.ReadAllText(Path.Combine(BundledDirectory, file)), File.ReadAllText(Path.Combine(InstalledDirectory, file)));
        Assert.Contains(GnomeShellExtension.Uuid, File.ReadAllText(Path.Combine(InstalledDirectory, "metadata.json")));

        extension.Remove();

        Assert.False(Directory.Exists(InstalledDirectory));
        Assert.Equal($"['{OtherExtension}']", gnomeSettings["enabled-extensions"]);
    }

    [Fact]
    public void Install_IntoAnEmptyList()
    {
        gnomeSettings["enabled-extensions"] = "@as []\n";
        CreateExtension().Install();
        Assert.Equal($"['{GnomeShellExtension.Uuid}']", gnomeSettings["enabled-extensions"]);
    }

    [Theory]
    [InlineData("KDE", "GNOME Shell 50.1")]
    [InlineData("ubuntu:GNOME", "GNOME Shell 46.0")] // the extension does not support it
    [InlineData("Budgie:GNOME", null)] // no GNOME Shell
    public void IsNotOffered_WhereItCannotRun(string currentDesktop, string? version)
    {
        desktop = currentDesktop;
        shellVersion = version;
        Assert.False(CreateExtension().CanInstall);
    }

    [Fact]
    public void Refresh_ReplacesAnOlderCopy_ButInstallsNothing()
    {
        CreateExtension().RefreshIfOutdated();
        Assert.False(Directory.Exists(InstalledDirectory));

        CreateExtension().Install();
        File.WriteAllText(InstalledScript, "// from an older version of Hakata");
        Directory.SetLastWriteTime(InstalledDirectory, loginTime.AddDays(-1));
        Assert.False(CreateExtension().NeedsNewLogin);
        CreateExtension().RefreshIfOutdated();
        Assert.True(CreateExtension().NeedsNewLogin);
        Assert.Equal(File.ReadAllText(Path.Combine(BundledDirectory, "extension.js")), File.ReadAllText(InstalledScript));
    }

    [Fact]
    public void LinkedExtension_IsLeftAlone()
    {
        var sources = Directory.CreateDirectory(Path.Combine(dataHome, "sources")).FullName;
        var script = Path.Combine(sources, "extension.js");
        File.WriteAllText(script, "// work in progress");
        Directory.CreateDirectory(Path.GetDirectoryName(InstalledDirectory)!);
        Directory.CreateSymbolicLink(InstalledDirectory, sources);
        var extension = CreateExtension();

        Assert.False(extension.CanInstall);
        extension.RefreshIfOutdated();
        extension.Remove();

        Assert.Equal("// work in progress", File.ReadAllText(script));
        Assert.True(Directory.Exists(InstalledDirectory));
    }

    /// <summary>The README used to suggest a link to a clone of the repository, which the user has deleted since.</summary>
    [Fact]
    public void Install_ReplacesALinkToADeletedFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows a link to a deleted folder counts as an existing folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(InstalledDirectory)!);
        Directory.CreateSymbolicLink(InstalledDirectory, Path.Combine(dataHome, "deleted"));
        var extension = CreateExtension();
        Assert.True(extension.CanInstall);

        extension.Install();

        Assert.True(File.Exists(InstalledScript));
        Assert.False(Directory.Exists(Path.Combine(dataHome, "deleted")));
    }

    [Fact]
    public void Install_WhenGnomeSettingsCannotBeChanged_ReportsItAndCanBeRepeated()
    {
        canChangeSettings = false;
        var integration = CreateIntegration();

        var result = integration.Install();

        Assert.False(result.Success);
        Assert.False(result.Status.NeedsNewLogin);
        Assert.True(result.Status.IsInstalled); // global shortcuts work without the extension
        Assert.True(result.Status.NeedsShellExtension);
    }

    /// <summary>The user has installed the integration with a version of Hakata that did not have the extension yet.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)] // hakata.desktop made by the user or by a package
    public async Task Settings_OfferTheExtension_WhenOnlyTheDesktopFileIsThere(bool isManagedByHakata)
    {
        desktop = "KDE";
        CreateIntegration().Install();
        desktop = "ubuntu:GNOME";
        var desktopFile = CreateIntegration().GetStatus().DesktopFilePath;
        if (!isManagedByHakata)
            File.WriteAllText(desktopFile, "[Desktop Entry]\nName=Mine\n");
        var desktopFileText = File.ReadAllText(desktopFile);
        using var http = new HttpClient();
        using var vm = new SettingsViewModel(
            new SettingsService(new AppSettings { PersistenceDisabled = true }),
            http,
            getCapabilities: CreateWaylandCapabilities,
            desktopIntegration: CreateIntegration());
        Assert.True(vm.CanInstallDesktopIntegration);
        Assert.Contains(Loc.T("Settings_Quick_ShellExtension_NoticeMissing"), vm.DesktopIntegrationNoticeText);

        await vm.InstallDesktopIntegrationCommand.ExecuteAsync(null);

        Assert.Equal("", vm.DesktopIntegrationError);
        Assert.True(File.Exists(InstalledScript));
        Assert.Equal(desktopFileText, File.ReadAllText(desktopFile));
        Assert.False(vm.CanInstallDesktopIntegration);
        AssertNotice("Settings_Quick_ShellExtension_NoticeNewLogin"); // also after the settings were closed and opened again
        loginTime = DateTime.Now.AddSeconds(1);
        AssertNotice("Settings_Quick_DesktopIntegration_NoticeInstalled");

        void AssertNotice(string key)
        {
            using var reopened = new SettingsViewModel(
                new SettingsService(new AppSettings { PersistenceDisabled = true }),
                http,
                getCapabilities: CreateWaylandCapabilities,
                desktopIntegration: CreateIntegration());
            Assert.Equal(Loc.T(key), reopened.DesktopIntegrationNoticeText);
        }
    }

    /// <summary>The popup opens in the middle of the screen and empty, so this is where the user needs to know why.</summary>
    [AvaloniaFact]
    public async Task Popup_SaysWhatIsMissing()
    {
        LinuxSession.RefreshFromEnvironment(
            isLinuxOverride: () => true,
            getEnv: name => name == "WAYLAND_DISPLAY" ? "wayland-0" : null);
        var settings = new SettingsService(new AppSettings { PersistenceDisabled = true });
        var integration = CreateIntegration();
        var bridge = new HakataShellFlowTests.FakeShellBridge { Available = false };
        using var hotkeys = new GlobalHotkeyService(settings, macOsPermissions: null, isNativeWaylandOverride: () => true,
            createWaylandDataControl: null, createPortalClient: null, desktopIntegration: integration, shellBridge: bridge);
        var history = new History();
        using var translation = new TranslationCoordinator(new NoopProvider(), settings.Settings, history);
        var coordinator = new QuickTranslateCoordinator(
            settings,
            hotkeys,
            () => new QuickTranslateWindow(new QuickTranslateViewModel(settings, translation, history)) { ShellBridge = bridge },
            () => null,
            isClosed: () => false,
            openInMain: (_, _, _, _, _, _, _, _) => { },
            openSettings: _ => { },
            isNativeWaylandOverride: () => true);
        try
        {
            var missing = await OpenPopupAsync();
            Assert.Equal(Loc.T("Quick_GnomeExtensionMissing"), missing.Status);
            Assert.True(missing.HasStatusSettingsTab);
            Assert.Equal(SettingsValidator.QuickTranslateTab, missing.StatusSettingsTab);

            integration.Install();
            Assert.Equal(Loc.T("Quick_GnomeExtensionNewLogin"), (await OpenPopupAsync()).Status);

            loginTime = DateTime.Now.AddSeconds(1);
            Assert.Equal(Loc.T("Quick_WaylandSelectionUnavailable"), (await OpenPopupAsync()).Status);
        }
        finally
        {
            coordinator.CloseAll();
            LinuxSession.RefreshFromEnvironment();
        }

        async Task<QuickTranslateViewModel> OpenPopupAsync()
        {
            coordinator.CloseAll();
            await coordinator.HandleQuickTranslateAsync(new QuickTranslateTrigger("", IntPtr.Zero, default, FromDoubleCopy: false));
            return Assert.IsType<QuickTranslateViewModel>(coordinator.QuickPopup!.DataContext);
        }
    }

    [AvaloniaFact]
    public async Task Onboarding_TellsTheUserToLogInAgain()
    {
        using var http = new HttpClient();
        using var vm = new OnboardingViewModel(
            new SettingsService(new AppSettings { PersistenceDisabled = true }),
            http,
            getCapabilities: CreateWaylandCapabilities,
            desktopIntegration: CreateIntegration());
        Assert.True(vm.CanInstallDesktopIntegration);

        await vm.InstallDesktopIntegrationCommand.ExecuteAsync(null);

        Assert.True(vm.ShowWaylandDesktopIntegration, "the user would not see what to do next");
        Assert.False(vm.CanInstallDesktopIntegration);
        Assert.Equal(Loc.T("Settings_Quick_ShellExtension_NoticeNewLogin"), vm.DesktopIntegrationNoticeText);
    }

    static LinuxDesktopCapabilities CreateWaylandCapabilities() => LinuxSession.CreateCapabilities(
        isLinuxOverride: () => true,
        getEnv: name => name == "WAYLAND_DISPLAY" ? "wayland-0" : null);

    /// <summary>Runs the real placement rules in Node.js. Skipped without Node.js.</summary>
    [Fact]
    public async Task Placement_KeepsTheSelectedTextVisible()
    {
        var checks = Path.Combine(AppContext.BaseDirectory, "GnomeShellExtension", "placement.test.js");
        using var node = StartNode(checks, Path.Combine(BundledDirectory, "placement.js"));
        Assert.SkipWhen(node is null, "Node.js is not installed.");

        var ct = TestContext.Current.CancellationToken;
        var errors = await node.StandardError.ReadToEndAsync(ct);
        await node.WaitForExitAsync(ct);
        Assert.True(node.ExitCode == 0, errors);
    }

    static Process? StartNode(params string[] arguments)
    {
        try
        {
            return Process.Start(new ProcessStartInfo("node", arguments) { RedirectStandardError = true, UseShellExecute = false });
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
