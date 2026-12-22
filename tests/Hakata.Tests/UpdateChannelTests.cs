using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views.Settings;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Xunit;

namespace Hakata.Tests;

/// <summary>Moving between stable Hakata and Hakata Midnight (beta), in both directions.</summary>
public sealed class UpdateChannelTests
{
    const string LatestApi = "https://api.example.invalid/releases/latest";

    static AppMetadata Build(string version) => new() { APILink = LatestApi, Version = SemanticVersion.Parse(version) };

    static string ReleaseJson(string tag) =>
        $"{{\"tag_name\":\"v{tag}\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v{tag}\",\"body\":\"notes\"}}";

    /// <summary>GitHub as it answers: "latest" never is a beta, the list has everything, newest first.</summary>
    static HttpClient GitHub(string latest, params string[] list) => new(new StubHandler(request =>
        request.RequestUri!.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal)
            ? ReleaseJson(latest)
            : "[" + string.Join(",", list.Select(ReleaseJson)) + "]"));

    [Fact]
    public void RunningVersionHasNoCommitHash() =>
        Assert.Equal("", new AppMetadata().Version.Metadata);

    [Theory]
    // a stable build is not offered betas until the user asks for them
    [InlineData("1.5.0", UpdateChannel.Default, null)]
    [InlineData("1.5.0", UpdateChannel.Stable, null)]
    [InlineData("1.5.0", UpdateChannel.Beta, "1.6.0-beta.10")]
    // 1.4.2 moves to the stable 1.5.0 as always
    [InlineData("1.4.2", UpdateChannel.Default, "1.5.0")]
    // a beta build follows betas unless the user turned them off
    [InlineData("1.6.0-beta.9", UpdateChannel.Default, "1.6.0-beta.10")]
    [InlineData("1.6.0-beta.9", UpdateChannel.Stable, null)]
    [InlineData("1.6.0-beta.10", UpdateChannel.Beta, null)]
    public async Task PortableCheckFollowsTheChannel(string running, UpdateChannel channel, string? expected)
    {
        using var http = GitHub("1.5.0", "1.6.0-beta.9", "1.6.0-beta.10", "1.5.0", "1.4.2");
        var service = new UpdateService(Build(running), http, new FakeInstaller(), new AppSettings { UpdateChannel = channel });

        var found = await service.CheckForUpdates(TestContext.Current.CancellationToken);

        Assert.Equal(expected, found?.Tag);
    }

    [Theory]
    [InlineData(UpdateChannel.Stable)]
    [InlineData(UpdateChannel.Beta)]
    public async Task BetaMovesToTheFinalReleaseOfTheSameVersion(UpdateChannel channel)
    {
        using var http = GitHub("1.6.0", "1.6.0", "1.6.0-beta.2", "1.5.0");
        var service = new UpdateService(Build("1.6.0-beta.2"), http, new FakeInstaller(), new AppSettings { UpdateChannel = channel });

        var found = await service.CheckForUpdates(TestContext.Current.CancellationToken);

        Assert.Equal("1.6.0", found?.Tag);
    }

    [Theory]
    [InlineData("1.5.0", "1.5.0")]
    [InlineData("1.6.0", null)] // newer than the beta: that is an update, not a way back
    public async Task PortableBetaFindsTheStableReleaseToGoBackTo(string latest, string? expected)
    {
        using var http = GitHub(latest);
        var service = new UpdateService(Build("1.6.0-beta.1"), http, new FakeInstaller(), rollbackInstaller: new FakeInstaller());

        var stable = await service.FindStableRelease(TestContext.Current.CancellationToken);

        Assert.Equal(expected, stable?.Tag);
    }

    [Theory]
    [InlineData("1.6.0-beta.1", true)]
    [InlineData("1.6.0", false)] // a stable update that waits for a restart is still wanted
    [InlineData(null, false)]
    public void OnlyADownloadedBetaIsDiscarded(string? pending, bool discarded)
    {
        using var http = GitHub("1.5.0");
        var installer = new FakeInstaller { PendingVersion = pending };

        Assert.True(new UpdateService(Build("1.5.0"), http, installer).DiscardDownloadedBeta());

        Assert.Equal(discarded, installer.Discarded);
    }

    [AvaloniaFact]
    public void TurningBetasOnAsksThenSavesAndChecks()
    {
        var updates = new FakeUpdates { Found = new UpdateResponse("1.6.0-beta.1", "", "") };
        UpdateChannel? saved = null;
        using var vm = About("1.5.0", updates, channel => { saved = channel; return true; });
        UpdateResponse? announced = null;
        vm.UpdateFound += u => announced = u;

        vm.ConfirmBetas = () => Task.FromResult(false);
        vm.ReceiveBetas = true;
        Pump();
        Assert.False(vm.ReceiveBetas);
        Assert.Null(saved);
        Assert.Equal(0, updates.Checks);

        vm.ConfirmBetas = () => Task.FromResult(true);
        vm.ReceiveBetas = true;
        Pump();
        Assert.True(vm.ReceiveBetas);
        Assert.Equal(UpdateChannel.Beta, saved);
        Assert.Equal("1.6.0-beta.1", announced?.Tag);
    }

    [AvaloniaFact]
    public void TurningBetasOffKeepsTheVersionAndOffersTheWayBack()
    {
        var updates = new FakeUpdates { Stable = new UpdateResponse("1.5.0", "", "") };
        UpdateChannel? saved = null;
        using var vm = About("1.6.0-beta.1", updates, channel => { saved = channel; return true; });
        UpdateResponse? stable = null;
        vm.StableReleaseFound += u => stable = u;
        Assert.True(vm.ReceiveBetas);
        Assert.False(vm.CanGoBack);

        vm.ReceiveBetas = false;
        Pump();
        Assert.Equal(UpdateChannel.Stable, saved);
        Assert.True(updates.DiscardAsked);
        Assert.True(vm.CanGoBack);
        Assert.Null(stable);

        vm.GoBackCommand.Execute(null);
        Pump();
        Assert.Equal("1.5.0", stable?.Tag);

        updates.Stable = null;
        vm.GoBackCommand.Execute(null);
        Pump();
        Assert.Equal(Loc.T("SettingsVM_About_NoStableRelease"), vm.Status);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)] // the launch check has already found it
    public void GoingBackOffersANewerStableReleaseThatIsAlreadyOut(bool alreadyFound)
    {
        var release = new UpdateResponse("1.6.0", "", "");
        using var vm = new AboutViewModel(Build("1.6.0-beta.2"), new FakeUpdates { Found = release },
            new AppSettings { PersistenceDisabled = true }, alreadyFound ? release : null, saveChannel: _ => true);
        UpdateResponse? offered = null;
        vm.UpdateFound += u => offered = u;
        vm.ReceiveBetas = false;
        Pump();

        vm.GoBackCommand.Execute(null);
        Pump();

        Assert.Equal("1.6.0", offered?.Tag);
        Assert.True(vm.HasUpdate);
    }

    [AvaloniaTheory]
    [InlineData("1.6.0-beta.3", false)]
    [InlineData("1.6.0", true)]
    public void TurningBetasOffHidesOnlyAFoundBeta(string found, bool stays)
    {
        using var vm = new AboutViewModel(Build("1.6.0-beta.2"), new FakeUpdates(),
            new AppSettings { PersistenceDisabled = true }, new UpdateResponse(found, "", ""), saveChannel: _ => true);
        Assert.True(vm.HasUpdate);

        vm.ReceiveBetas = false;
        Pump();

        Assert.Equal(stays, vm.HasUpdate);
    }

    /// <summary>The switch on screen has to follow a refused change, not only the view model.</summary>
    [AvaloniaTheory]
    [InlineData("cancelled")]
    [InlineData("save failed")]
    [InlineData("discard failed")]
    public void TheSwitchReturnsWhenTheChangeIsRefused(string reason)
    {
        var updates = new FakeUpdates { CanDiscard = reason != "discard failed" };
        using var vm = About(reason == "discard failed" ? "1.6.0-beta.1" : "1.5.0", updates, _ => reason != "save failed");
        vm.ConfirmBetas = () => Task.FromResult(reason != "cancelled");
        var window = new Window { Width = 684, Height = 520, Content = new AboutPage { DataContext = vm } };
        window.Show();
        Pump();
        var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().Last();
        var before = toggle.IsChecked;
        Assert.Equal(vm.ReceiveBetas, before);

        toggle.IsChecked = !before;
        Pump();

        Assert.Equal(before, vm.ReceiveBetas);
        Assert.Equal(before, toggle.IsChecked);
        window.Close();
    }

    [Fact]
    public async Task RollbackWindowInstallsOnlyThroughRestart()
    {
        var installer = new FakeInstaller { DownloadResult = "1.5.0" };
        using var vm = new UpdateViewModel(new UpdateResponse("1.5.0", "", ""), Build("1.6.0-beta.1"), installer, rollback: true);
        Assert.Equal(Loc.T("VM_Update_RollbackHeading"), vm.Heading);
        Assert.False(vm.ShowIgnoreOrDiscard);

        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(UpdateViewState.Staged, vm.State);
        Assert.Equal(Loc.T("VM_Update_StateRollbackStaged", "1.5.0", Loc.T("Updater_RestartNow")), vm.StateText);
        Assert.True(vm.ShowIgnoreOrDiscard);

        // a portable copy must not promise that settings are kept
        using var portable = new UpdateViewModel(new UpdateResponse("1.5.0", "", ""), Build("1.6.0-beta.1"), new FakeInstaller(), rollback: true);
        Assert.Equal(Loc.T("VM_Update_StateRollbackPortable"), portable.StateText);
    }

    /// <summary>The real Velopack manager over a local feed: a beta build finds, downloads and can discard 1.5.0.</summary>
    [Fact]
    public async Task VelopackRollbackStagesTheOlderPackage()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("hakata-rollback-").FullName;
        try
        {
            var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
            var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
            WriteFeed(feed, "1.5.0");
            var locator = new TestVelopackLocator("Hakata", "1.6.0-beta.1", packages, root, root, Path.Combine(root, "Update"), "linux");
            VelopackInstaller Installer(bool rollback) => new(Build("1.6.0-beta.1"),
                () => new VelopackInstaller.RealVelopackManager(new UpdateManager(
                    new SimpleFileSource(new DirectoryInfo(feed)),
                    new UpdateOptions { AllowVersionDowngrade = rollback }, locator), rollback, locator),
                isElevated: () => false, packagesDirOverride: packages, stageBlockOverride: _ => null);

            // the ordinary check never offers an older release
            Assert.Null(await Installer(rollback: false).CheckAsync(ct));

            var installer = Installer(rollback: true);
            Assert.Equal("1.5.0", await installer.CheckAsync(ct));
            Assert.False(installer.HasPendingUpdate);
            Assert.Equal("1.5.0", await installer.DownloadAsync(new Progress<double>(), ct));
            Assert.Equal("1.5.0", installer.PendingVersion);

            Assert.Equal(UpdateOutcome.Succeeded, installer.DiscardPending());
            Assert.False(installer.HasPendingUpdate);
            Assert.Empty(Directory.GetFiles(packages, "*.nupkg"));

            // a stable release newer than the beta is an update, not a way back
            WriteFeed(feed, "1.6.0");
            Assert.Null(await Installer(rollback: true).CheckAsync(ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static void WriteFeed(string dir, string version)
    {
        var name = $"Hakata-{version}-linux-full.nupkg";
        var path = Path.Combine(dir, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("Hakata.nuspec").Open()))
            writer.Write($"<package><metadata><id>Hakata</id><version>{version}</version></metadata></package>");
        var bytes = File.ReadAllBytes(path);
        File.WriteAllText(Path.Combine(dir, "releases.linux.json"), $$"""
            {"Assets":[{"PackageId":"Hakata","Version":"{{version}}","Type":"Full","FileName":"{{name}}","Size":{{bytes.Length}},
            "SHA1":"{{Convert.ToHexString(SHA1.HashData(bytes))}}","SHA256":"{{Convert.ToHexString(SHA256.HashData(bytes))}}"}]}
            """);
    }

    static AboutViewModel About(string version, IUpdateService updates, Func<UpdateChannel, bool> save) =>
        new(Build(version), updates, new AppSettings { PersistenceDisabled = true }, saveChannel: save);

    static void Pump()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    sealed class StubHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json"),
            });
    }

    sealed class FakeUpdates : IUpdateService
    {
        public UpdateResponse? Found { get; init; }
        public UpdateResponse? Stable { get; set; }
        public bool CanDiscard { get; init; } = true;
        public int Checks { get; private set; }
        public bool DiscardAsked { get; private set; }

        public Task<UpdateResponse?> CheckForUpdates()
        {
            Checks++;
            return Task.FromResult(Found);
        }

        public Task<UpdateResponse?> FindStableRelease(CancellationToken cancellationToken) => Task.FromResult(Stable);

        public bool DiscardDownloadedBeta()
        {
            DiscardAsked = true;
            return CanDiscard;
        }
    }

    sealed class FakeInstaller : IUpdateInstaller
    {
        public string? PendingVersion { get; init; }
        public string? DownloadResult { get; init; }
        public bool Discarded { get; private set; }
        // without a download to serve this is a portable copy
        public bool IsAvailable => DownloadResult is not null;
        public bool CanStage => IsAvailable;
        public bool HasPendingUpdate => PendingVersion is not null;
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(DownloadResult);
        public Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default) =>
            Task.FromResult(DownloadResult);
        public bool WaitExitThenApply() => false;

        public UpdateOutcome DiscardPending()
        {
            Discarded = true;
            return UpdateOutcome.Succeeded;
        }
    }
}
