using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Xunit;
using VisualExtensions = Avalonia.VisualTree.VisualExtensions;

namespace Hakata.Tests;

public sealed class LinuxAppImageUpdateTests : SelfTestBase
{
    static readonly string[] AllLocaleCodes = ["en", "de", "es", "fr", "ja", "ru", "zh-CN"];

    #region 1. Linux Channel & UpdateManager + VelopackInstaller + UpdateService Integration

    [Fact]
    public void LinuxChannel_ReleaseFilenames_ResolveLinuxFeedOnly()
    {
        Assert.Equal("releases.linux.json", GetVeloReleaseIndexName("linux"));
        Assert.Equal("RELEASES-linux", GetReleasesFileName("linux"));
        Assert.NotEqual(GetVeloReleaseIndexName("linux"), GetVeloReleaseIndexName("win"));
        Assert.NotEqual(GetVeloReleaseIndexName("linux"), GetVeloReleaseIndexName("osx-arm64"));
        Assert.NotEqual(GetVeloReleaseIndexName("linux"), GetVeloReleaseIndexName("osx-x64"));
    }

    [Fact]
    public async Task UpdateManager_WithLinuxTestLocator_ResolvesLinuxFeed_DownloadsVerifiesAndDiscards()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("hakata-linux-velo-");
        var feedDir = Path.Combine(root, "feed");
        Directory.CreateDirectory(feedDir);

        try
        {
            const string linuxPkgName = "Hakata-1.5.0-linux-full.nupkg";
            var linuxAsset = CreateNupkgAsset(feedDir, linuxPkgName, "1.5.0");
            var winAsset = CreateNupkgAsset(feedDir, "Hakata-1.7.0-win-full.nupkg", "1.7.0");
            var armAsset = CreateNupkgAsset(feedDir, "Hakata-1.8.0-osx-arm64-full.nupkg", "1.8.0");
            var x64Asset = CreateNupkgAsset(feedDir, "Hakata-1.9.0-osx-x64-full.nupkg", "1.9.0");

            WriteFeedJson(feedDir, "linux", linuxAsset);
            WriteFeedJson(feedDir, "win", winAsset);
            WriteFeedJson(feedDir, "osx-arm64", armAsset);
            WriteFeedJson(feedDir, "osx-x64", x64Asset);

            var metadata = CreateMetadata("1.4.2");
            using var http = new HttpClient(new StubMessageHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/tags/v1.5.0", StringComparison.Ordinal))
                    return JsonOk("{\"tag_name\":\"v1.5.0\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.5.0\",\"body\":\"linux appimage notes\"}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var (locator, packagesDir) = CreateLinuxLocator(Path.Combine(root, "app-142"), "1.4.2");
            var source = new SimpleFileSource(new DirectoryInfo(feedDir));
            var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = null }, locator);

            var rawCheck = await manager.CheckForUpdatesAsync();
            Assert.NotNull(rawCheck);
            Assert.Equal(linuxPkgName, rawCheck.TargetFullRelease.FileName);

            var adapter = new SpyUpdateManagerAdapter(manager, packagesDir);
            var installer = new VelopackInstaller(
                metadata,
                () => adapter,
                isElevated: () => false,
                packagesDirOverride: packagesDir,
                stageBlockOverride: _ => null);

            Assert.True(installer.IsAvailable);
            Assert.True(installer.CanStage);
            Assert.Equal(UpdateStageBlockReason.None, installer.StageBlockReason);
            Assert.False(installer.HasPendingUpdate);
            Assert.Null(installer.PendingVersion);

            var update = await new UpdateService(metadata, http, installer).CheckForUpdates(ct);
            Assert.NotNull(update);
            Assert.Equal("1.5.0", update.Tag);
            Assert.Equal("https://github.com/regularentropy/hakata/releases/tag/v1.5.0", update.Url);
            Assert.Equal("linux appimage notes", update.ReleaseNotes);

            var progress = new RecordingProgress();
            var downloadedVersion = await installer.DownloadAsync(progress, ct);
            Assert.Equal("1.5.0", downloadedVersion);
            Assert.NotEmpty(progress.Values);
            Assert.All(progress.Values, v => Assert.InRange(v, 0.0, 1.0));
            Assert.True(installer.HasPendingUpdate);
            Assert.Equal("1.5.0", installer.PendingVersion);
            Assert.True(File.Exists(Path.Combine(packagesDir, linuxPkgName)));
            Assert.False(File.Exists(Path.Combine(packagesDir, winAsset.FileName)));
            Assert.False(File.Exists(Path.Combine(packagesDir, armAsset.FileName)));
            Assert.False(File.Exists(Path.Combine(packagesDir, x64Asset.FileName)));

            // DiscardPending removes staged .nupkg and clears HasPendingUpdate/PendingVersion.
            var discardOutcome = installer.DiscardPending();
            Assert.Equal(UpdateOutcome.Succeeded, discardOutcome);
            Assert.False(installer.HasPendingUpdate);
            Assert.Null(installer.PendingVersion);
            Assert.False(File.Exists(Path.Combine(packagesDir, linuxPkgName)));
            Assert.Equal(UpdateOutcome.NothingToDo, installer.DiscardPending());

            // A Linux build already on 1.5.0 ignores higher versions in win/osx-* feeds.
            var (currentLocator, currentPackagesDir) = CreateLinuxLocator(Path.Combine(root, "app-150"), "1.5.0");
            var currentManager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = null }, currentLocator);
            var currentInstaller = new VelopackInstaller(
                CreateMetadata("1.5.0"),
                () => new SpyUpdateManagerAdapter(currentManager, currentPackagesDir),
                isElevated: () => false,
                packagesDirOverride: currentPackagesDir,
                stageBlockOverride: _ => null);

            Assert.Null(await new UpdateService(CreateMetadata("1.5.0"), http, currentInstaller).CheckForUpdates(ct));
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    [Fact]
    public async Task UpdateManager_TamperedSha256_FailsDownloadWithoutStagingPackage()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("hakata-linux-tamper-");
        var feedDir = Path.Combine(root, "feed");
        Directory.CreateDirectory(feedDir);

        try
        {
            const string linuxPkgName = "Hakata-1.5.0-linux-full.nupkg";
            var asset = CreateNupkgAsset(feedDir, linuxPkgName, "1.5.0");
            var tamperedSha256 = (asset.SHA256[0] == '0' ? '1' : '0') + asset.SHA256[1..];
            var tamperedAsset = new VelopackAsset
            {
                PackageId = asset.PackageId,
                Version = asset.Version,
                Type = asset.Type,
                FileName = asset.FileName,
                SHA1 = asset.SHA1,
                SHA256 = tamperedSha256,
                Size = asset.Size,
            };
            WriteFeedJson(feedDir, "linux", tamperedAsset);

            var (locator, packagesDir) = CreateLinuxLocator(Path.Combine(root, "app"), "1.4.2");
            var source = new SimpleFileSource(new DirectoryInfo(feedDir));
            var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = null }, locator);
            var installer = new VelopackInstaller(
                CreateMetadata("1.4.2"),
                () => new SpyUpdateManagerAdapter(manager, packagesDir),
                isElevated: () => false,
                packagesDirOverride: packagesDir,
                stageBlockOverride: _ => null);

            Assert.Equal("1.5.0", await installer.CheckAsync(ct));
            await Assert.ThrowsAnyAsync<Exception>(() => installer.DownloadAsync(new Progress<double>(), ct));

            Assert.False(installer.HasPendingUpdate);
            Assert.Null(installer.PendingVersion);
            Assert.False(File.Exists(Path.Combine(packagesDir, linuxPkgName)));
            Assert.Empty(Directory.GetFiles(packagesDir, "*.nupkg"));
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    [Fact]
    public async Task VelopackInstaller_WaitExitThenApply_GuardsStageBlockReasonAndDynamicReadOnlyTransition()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("hakata-linux-apply-");
        var feedDir = Path.Combine(root, "feed");
        Directory.CreateDirectory(feedDir);

        try
        {
            var asset = CreateNupkgAsset(feedDir, "Hakata-1.5.0-linux-full.nupkg", "1.5.0");
            WriteFeedJson(feedDir, "linux", asset);

            var (locator, packagesDir) = CreateLinuxLocator(Path.Combine(root, "app"), "1.4.2");
            var source = new SimpleFileSource(new DirectoryInfo(feedDir));
            var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = null }, locator);
            var spyAdapter = new SpyUpdateManagerAdapter(manager, packagesDir);

            UpdateStageBlockReason? dynamicBlock = null;
            var installer = new VelopackInstaller(
                CreateMetadata("1.4.2"),
                () => spyAdapter,
                isElevated: () => false,
                packagesDirOverride: packagesDir,
                stageBlockOverride: _ => dynamicBlock);

            Assert.Equal("1.5.0", await installer.DownloadAsync(new Progress<double>(), ct));
            Assert.True(installer.HasPendingUpdate);

            // Simulate AppImage becoming read-only or removed after download before user clicks Restart.
            dynamicBlock = UpdateStageBlockReason.ReadOnlyLocation;
            Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, installer.StageBlockReason);
            Assert.False(installer.WaitExitThenApply());
            Assert.Empty(spyAdapter.WaitExitCalls);

            // When writable again, WaitExitThenApply arms UpdateNix with silent: true, restart: true.
            dynamicBlock = null;
            Assert.Equal(UpdateStageBlockReason.None, installer.StageBlockReason);
            Assert.True(installer.WaitExitThenApply());
            var call = Assert.Single(spyAdapter.WaitExitCalls);
            Assert.Equal((true, true), call);
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    [Fact]
    public async Task VelopackInstaller_ExceptionSafeAccessors_HandleNullAndThrowingManager()
    {
        var ct = TestContext.Current.CancellationToken;
        var metadata = CreateMetadata("1.4.2");

        var ioThrowingManager = new ThrowingAccessorsManager(
            packagesDirFactory: () => throw new IOException("var/tmp unavailable"),
            hasPendingFactory: () => throw new IOException("io failure"),
            pendingVersionFactory: () => throw new IOException("io failure"),
            pendingFileNameFactory: () => throw new IOException("io failure"));

        var ioInstaller = new VelopackInstaller(
            metadata,
            () => ioThrowingManager,
            isElevated: () => false,
            stageBlockOverride: pkgDir => pkgDir is null ? UpdateStageBlockReason.ReadOnlyLocation : null);

        Assert.True(ioInstaller.IsAvailable);
        Assert.False(ioInstaller.HasPendingUpdate);
        Assert.Null(ioInstaller.PendingVersion);
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, ioInstaller.StageBlockReason);
        Assert.False(ioInstaller.CanStage);
        Assert.Null(await ioInstaller.DownloadAsync(new Progress<double>(), ct));
        Assert.False(ioInstaller.WaitExitThenApply());
        Assert.Equal(UpdateOutcome.Failed, ioInstaller.DiscardPending());

        var unauthManager = new ThrowingAccessorsManager(
            packagesDirFactory: () => throw new UnauthorizedAccessException("permission denied"),
            hasPendingFactory: () => throw new UnauthorizedAccessException("permission denied"),
            pendingVersionFactory: () => throw new UnauthorizedAccessException("permission denied"),
            pendingFileNameFactory: () => throw new UnauthorizedAccessException("permission denied"));

        var unauthInstaller = new VelopackInstaller(
            metadata,
            () => unauthManager,
            isElevated: () => false,
            stageBlockOverride: pkgDir =>
                LinuxAppImageUpdatePolicy.AssessWriteability(
                    appImagePath: "/tmp/Hakata.AppImage",
                    appDirPath: "/tmp/.mount_Hakata",
                    processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
                    packagesDir: pkgDir,
                    isLinuxOverride: true,
                    fileExists: _ => true,
                    isSymlink: _ => false,
                    isDirWritable: _ => true,
                    isFileWritable: _ => true) switch
                {
                    AppImageWriteability.ReadOnlyTarget or AppImageWriteability.UnwritablePackagesDir =>
                        UpdateStageBlockReason.ReadOnlyLocation,
                    _ => null,
                });

        Assert.False(unauthInstaller.HasPendingUpdate);
        Assert.Null(unauthInstaller.PendingVersion);
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, unauthInstaller.StageBlockReason);
        Assert.False(unauthInstaller.CanStage);
        Assert.Equal(UpdateOutcome.Failed, unauthInstaller.DiscardPending());

        var invalidOpManager = new ThrowingAccessorsManager(
            packagesDirFactory: () => throw new InvalidOperationException("locator unavailable"),
            hasPendingFactory: () => throw new InvalidOperationException("locator unavailable"),
            pendingVersionFactory: () => throw new InvalidOperationException("locator unavailable"),
            pendingFileNameFactory: () => throw new InvalidOperationException("locator unavailable"));

        var invalidOpInstaller = new VelopackInstaller(
            metadata,
            () => invalidOpManager,
            isElevated: () => false,
            stageBlockOverride: pkgDir => pkgDir is null ? UpdateStageBlockReason.ReadOnlyLocation : null);

        Assert.True(invalidOpInstaller.IsAvailable);
        Assert.False(invalidOpInstaller.HasPendingUpdate);
        Assert.Null(invalidOpInstaller.PendingVersion);
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, invalidOpInstaller.StageBlockReason);
        Assert.False(invalidOpInstaller.CanStage);
        Assert.Equal(UpdateOutcome.Failed, invalidOpInstaller.DiscardPending());
    }

    [Fact]
    public async Task UpdateService_CheckForUpdates_ReadOnlyLocationFallback_AndPropagatesWhenWritable()
    {
        var ct = TestContext.Current.CancellationToken;
        var metadata = CreateMetadata("1.4.2");

        // Case A: ReadOnlyLocation + CheckAsync throws UnauthorizedAccessException or IOException ->
        // falls back cleanly to GitHub /releases/latest and UpdateViewModel opens in InfoReadOnly.
        foreach (var ex in new Exception[]
        {
            new UnauthorizedAccessException("cannot write /var/tmp/velopack"),
            new IOException("read-only /var/tmp/velopack"),
        })
        {
            var requests = 0;
            using var http = new HttpClient(new StubMessageHandler(req =>
            {
                requests++;
                Assert.Equal(metadata.APILink, req.RequestUri?.AbsoluteUri);
                return JsonOk("{\"tag_name\":\"v1.5.0\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.5.0\",\"body\":\"fallback notes\"}");
            }));

            var readOnlyThrowingInstaller = new ThrowingCheckInstaller(
                UpdateStageBlockReason.ReadOnlyLocation,
                () => ex);

            var resp = await new UpdateService(metadata, http, readOnlyThrowingInstaller).CheckForUpdates(ct);
            Assert.NotNull(resp);
            Assert.Equal("1.5.0", resp.Tag);
            Assert.Equal("https://github.com/regularentropy/hakata/releases/tag/v1.5.0", resp.Url);
            Assert.Equal("fallback notes", resp.ReleaseNotes);
            Assert.Equal(1, requests);

            using var vm = new UpdateViewModel(resp, metadata, readOnlyThrowingInstaller);
            Assert.Equal(UpdateViewState.InfoReadOnly, vm.State);
        }

        // Case A2: Fallback when already on latest returns null.
        using (var currentHttp = new HttpClient(new StubMessageHandler(_ =>
            JsonOk("{\"tag_name\":\"v1.4.2\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.4.2\",\"body\":\"\"}"))))
        {
            var readOnlyThrowingInstaller = new ThrowingCheckInstaller(
                UpdateStageBlockReason.ReadOnlyLocation,
                () => new UnauthorizedAccessException("denied"));
            Assert.Null(await new UpdateService(metadata, currentHttp, readOnlyThrowingInstaller).CheckForUpdates(ct));
        }

        // Case B (negative control): Writable (StageBlockReason == None) + CheckAsync throws IOException / UnauthorizedAccessException ->
        // propagates exception and does NOT fall back to GitHub /releases/latest.
        var fallbackCalls = 0;
        using var noCallHttp = new HttpClient(new StubMessageHandler(_ =>
        {
            fallbackCalls++;
            return JsonOk("{\"tag_name\":\"v1.5.0\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.5.0\",\"body\":\"should not be called\"}");
        }));

        var writableIoInstaller = new ThrowingCheckInstaller(
            UpdateStageBlockReason.None,
            () => new IOException("network/cache IO failure"));
        await Assert.ThrowsAsync<IOException>(() =>
            new UpdateService(metadata, noCallHttp, writableIoInstaller).CheckForUpdates(ct));

        var writableUnauthInstaller = new ThrowingCheckInstaller(
            UpdateStageBlockReason.None,
            () => new UnauthorizedAccessException("unexpected auth error"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new UpdateService(metadata, noCallHttp, writableUnauthInstaller).CheckForUpdates(ct));

        Assert.Equal(0, fallbackCalls);
    }

    #endregion

    #region 2. LinuxAppImageUpdatePolicy Boundary, Security & Edge Cases

    [Fact]
    public void IsRootUser_RespectsLinuxOverrideAndEuid()
    {
        Assert.False(LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: false, getEuidOverride: () => 0u));
        Assert.True(LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: true, getEuidOverride: () => 0u));
        Assert.False(LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: true, getEuidOverride: () => 1000u));
    }

    [Theory]
    [InlineData(false, "/home/u/Hakata.AppImage", "/tmp/.mount_Hakata", "/tmp/.mount_Hakata/usr/bin/hakata", true)]
    [InlineData(true, null, "/tmp/.mount_Hakata", "/tmp/.mount_Hakata/usr/bin/hakata", true)]
    [InlineData(true, "", "/tmp/.mount_Hakata", "/tmp/.mount_Hakata/usr/bin/hakata", true)]
    [InlineData(true, "relative/Hakata.AppImage", "/tmp/.mount_Hakata", "/tmp/.mount_Hakata/usr/bin/hakata", true)]
    [InlineData(true, "/home/u/missing.AppImage", "/tmp/.mount_Hakata", "/tmp/.mount_Hakata/usr/bin/hakata", false)]
    [InlineData(true, "/home/u/Hakata.AppImage", null, "/home/u/Hakata.AppImage", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", "/tmp/.mount_Hakata", "/home/u/Hakata.AppImage", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", null, "/usr/bin/hakata", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", null, "/home/u/portable/hakata", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", null, null, true)]
    [InlineData(true, "/home/u/Hakata.AppImage", "relative_mount", "/tmp/relative_mount/hakata", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", "/", "/usr/bin/hakata", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", "/tmp/mount", "/tmp/mount2/hakata", true)]
    [InlineData(true, "/home/u/Hakata.AppImage", "/tmp/mount", "/other/dir/hakata", true)]
    public void AssessWriteability_NonAppImageConditions_ReturnNotAppImage(
        bool isLinux,
        string? appImagePath,
        string? appDirPath,
        string? processPath,
        bool appImageExists)
    {
        var result = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImagePath,
            appDirPath: appDirPath,
            processPath: processPath,
            packagesDir: "/var/tmp/velopack/Hakata/packages",
            isLinuxOverride: isLinux,
            fileExists: _ => appImageExists,
            isSymlink: _ => false,
            isDirWritable: _ => true,
            isFileWritable: _ => true);

        Assert.Equal(AppImageWriteability.NotAppImage, result);
    }

    [Fact]
    public void AssessWriteability_WritableAppImage_AllowsReadLockedBinaryAndSymlinkedParentDir()
    {
        var root = CreateTempDir("hakata-appimage-rw-");
        try
        {
            var appDir = Path.Combine(root, "apps");
            var pkgDir = Path.Combine(root, "velopack", "packages");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(pkgDir);

            var appImageFile = Path.Combine(appDir, "Hakata.AppImage");
            File.WriteAllBytes(appImageFile, [0x7F, (byte)'E', (byte)'L', (byte)'F']);

            // Hold an active read-only handle with FileShare.Read (no write share).
            // Any attempt to open appImageFile with FileAccess.Write / ReadWrite will throw IOException,
            // mirroring Linux ETXTBSY on a running Type 2 AppImage.
            using (var lockHandle = new FileStream(appImageFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Only Windows enforces the share mode; on Unix both handles take a shared advisory lock and coexist.
                if (OperatingSystem.IsWindows())
                    Assert.Throws<IOException>(() =>
                        new FileStream(appImageFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));

                var writeability = LinuxAppImageUpdatePolicy.AssessWriteability(
                    appImagePath: appImageFile,
                    appDirPath: Path.Combine(root, "mount"),
                    processPath: Path.Combine(root, "mount", "usr", "bin", "hakata"),
                    packagesDir: pkgDir,
                    isLinuxOverride: true);

                Assert.Equal(AppImageWriteability.Writable, writeability);
                Assert.True(lockHandle.CanRead);
            }

            // Symlinked parent directory (e.g., Fedora Silverblue /home -> /var/home or ~/Applications)
            // must be permitted by IsDirectoryWritable unlike StoreFile.DirNotWritableByCurrentUser.
            var realTargetDir = Path.Combine(root, "var-home", "Applications");
            Directory.CreateDirectory(realTargetDir);
            var linkDir = Path.Combine(root, "home-apps-link");

            var linkCreated = false;
            try
            {
                Directory.CreateSymbolicLink(linkDir, realTargetDir);
                linkCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Unprivileged Windows without Developer Mode may disallow symbolic links; verify nested non-existent subdir instead.
            }

            if (linkCreated)
            {
                var linkedAppImage = Path.Combine(linkDir, "Hakata.AppImage");
                File.WriteAllBytes(linkedAppImage, [0x7F, (byte)'E', (byte)'L', (byte)'F']);

                Assert.True(LinuxAppImageUpdatePolicy.IsDirectoryWritable(linkDir));
                var symlinkedResult = LinuxAppImageUpdatePolicy.AssessWriteability(
                    appImagePath: linkedAppImage,
                    appDirPath: "/tmp/.mount_Hakata",
                    processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
                    packagesDir: Path.Combine(linkDir, "nested-packages", "sub"),
                    isLinuxOverride: true);
                Assert.Equal(AppImageWriteability.Writable, symlinkedResult);
            }

            // IsDirectoryWritable walks up to nearest existing writable directory for not-yet-created packagesDir,
            // rejects paths blocked by a regular file, and rejects empty/relative paths.
            Assert.True(LinuxAppImageUpdatePolicy.IsDirectoryWritable(Path.Combine(pkgDir, "nonexistent", "leaf")));
            Assert.False(LinuxAppImageUpdatePolicy.IsDirectoryWritable(Path.Combine(appImageFile, "sub")));
            Assert.False(LinuxAppImageUpdatePolicy.IsDirectoryWritable("relative/dir"));
            Assert.False(LinuxAppImageUpdatePolicy.IsDirectoryWritable(""));
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    [Fact]
    public void AssessWriteability_ReadOnlyAndSymlinkTargets_ReturnExpectedBlockReasons()
    {
        const string appImage = "/home/user/Applications/Hakata.AppImage";
        const string appDir = "/tmp/.mount_Hakata";
        const string procPath = "/tmp/.mount_Hakata/usr/bin/hakata";
        const string pkgDir = "/var/tmp/velopack/Hakata/packages";

        // 1. Regular non-symlink AppImage where resolveLinkTarget returns null -> still Writable (never broken symlink).
        var regularNullResolve = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: _ => false,
            resolveLinkTarget: _ => null,
            isDirWritable: _ => true,
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.Writable, regularNullResolve);

        // 2. Non-writable AppImage file -> ReadOnlyTarget.
        var readOnlyFile = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: _ => false,
            isDirWritable: _ => true,
            isFileWritable: _ => false);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, readOnlyFile);

        // 3. Non-writable parent directory -> ReadOnlyTarget.
        var readOnlyParent = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: "/opt/hakata/Hakata.AppImage",
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: _ => false,
            isDirWritable: dir => dir != "/opt/hakata",
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, readOnlyParent);

        // 4. Symlink to non-writable target -> ReadOnlyTarget.
        const string symlinkTarget = "/opt/store/Hakata-1.4.2.AppImage";
        var symlinkNonWritableTarget = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: p => p == appImage,
            resolveLinkTarget: _ => symlinkTarget,
            isDirWritable: _ => true,
            isFileWritable: p => p != symlinkTarget);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, symlinkNonWritableTarget);

        // 5. Symlink in non-writable parent dir -> ReadOnlyTarget.
        var symlinkNonWritableLinkParent = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: "/usr/local/bin/Hakata.AppImage",
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: p => p == "/usr/local/bin/Hakata.AppImage",
            resolveLinkTarget: _ => "/home/user/Hakata.AppImage",
            isDirWritable: dir => dir != "/usr/local/bin",
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, symlinkNonWritableLinkParent);

        // 6. Symlink whose target lives in non-writable parent dir -> ReadOnlyTarget.
        var symlinkNonWritableTargetParent = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: p => p == appImage,
            resolveLinkTarget: _ => symlinkTarget,
            isDirWritable: dir => dir != "/opt/store",
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, symlinkNonWritableTargetParent);

        // 7. Broken symlink (target null or target does not exist) -> ReadOnlyTarget.
        var brokenSymlinkNull = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: p => p == appImage,
            isSymlink: p => p == appImage,
            resolveLinkTarget: _ => null,
            isDirWritable: _ => true,
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, brokenSymlinkNull);

        var brokenSymlinkMissing = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: appDir,
            processPath: procPath,
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: p => p == appImage,
            isSymlink: p => p == appImage,
            resolveLinkTarget: _ => "/home/user/deleted.AppImage",
            isDirWritable: _ => true,
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.ReadOnlyTarget, brokenSymlinkMissing);

        // 8. Unwritable or missing PackagesDir -> UnwritablePackagesDir.
        foreach (var badPkgDir in new[] { null, "", "   ", pkgDir })
        {
            var res = LinuxAppImageUpdatePolicy.AssessWriteability(
                appImagePath: appImage,
                appDirPath: appDir,
                processPath: procPath,
                packagesDir: badPkgDir,
                isLinuxOverride: true,
                fileExists: _ => true,
                isSymlink: _ => false,
                isDirWritable: dir => dir != pkgDir,
                isFileWritable: _ => true);
            Assert.Equal(AppImageWriteability.UnwritablePackagesDir, res);
        }

        // 9. Mounted AppImage without $APPDIR using <mount>/usr/bin/<exe> path works when writable.
        var withoutAppDir = LinuxAppImageUpdatePolicy.AssessWriteability(
            appImagePath: appImage,
            appDirPath: null,
            processPath: "/tmp/.mount_HakataXYZ/usr/bin/hakata",
            packagesDir: pkgDir,
            isLinuxOverride: true,
            fileExists: _ => true,
            isSymlink: _ => false,
            isDirWritable: _ => true,
            isFileWritable: _ => true);
        Assert.Equal(AppImageWriteability.Writable, withoutAppDir);
    }

    [Fact]
    public void VelopackInstaller_StageBlockReason_Precedence_AndReadOnlyMapping()
    {
        var metadata = CreateMetadata("1.4.2");

        // NotInstalled beats Elevated and ReadOnlyLocation.
        var notInstalled = new VelopackInstaller(
            metadata,
            () => new StubManager(isInstalled: false),
            isElevated: () => true,
            stageBlockOverride: _ => UpdateStageBlockReason.ReadOnlyLocation);
        Assert.False(notInstalled.IsAvailable);
        Assert.Equal(UpdateStageBlockReason.NotInstalled, notInstalled.StageBlockReason);
        Assert.False(notInstalled.CanStage);

        // Elevated (e.g. Linux root euid == 0) beats ReadOnlyLocation.
        var rootElevated = new VelopackInstaller(
            metadata,
            () => new StubManager(isInstalled: true),
            isElevated: () => LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: true, getEuidOverride: () => 0u),
            stageBlockOverride: _ => UpdateStageBlockReason.ReadOnlyLocation);
        Assert.True(rootElevated.IsAvailable);
        Assert.Equal(UpdateStageBlockReason.Elevated, rootElevated.StageBlockReason);
        Assert.False(rootElevated.CanStage);

        // Non-root with ReadOnlyTarget or UnwritablePackagesDir maps to ReadOnlyLocation.
        foreach (var writeability in new[] { AppImageWriteability.ReadOnlyTarget, AppImageWriteability.UnwritablePackagesDir })
        {
            var readOnly = new VelopackInstaller(
                metadata,
                () => new StubManager(isInstalled: true),
                isElevated: () => LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: true, getEuidOverride: () => 1000u),
                stageBlockOverride: _ => writeability is AppImageWriteability.ReadOnlyTarget or AppImageWriteability.UnwritablePackagesDir
                    ? UpdateStageBlockReason.ReadOnlyLocation
                    : null);
            Assert.True(readOnly.IsAvailable);
            Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, readOnly.StageBlockReason);
            Assert.False(readOnly.CanStage);
        }

        // Non-root + Writable maps to None / CanStage == true.
        var writable = new VelopackInstaller(
            metadata,
            () => new StubManager(isInstalled: true),
            isElevated: () => LinuxAppImageUpdatePolicy.IsRootUser(isLinuxOverride: true, getEuidOverride: () => 1000u),
            stageBlockOverride: _ => null);
        Assert.Equal(UpdateStageBlockReason.None, writable.StageBlockReason);
        Assert.True(writable.CanStage);
    }

    [Fact]
    public async Task AssessLinuxStageBlock_AndHasAppImageLaunchContext_BlockMidSessionDeletedAppImage()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. HasAppImageLaunchContext detects mounted AppImage launch layout even when $APPIMAGE no longer exists on disk.
        Assert.True(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
            appImagePath: "/home/u/deleted/Hakata.AppImage",
            appDirPath: "/tmp/.mount_Hakata",
            isLinuxOverride: true));
        Assert.True(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
            appImagePath: "/home/u/deleted/Hakata.AppImage",
            appDirPath: null,
            isLinuxOverride: true));

        Assert.False(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
            appImagePath: "/home/u/Hakata.AppImage",
            appDirPath: "/tmp/.mount_Hakata",
            isLinuxOverride: false));
        Assert.False(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/usr/bin/hakata",
            appImagePath: "/home/u/Hakata.AppImage",
            appDirPath: null,
            isLinuxOverride: true));
        Assert.False(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/home/u/Hakata.AppImage",
            appImagePath: "/home/u/Hakata.AppImage",
            appDirPath: "/tmp/.mount_Hakata",
            isLinuxOverride: true));
        Assert.False(LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
            processPath: "/tmp/.mount_Hakata/usr/bin/hakata",
            appImagePath: "relative/Hakata.AppImage",
            appDirPath: "/tmp/.mount_Hakata",
            isLinuxOverride: true));

        // 2. AssessLinuxStageBlock distinguishes deleted/moved AppImage (NotAppImage + HasAppImageLaunchContext)
        // from normal non-AppImage Linux runs (NotAppImage + !HasAppImageLaunchContext).
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, VelopackInstaller.AssessLinuxStageBlock(
            "/var/tmp/velopack/Hakata/packages",
            _ => AppImageWriteability.NotAppImage,
            () => true));
        Assert.Null(VelopackInstaller.AssessLinuxStageBlock(
            "/var/tmp/velopack/Hakata/packages",
            _ => AppImageWriteability.NotAppImage,
            () => false));
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, VelopackInstaller.AssessLinuxStageBlock(
            "/var/tmp/velopack/Hakata/packages",
            _ => AppImageWriteability.ReadOnlyTarget,
            () => true));
        Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, VelopackInstaller.AssessLinuxStageBlock(
            "/var/tmp/velopack/Hakata/packages",
            _ => AppImageWriteability.UnwritablePackagesDir,
            () => true));
        Assert.Null(VelopackInstaller.AssessLinuxStageBlock(
            "/var/tmp/velopack/Hakata/packages",
            _ => AppImageWriteability.Writable,
            () => true));

        // 3. End-to-end mid-session deletion test with real UpdateManager + VelopackInstaller.
        var root = CreateTempDir("hakata-middelete-");
        var feedDir = Path.Combine(root, "feed");
        Directory.CreateDirectory(feedDir);
        try
        {
            var asset = CreateNupkgAsset(feedDir, "Hakata-1.5.0-linux-full.nupkg", "1.5.0");
            WriteFeedJson(feedDir, "linux", asset);

            var (locator, packagesDir) = CreateLinuxLocator(Path.Combine(root, "app"), "1.4.2");
            var manager = new UpdateManager(new SimpleFileSource(new DirectoryInfo(feedDir)), new UpdateOptions { ExplicitChannel = null }, locator);
            var spy = new SpyUpdateManagerAdapter(manager, packagesDir);

            const string appImagePath = "/home/u/Applications/Hakata.AppImage";
            const string appDirPath = "/tmp/.mount_Hakata";
            const string processPath = "/tmp/.mount_Hakata/usr/bin/hakata";
            var appImageExists = true;

            var installer = new VelopackInstaller(
                CreateMetadata("1.4.2"),
                () => spy,
                isElevated: () => false,
                packagesDirOverride: packagesDir,
                stageBlockOverride: pkgDir => VelopackInstaller.AssessLinuxStageBlock(
                    pkgDir,
                    dir => LinuxAppImageUpdatePolicy.AssessWriteability(
                        appImagePath: appImagePath,
                        appDirPath: appDirPath,
                        processPath: processPath,
                        packagesDir: dir,
                        isLinuxOverride: true,
                        fileExists: _ => appImageExists,
                        isSymlink: _ => false,
                        isDirWritable: _ => true,
                        isFileWritable: _ => true),
                    () => LinuxAppImageUpdatePolicy.HasAppImageLaunchContext(
                        processPath: processPath,
                        appImagePath: appImagePath,
                        appDirPath: appDirPath,
                        isLinuxOverride: true)));

            Assert.Equal(UpdateStageBlockReason.None, installer.StageBlockReason);
            Assert.True(installer.CanStage);
            Assert.Equal("1.5.0", await installer.DownloadAsync(new Progress<double>(), ct));
            Assert.True(installer.HasPendingUpdate);

            // User deletes or moves $APPIMAGE before clicking Restart.
            appImageExists = false;
            Assert.Equal(UpdateStageBlockReason.ReadOnlyLocation, installer.StageBlockReason);
            Assert.False(installer.CanStage);
            Assert.False(installer.WaitExitThenApply());
            Assert.Empty(spy.WaitExitCalls);
            Assert.Null(await installer.DownloadAsync(new Progress<double>(), ct));
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    [Fact]
    public void ResolveDefaultPackagesDir_ReadsSqVersionManifestAndFallsBackSafely()
    {
        var root = CreateTempDir("hakata-sqver-");
        try
        {
            var binDir = Path.Combine(root, "usr", "bin");
            Directory.CreateDirectory(binDir);
            var exePath = Path.Combine(binDir, "hakata");

            // Missing sq.version -> fallbackAppId without creating directories.
            Assert.Equal("/var/tmp/velopack/Hakata/packages", LinuxAppImageUpdatePolicy.ResolveDefaultPackagesDir(exePath));

            // Valid sq.version beside processPath -> uses manifest Id.
            var sqPath = Path.Combine(binDir, "sq.version");
            File.WriteAllText(sqPath, "<package><metadata><id>HakataCustom</id><version>1.4.2</version></metadata></package>", Encoding.UTF8);
            Assert.Equal("/var/tmp/velopack/HakataCustom/packages", LinuxAppImageUpdatePolicy.ResolveDefaultPackagesDir(exePath));

            // Unsafe path-traversal Id in sq.version -> falls back safely.
            File.WriteAllText(sqPath, "<package><metadata><id>../evil</id><version>1.4.2</version></metadata></package>", Encoding.UTF8);
            Assert.Equal("/var/tmp/velopack/Hakata/packages", LinuxAppImageUpdatePolicy.ResolveDefaultPackagesDir(exePath));

            // Malformed XML -> falls back safely without throwing.
            File.WriteAllText(sqPath, "not xml at all", Encoding.UTF8);
            Assert.Equal("/var/tmp/velopack/Hakata/packages", LinuxAppImageUpdatePolicy.ResolveDefaultPackagesDir(exePath));

            Assert.False(Directory.Exists(Path.Combine(root, "var")));
        }
        finally
        {
            DeleteDirQuietly(root);
        }
    }

    #endregion

    #region 3. UpdateViewModel InfoReadOnly State & Headless UpdaterWindow

    [Fact]
    public void UpdateViewModel_InfoReadOnly_ExposesExpectedPropertiesAndLinkGuard()
    {
        var metadata = CreateMetadata("1.4.2");
        var trustedResp = new UpdateResponse(
            "1.5.0",
            "https://github.com/regularentropy/hakata/releases/tag/v1.5.0",
            "## Fixes\n- AppImage self-update");
        var installer = new StubStageBlockInstaller(UpdateStageBlockReason.ReadOnlyLocation);

        string? ignoredTag = null;
        using var vm = new UpdateViewModel(trustedResp, metadata, installer, ignore: tag => ignoredTag = tag);

        Assert.Equal(UpdateViewState.InfoReadOnly, vm.State);
        Assert.True(vm.HasStateText);
        Assert.False(string.IsNullOrWhiteSpace(vm.StateText));
        Assert.Equal(Loc.T("VM_Update_StateInfoReadOnly"), vm.StateText);
        Assert.False(vm.ShowDownload);
        Assert.False(vm.CanDownload);
        Assert.False(vm.ShowRestart);
        Assert.False(vm.ShowProgress);
        Assert.True(vm.IsOpenLinkEnabled);
        Assert.True(vm.CanIgnoreOrDiscard);
        Assert.Equal(Loc.T("VM_Update_Ignore"), vm.IgnoreText);
        Assert.Equal(Loc.T("Common_Close"), vm.CloseButtonText);

        var closeCount = 0;
        vm.CloseRequested += () => closeCount++;
        vm.IgnoreOrDiscardCommand.Execute(null);
        Assert.Equal("1.5.0", ignoredTag);
        Assert.Equal(1, closeCount);

        var untrustedResp = new UpdateResponse("1.5.0", "https://evil.example.invalid/r", "notes");
        using var untrustedVm = new UpdateViewModel(untrustedResp, metadata, installer);
        Assert.Equal(UpdateViewState.InfoReadOnly, untrustedVm.State);
        Assert.False(untrustedVm.IsOpenLinkEnabled);
    }

    [AvaloniaFact]
    public void UpdaterWindow_InfoReadOnly_RendersCleanlyAndSupportsIgnore()
    {
        var metadata = CreateMetadata("1.4.2");
        var resp = new UpdateResponse(
            "1.5.0",
            "https://github.com/regularentropy/hakata/releases/tag/v1.5.0",
            "## Linux\n- AppImage read-only state");
        string? ignored = null;
        var vm = new UpdateViewModel(
            resp,
            metadata,
            new StubStageBlockInstaller(UpdateStageBlockReason.ReadOnlyLocation),
            ignore: t => ignored = t);

        var window = new UpdaterWindow(vm);
        window.Show();
        Pump(10);
        try
        {
            var stateBlock = window.FindControl<TextBlock>("StateTextBlock");
            Assert.NotNull(stateBlock);
            Assert.True(stateBlock.IsVisible);
            Assert.Equal(vm.StateText, stateBlock.Text);
            Assert.DoesNotContain("error", stateBlock.Classes);

            var progressBar = VisualExtensions.GetVisualDescendants(window).OfType<ProgressBar>().Single();
            Assert.False(progressBar.IsVisible);

            var downloadBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<IconButton>()
                .Single(b => b.Command == vm.DownloadCommand);
            Assert.False(downloadBtn.IsVisible);

            var restartBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<IconButton>()
                .Single(b => b.Command == vm.RestartCommand);
            Assert.False(restartBtn.IsVisible);

            var releasePageBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<IconButton>()
                .Single(b => b.Command == vm.OpenUpdateLinkCommand);
            Assert.True(releasePageBtn.IsEnabled);

            var ignoreBtn = VisualExtensions.GetVisualDescendants(window)
                .OfType<Button>()
                .Single(b => b.Command == vm.IgnoreOrDiscardCommand);
            Assert.True(ignoreBtn.IsEnabled);

            ignoreBtn.Command!.Execute(ignoreBtn.CommandParameter);
            Pump(4);
            Assert.Equal("1.5.0", ignored);
        }
        finally
        {
            if (window.IsVisible) window.Close();
        }
    }

    [AvaloniaFact]
    public void Localization_InfoReadOnlyAndAboutHelp_PresentAcrossAllSevenLocales()
    {
        var prev = Loc.Instance.CurrentCode;
        try
        {
            foreach (var code in AllLocaleCodes)
            {
                Loc.Instance.Apply(code);
                Pump(2);
                var readOnlyText = Loc.T("VM_Update_StateInfoReadOnly");
                var aboutHelpText = Loc.T("Settings_About_Help");
                Assert.False(string.IsNullOrWhiteSpace(readOnlyText), $"Empty VM_Update_StateInfoReadOnly for {code}");
                Assert.False(string.IsNullOrWhiteSpace(aboutHelpText), $"Empty Settings_About_Help for {code}");
                Assert.NotEqual("VM_Update_StateInfoReadOnly", readOnlyText);
                Assert.NotEqual("Settings_About_Help", aboutHelpText);
            }
        }
        finally
        {
            Loc.Instance.Apply(prev);
            Pump(2);
        }
    }

    #endregion

    #region 4. Program.ShouldAutoApplyPendingUpdate Guard Cases

    [Theory]
    [InlineData("--veloapp-install")]
    [InlineData("--veloapp-updated")]
    [InlineData("--VELOAPP-UPDATED")]
    [InlineData("--squirrel-updated")]
    public void ShouldAutoApplyPendingUpdate_VelopackAndSquirrelHooks_AlwaysReturnTrue(string hookArg)
    {
        var result = Program.ShouldAutoApplyPendingUpdate(
            args: [hookArg, "1.5.0"],
            envHome: "/tmp/home",
            isGuardHeld: _ => true,
            isLinuxRootOrReadOnlyAppImage: () => true);

        Assert.True(result);
    }

    [Fact]
    public void ShouldAutoApplyPendingUpdate_QuickTranslate_AlwaysReturnsFalse()
    {
        var result = Program.ShouldAutoApplyPendingUpdate(
            args: ["--profile", "work", "--quick-translate"],
            envHome: null,
            baseDir: "/tmp/base",
            isGuardHeld: _ => false,
            resolveActiveDir: (_, _) => "/tmp/base/profiles/default",
            parseProfileArg: _ => "work",
            profileDirOf: (_, _) => "/tmp/base/profiles/work",
            listProfiles: _ => [new Profiles.ProfileEntry("default", "/tmp/base/profiles/default", true)],
            isLinuxRootOrReadOnlyAppImage: () => false);

        Assert.False(result);
    }

    [Fact]
    public void ShouldAutoApplyPendingUpdate_EnvHomeAndProfileGuards_PreventRaces()
    {
        // envHome held -> false; envHome free -> true.
        Assert.False(Program.ShouldAutoApplyPendingUpdate(
            args: [],
            envHome: "/tmp/hakata-env-home",
            isGuardHeld: d => d == "/tmp/hakata-env-home",
            isLinuxRootOrReadOnlyAppImage: () => false));

        Assert.True(Program.ShouldAutoApplyPendingUpdate(
            args: [],
            envHome: "/tmp/hakata-env-home",
            isGuardHeld: _ => false,
            isLinuxRootOrReadOnlyAppImage: () => false));

        const string defaultDir = "/tmp/base/profiles/default";
        const string workDir = "/tmp/base/profiles/work";
        var entries = new Profiles.ProfileEntry[]
        {
            new("default", defaultDir, true),
            new("work", workDir, false),
        };

        // Launching --profile work while default profile is running -> false.
        Assert.False(Program.ShouldAutoApplyPendingUpdate(
            args: ["--profile", "work"],
            envHome: null,
            baseDir: "/tmp/base",
            isGuardHeld: d => d == defaultDir,
            resolveActiveDir: (_, _) => defaultDir,
            parseProfileArg: _ => "work",
            profileDirOf: (_, name) => name == "work" ? workDir : null,
            listProfiles: _ => entries,
            isLinuxRootOrReadOnlyAppImage: () => false));

        // Unknown --profile nope falls back to active profile; if active is held -> false.
        Assert.False(Program.ShouldAutoApplyPendingUpdate(
            args: ["--profile", "nope"],
            envHome: null,
            baseDir: "/tmp/base",
            isGuardHeld: d => d == defaultDir,
            resolveActiveDir: (_, _) => defaultDir,
            parseProfileArg: _ => "nope",
            profileDirOf: (_, _) => null,
            listProfiles: _ => entries,
            isLinuxRootOrReadOnlyAppImage: () => false));

        // Linux root or read-only AppImage -> false even with no held guards.
        Assert.False(Program.ShouldAutoApplyPendingUpdate(
            args: [],
            envHome: null,
            baseDir: "/tmp/base",
            isGuardHeld: _ => false,
            resolveActiveDir: (_, _) => defaultDir,
            parseProfileArg: _ => null,
            profileDirOf: (_, _) => null,
            listProfiles: _ => entries,
            isLinuxRootOrReadOnlyAppImage: () => true));

        // Clean normal launch -> true.
        Assert.True(Program.ShouldAutoApplyPendingUpdate(
            args: ["--minimized"],
            envHome: null,
            baseDir: "/tmp/base",
            isGuardHeld: _ => false,
            resolveActiveDir: (_, _) => defaultDir,
            parseProfileArg: _ => null,
            profileDirOf: (_, _) => null,
            listProfiles: _ => entries,
            isLinuxRootOrReadOnlyAppImage: () => false));
    }

    [Fact]
    public void ShouldAutoApplyPendingUpdate_RealProfilesLayout_DoesNotCreateDirectories()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hakata-autoapply-base-" + Guid.NewGuid().ToString("n"));
        try
        {
            var defaultDir = Path.Combine(baseDir, "profiles", "default");
            var workDir = Path.Combine(baseDir, "profiles", "work");
            var heldDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { defaultDir };

            // Even before directories exist on disk, Profiles.List/ResolveActiveDir returns defaultDir without creating it.
            Assert.False(Program.ShouldAutoApplyPendingUpdate(
                args: ["--profile", "work"],
                envHome: null,
                baseDir: baseDir,
                isGuardHeld: heldDirs.Contains,
                isLinuxRootOrReadOnlyAppImage: () => false));

            Assert.False(Directory.Exists(baseDir));
            Assert.False(Directory.Exists(workDir));

            Assert.True(Program.ShouldAutoApplyPendingUpdate(
                args: [],
                envHome: null,
                baseDir: baseDir,
                isGuardHeld: _ => false,
                isLinuxRootOrReadOnlyAppImage: () => false));

            Assert.False(Directory.Exists(baseDir));
        }
        finally
        {
            DeleteDirQuietly(baseDir);
        }
    }

    #endregion

    #region 5. CI Workflow Invariants

    [Fact]
    public void ReleaseWorkflow_LinuxAppImagePackaging_AndOtherPlatformsRemainIntact()
    {
        var repoRoot = FindRepoRoot();
        var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "build-self-contained.yml");
        Assert.True(File.Exists(workflowPath), $"Missing workflow: {workflowPath}");
        var yaml = File.ReadAllText(workflowPath);

        var linuxSection = ExtractTopLevelJobSection(yaml, "build-linux", "build-macos");
        Assert.Contains("runs-on: ubuntu-latest", linuxSection);
        Assert.Contains("dotnet tool install --global vpk --version 1.2.161", linuxSection);

        // Clean stale release artifacts before packing.
        Assert.Contains("rm -f ./Releases/*.AppImage ./Releases/RELEASES* ./Releases/releases*.json ./Releases/Hakata-\"$ver\"-*.nupkg", linuxSection);
        var cleanIdx = linuxSection.IndexOf("rm -f ./Releases/*.AppImage", StringComparison.Ordinal);
        var packIdx = linuxSection.IndexOf("vpk pack --packId Hakata", StringComparison.Ordinal);
        Assert.True(cleanIdx > 0 && packIdx > cleanIdx, "Stale release metadata cleanup must run before vpk pack.");

        // vpk pack flags stay aligned across jobs and do not pass --packTitle or alter channel from default linux.
        Assert.Contains("vpk pack --packId Hakata --packVersion \"$ver\" --packDir ./publish/linux-x64 --mainExe hakata --icon src/hakata/Assets/app.png", linuxSection);
        Assert.DoesNotContain("--packTitle", linuxSection);

        // Staging validates AppImage non-empty/executable/ELF magic and releases.linux.json SHA256 asset entry.
        Assert.Contains("feed=\"./Releases/releases.linux.json\"", linuxSection);
        Assert.Contains("\\x7fELF", linuxSection);
        Assert.Contains("[0-9a-fA-F]{64}", linuxSection);
        Assert.Contains("python3 -c", linuxSection);
        Assert.Contains("name: release-linux-x64", linuxSection);
        Assert.Contains("name: linux-x64", linuxSection);

        // Windows, macOS, and release jobs remain intact.
        var winSection = ExtractTopLevelJobSection(yaml, "build-windows", "build-linux");
        Assert.Contains("runs-on: windows-latest", winSection);
        Assert.Contains("*-Setup.exe", winSection);

        var macSection = ExtractTopLevelJobSection(yaml, "build-macos", "release");
        Assert.Contains("runs-on: macos-latest", macSection);
        Assert.Contains("hakata.entitlements", macSection);

        var releaseSection = ExtractTopLevelJobSection(yaml, "release", null);
        Assert.Matches(@"needs:\s*\[\s*build-windows\s*,\s*build-linux\s*,\s*build-macos\s*\]", releaseSection);
        Assert.Contains("./stage/linux-x64/*.AppImage", releaseSection);
        Assert.Contains("./stage/linux-x64/releases.linux.json", releaseSection);
        Assert.Contains("./stage/linux-x64/*.nupkg", releaseSection);
        Assert.Contains("SHA256SUMS.txt", releaseSection);
    }

    #endregion

    #region Helpers

    static AppMetadata CreateMetadata(string version) => new()
    {
        Author = "regularentropy",
        RepositoryName = "hakata",
        APILink = "https://api.github.com/repos/regularentropy/hakata/releases/latest",
        Version = SemanticVersion.Parse(version),
    };

    static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(path);
        return path;
    }

    static void DeleteDirQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }

    static (TestVelopackLocator Locator, string PackagesDir) CreateLinuxLocator(string root, string version)
    {
        var packagesDir = Path.Combine(root, "packages");
        var appDir = Path.Combine(root, "current");
        Directory.CreateDirectory(packagesDir);
        Directory.CreateDirectory(appDir);
        var locator = new TestVelopackLocator(
            appId: "Hakata",
            version: version,
            packagesDir: packagesDir,
            appDir: appDir,
            rootDir: root,
            updateExe: Path.Combine(root, "UpdateNix"),
            channel: "linux");
        return (locator, packagesDir);
    }

    static VelopackAsset CreateNupkgAsset(string feedDir, string fileName, string version)
    {
        var fullPath = Path.Combine(feedDir, fileName);
        using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Hakata.nuspec");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write($"<package><metadata><id>Hakata</id><version>{version}</version></metadata></package>");
        }

        var bytes = File.ReadAllBytes(fullPath);
        return new VelopackAsset
        {
            PackageId = "Hakata",
            Version = SemanticVersion.Parse(version),
            Type = VelopackAssetType.Full,
            FileName = fileName,
            SHA1 = Convert.ToHexString(SHA1.HashData(bytes)),
            SHA256 = Convert.ToHexString(SHA256.HashData(bytes)),
            Size = bytes.Length,
        };
    }

    static void WriteFeedJson(string feedDir, string channel, VelopackAsset asset)
    {
        var feedPath = Path.Combine(feedDir, GetVeloReleaseIndexName(channel));
        var json = $$"""
        {
          "Assets": [
            {
              "PackageId": "{{asset.PackageId}}",
              "Version": "{{asset.Version}}",
              "Type": "Full",
              "FileName": "{{asset.FileName}}",
              "SHA1": "{{asset.SHA1}}",
              "SHA256": "{{asset.SHA256}}",
              "Size": {{asset.Size}}
            }
          ]
        }
        """;
        File.WriteAllText(feedPath, json, Encoding.UTF8);
    }

    static string GetVeloReleaseIndexName(string channel) =>
        InvokeCoreUtil("GetVeloReleaseIndexName", channel);

    static string GetReleasesFileName(string channel) =>
        InvokeCoreUtil("GetReleasesFileName", channel);

    static string InvokeCoreUtil(string methodName, string channel)
    {
        var coreUtil = typeof(UpdateManager).Assembly.GetType("Velopack.Util.CoreUtil", throwOnError: true)!;
        var method = coreUtil.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, [typeof(string)])!;
        return (string)method.Invoke(null, [channel])!;
    }

    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "hakata.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing hakata.sln.");
    }

    static string ExtractTopLevelJobSection(string yaml, string jobName, string? nextJobName)
    {
        var startMarker = $"\n  {jobName}:";
        var start = yaml.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0 && yaml.StartsWith($"  {jobName}:", StringComparison.Ordinal))
            start = 0;
        Assert.True(start >= 0, $"Workflow is missing job '{jobName}'.");

        if (nextJobName is null)
            return yaml[start..];

        var end = yaml.IndexOf($"\n  {nextJobName}:", start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Workflow is missing job '{nextJobName}' after '{jobName}'.");
        return yaml[start..end];
    }

    static HttpResponseMessage JsonOk(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    sealed class RecordingProgress : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = new();
        public void Report(double value) => Values.Enqueue(value);
    }

    sealed class SpyUpdateManagerAdapter(UpdateManager manager, string packagesDir) : IVelopackManager
    {
        public List<(bool Silent, bool Restart)> WaitExitCalls { get; } = [];
        public bool IsInstalled => manager.IsInstalled;
        public bool HasPendingUpdate => manager.UpdatePendingRestart is not null;
        public string? PendingVersion => manager.UpdatePendingRestart?.Version.ToString();
        public string? PendingFileName => manager.UpdatePendingRestart?.FileName;
        public string? PackagesDir => packagesDir;

        public async Task<VelopackRelease?> CheckForUpdatesAsync()
        {
            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            return info is null ? null : new VelopackRelease(info.TargetFullRelease.Version.ToString(), info);
        }

        public Task DownloadUpdatesAsync(VelopackRelease release, Action<int> progress, CancellationToken cancellationToken)
        {
            if (release.Payload is not UpdateInfo info)
                throw new InvalidOperationException("Invalid Velopack release handle.");
            return manager.DownloadUpdatesAsync(info, progress, cancellationToken);
        }

        public void WaitExitThenApplyPending(bool silent, bool restart)
        {
            if (manager.UpdatePendingRestart is null)
                throw new InvalidOperationException("No pending update to apply.");
            WaitExitCalls.Add((silent, restart));
        }
    }

    sealed class ThrowingAccessorsManager(
        Func<string?> packagesDirFactory,
        Func<bool> hasPendingFactory,
        Func<string?> pendingVersionFactory,
        Func<string?> pendingFileNameFactory) : IVelopackManager
    {
        public bool IsInstalled => true;
        public bool HasPendingUpdate => hasPendingFactory();
        public string? PendingVersion => pendingVersionFactory();
        public string? PendingFileName => pendingFileNameFactory();
        public string? PackagesDir => packagesDirFactory();

        public Task<VelopackRelease?> CheckForUpdatesAsync() => Task.FromResult<VelopackRelease?>(null);
        public Task DownloadUpdatesAsync(VelopackRelease release, Action<int> progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public void WaitExitThenApplyPending(bool silent, bool restart) { }
    }

    sealed class StubManager(bool isInstalled) : IVelopackManager
    {
        public bool IsInstalled => isInstalled;
        public bool HasPendingUpdate => false;
        public string? PendingVersion => null;
        public string? PendingFileName => null;
        public string? PackagesDir => "/var/tmp/velopack/Hakata/packages";
        public Task<VelopackRelease?> CheckForUpdatesAsync() => Task.FromResult<VelopackRelease?>(null);
        public Task DownloadUpdatesAsync(VelopackRelease release, Action<int> progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public void WaitExitThenApplyPending(bool silent, bool restart) { }
    }

    sealed class StubStageBlockInstaller(UpdateStageBlockReason reason) : IUpdateInstaller
    {
        public bool IsAvailable => reason != UpdateStageBlockReason.NotInstalled;
        public bool CanStage => reason == UpdateStageBlockReason.None;
        public UpdateStageBlockReason StageBlockReason => reason;
        public bool HasPendingUpdate => false;
        public string? PendingVersion => null;
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
        public bool WaitExitThenApply() => false;
        public UpdateOutcome DiscardPending() => UpdateOutcome.NothingToDo;
    }

    sealed class ThrowingCheckInstaller(UpdateStageBlockReason reason, Func<Exception> exceptionFactory) : IUpdateInstaller
    {
        public bool IsAvailable => true;
        public bool CanStage => reason == UpdateStageBlockReason.None;
        public UpdateStageBlockReason StageBlockReason => reason;
        public bool HasPendingUpdate => false;
        public string? PendingVersion => null;
        public Task<string?> CheckAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<string?>(exceptionFactory());
        public Task<string?> DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
        public bool WaitExitThenApply() => false;
        public UpdateOutcome DiscardPending() => UpdateOutcome.NothingToDo;
    }

    sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    #endregion
}
