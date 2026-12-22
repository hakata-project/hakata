using System;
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
using System.Xml;
using System.Xml.Linq;
using Hakata.Services;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Xunit;

namespace Hakata.Tests;

public sealed class MacOsPackagingAndUpdateChannelTests : SelfTestBase
{
    static readonly string[] RequiredEntitlements =
    [
        "com.apple.security.cs.allow-jit",
        "com.apple.security.cs.allow-unsigned-executable-memory",
        "com.apple.security.cs.allow-dyld-environment-variables",
        "com.apple.security.cs.disable-library-validation",
        "com.apple.security.device.audio-input",
    ];

    [Fact]
    public void CoreUtil_ReleaseFilenames_AreDisjointAcrossTargets_AndDefaultOsxWouldCollide()
    {
        var channels = new[] { "win", "linux", "osx-arm64", "osx-x64" };

        var indexNames = channels.ToDictionary(c => c, GetVeloReleaseIndexName, StringComparer.Ordinal);
        var legacyNames = channels.ToDictionary(c => c, GetReleasesFileName, StringComparer.Ordinal);

        Assert.Equal("releases.win.json", indexNames["win"]);
        Assert.Equal("releases.linux.json", indexNames["linux"]);
        Assert.Equal("releases.osx-arm64.json", indexNames["osx-arm64"]);
        Assert.Equal("releases.osx-x64.json", indexNames["osx-x64"]);

        Assert.Equal("RELEASES", legacyNames["win"]);
        Assert.Equal("RELEASES-linux", legacyNames["linux"]);
        Assert.Equal("RELEASES-osx-arm64", legacyNames["osx-arm64"]);
        Assert.Equal("RELEASES-osx-x64", legacyNames["osx-x64"]);

        var allNames = indexNames.Values.Concat(legacyNames.Values).ToArray();
        Assert.Equal(allNames.Length, allNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Without explicit per-architecture --channel flags, Velopack defaults macOS to "osx".
        Assert.Equal("releases.osx.json", GetVeloReleaseIndexName("osx"));
        Assert.Equal("RELEASES-osx", GetReleasesFileName("osx"));
    }

    [Fact]
    public async Task UpdateManager_WithTestVelopackLocator_ResolvesOwnMacOsChannelAndIntegratesWithUpdateService()
    {
        Assert.Null(new UpdateOptions().ExplicitChannel);

        var root = Path.Combine(Path.GetTempPath(), "hakata-velo-channels-" + Guid.NewGuid().ToString("n"));
        var feedDir = Path.Combine(root, "feed");
        var armRoot = Path.Combine(root, "arm64");
        var x64Root = Path.Combine(root, "x64");
        Directory.CreateDirectory(feedDir);

        try
        {
            var armPackageName = "Hakata-1.5.0-osx-arm64-full.nupkg";
            var x64PackageName = "Hakata-1.6.0-osx-x64-full.nupkg";

            var armAsset = CreateNupkgAsset(feedDir, armPackageName, "1.5.0");
            var x64Asset = CreateNupkgAsset(feedDir, x64PackageName, "1.6.0");

            WriteFeedJson(feedDir, "osx-arm64", armAsset);
            WriteFeedJson(feedDir, "osx-x64", x64Asset);

            var metadata = new AppMetadata
            {
                Author = "regularentropy",
                RepositoryName = "hakata",
                APILink = "https://api.github.com/repos/regularentropy/hakata/releases/latest",
                Version = SemanticVersion.Parse("1.4.2"),
            };

            using var http = new HttpClient(new StubMessageHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/tags/v1.5.0", StringComparison.Ordinal))
                    return JsonOk("{\"tag_name\":\"v1.5.0\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.5.0\",\"body\":\"arm64 notes\"}");
                if (path.EndsWith("/tags/v1.6.0", StringComparison.Ordinal))
                    return JsonOk("{\"tag_name\":\"v1.6.0\",\"html_url\":\"https://github.com/regularentropy/hakata/releases/tag/v1.6.0\",\"body\":\"x64 notes\"}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var (armLocator, armPackagesDir) = CreateLocator(armRoot, "1.4.2", "osx-arm64");
            var (x64Locator, x64PackagesDir) = CreateLocator(x64Root, "1.4.2", "osx-x64");

            var source = new SimpleFileSource(new DirectoryInfo(feedDir));
            var options = new UpdateOptions { ExplicitChannel = null };

            var armManager = new UpdateManager(source, options, armLocator);
            var x64Manager = new UpdateManager(source, options, x64Locator);

            var armRawCheck = await armManager.CheckForUpdatesAsync();
            var x64RawCheck = await x64Manager.CheckForUpdatesAsync();
            Assert.NotNull(armRawCheck);
            Assert.NotNull(x64RawCheck);
            Assert.Equal(armPackageName, armRawCheck.TargetFullRelease.FileName);
            Assert.Equal(x64PackageName, x64RawCheck.TargetFullRelease.FileName);

            var armInstaller = new VelopackInstaller(
                metadata,
                () => new TestUpdateManagerAdapter(armManager, armPackagesDir),
                isElevated: () => false,
                packagesDirOverride: armPackagesDir);

            var x64Installer = new VelopackInstaller(
                metadata,
                () => new TestUpdateManagerAdapter(x64Manager, x64PackagesDir),
                isElevated: () => false,
                packagesDirOverride: x64PackagesDir);

            Assert.True(armInstaller.IsAvailable);
            Assert.True(x64Installer.IsAvailable);

            var armUpdate = await new UpdateService(metadata, http, armInstaller).CheckForUpdates(TestContext.Current.CancellationToken);
            var x64Update = await new UpdateService(metadata, http, x64Installer).CheckForUpdates(TestContext.Current.CancellationToken);

            Assert.NotNull(armUpdate);
            Assert.Equal("1.5.0", armUpdate.Tag);
            Assert.Equal("https://github.com/regularentropy/hakata/releases/tag/v1.5.0", armUpdate.Url);
            Assert.Equal("arm64 notes", armUpdate.ReleaseNotes);

            Assert.NotNull(x64Update);
            Assert.Equal("1.6.0", x64Update.Tag);
            Assert.Equal("https://github.com/regularentropy/hakata/releases/tag/v1.6.0", x64Update.Url);
            Assert.Equal("x64 notes", x64Update.ReleaseNotes);

            var downloadedVersion = await armInstaller.DownloadAsync(new Progress<double>(), TestContext.Current.CancellationToken);
            Assert.Equal("1.5.0", downloadedVersion);
            Assert.True(File.Exists(Path.Combine(armPackagesDir, armPackageName)));
            Assert.False(File.Exists(Path.Combine(armPackagesDir, x64PackageName)));

            // An arm64 build already on 1.5.0 must stay current even when osx-x64 offers 1.6.0 in the same feed folder.
            var (currentArmLocator, currentArmPackagesDir) = CreateLocator(Path.Combine(root, "arm64-current"), "1.5.0", "osx-arm64");
            var currentArmManager = new UpdateManager(source, options, currentArmLocator);
            var currentArmInstaller = new VelopackInstaller(
                metadata,
                () => new TestUpdateManagerAdapter(currentArmManager, currentArmPackagesDir),
                isElevated: () => false,
                packagesDirOverride: currentArmPackagesDir);

            Assert.Null(await new UpdateService(metadata, http, currentArmInstaller).CheckForUpdates(TestContext.Current.CancellationToken));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }
    }

    [Fact]
    public void MacOsPackagingMetadata_InfoPlistEntitlementsAndIcon_AreValidAndComplete()
    {
        var repoRoot = FindRepoRoot();

        var iconPngPath = Path.Combine(repoRoot, "src", "hakata", "Assets", "app.png");
        Assert.True(File.Exists(iconPngPath), $"Missing icon source PNG: {iconPngPath}");
        var pngHeader = File.ReadAllBytes(iconPngPath);
        Assert.True(pngHeader.Length > 8 && pngHeader[0] == 0x89 && pngHeader[1] == 0x50 && pngHeader[2] == 0x4E && pngHeader[3] == 0x47,
            "app.png must be a valid PNG image.");

        var plistPath = Path.Combine(repoRoot, "src", "hakata", "Packaging", "macos", "Info.plist");
        Assert.True(File.Exists(plistPath), $"Missing Info.plist: {plistPath}");
        var plistEntries = ReadPlistDict(plistPath);

        Assert.Equal("app.icns", plistEntries["CFBundleIconFile"].Value);
        Assert.Equal("hakata", plistEntries["CFBundleExecutable"].Value);
        Assert.Equal("dev.hakata.app", plistEntries["CFBundleIdentifier"].Value);
        Assert.Equal("Hakata", plistEntries["CFBundleName"].Value);
        Assert.Equal("Hakata", plistEntries["CFBundleDisplayName"].Value);
        Assert.Equal("APPL", plistEntries["CFBundlePackageType"].Value);
        Assert.False(string.IsNullOrWhiteSpace(plistEntries["CFBundleShortVersionString"].Value));
        Assert.False(string.IsNullOrWhiteSpace(plistEntries["CFBundleVersion"].Value));
        Assert.False(string.IsNullOrWhiteSpace(plistEntries["NSMicrophoneUsageDescription"].Value));
        Assert.Equal("true", plistEntries["NSHighResolutionCapable"].Name.LocalName);

        var entitlementsPath = Path.Combine(repoRoot, "src", "hakata", "Packaging", "macos", "hakata.entitlements");
        Assert.True(File.Exists(entitlementsPath), $"Missing entitlements file: {entitlementsPath}");
        var entitlements = ReadPlistDict(entitlementsPath);

        Assert.False(entitlements.ContainsKey("com.apple.security.app-sandbox"),
            "App Sandbox must remain disabled so Velopack can update the bundle.");

        foreach (var key in RequiredEntitlements)
        {
            Assert.True(entitlements.TryGetValue(key, out var val), $"Missing entitlement key: {key}");
            Assert.Equal("true", val.Name.LocalName);
        }

        Assert.Equal(RequiredEntitlements.Length, entitlements.Count);
    }

    [Fact]
    public void ReleaseWorkflow_ConfiguresDisjointMacOsChannelsSigningAndCollisionChecks()
    {
        var repoRoot = FindRepoRoot();
        var workflowsDir = Path.Combine(repoRoot, ".github", "workflows");

        Assert.False(File.Exists(Path.Combine(workflowsDir, "ci.yml")), "Separate ci.yml must not exist.");

        var workflowPath = Path.Combine(workflowsDir, "build-self-contained.yml");
        Assert.True(File.Exists(workflowPath), $"Missing workflow: {workflowPath}");
        var yaml = File.ReadAllText(workflowPath);

        Assert.Contains("workflow_dispatch:", yaml);
        Assert.DoesNotContain("\n  push:", yaml);
        Assert.DoesNotContain("\n  pull_request:", yaml);

        var vpkInstalls = Regex.Matches(yaml, @"dotnet tool install --global vpk --version (\S+)");
        Assert.Equal(3, vpkInstalls.Count);
        foreach (Match m in vpkInstalls)
            Assert.Equal("1.2.161", m.Groups[1].Value);

        var macOsSection = ExtractTopLevelJobSection(yaml, "build-macos", "release");
        Assert.Contains("runs-on: macos-latest", macOsSection);
        Assert.Matches(@"rid:\s*\[\s*osx-arm64\s*,\s*osx-x64\s*\]", macOsSection);
        Assert.Contains("iconutil -c icns", macOsSection);
        Assert.Contains("sips -z", macOsSection);
        Assert.Contains("src/hakata/Assets/app.png", macOsSection);
        Assert.Contains("src/hakata/Packaging/macos/Info.plist", macOsSection);
        Assert.Contains("PlistBuddy", macOsSection);
        Assert.Contains("CFBundleShortVersionString", macOsSection);
        Assert.Contains("CFBundleVersion", macOsSection);
        Assert.Contains("codesign --force --sign - --entitlements src/hakata/Packaging/macos/hakata.entitlements", macOsSection);

        Assert.Matches(@"vpk download github[^\r\n]*--channel\s+""?\$\{\{\s*matrix\.rid\s*\}\}""?", macOsSection);
        Assert.Matches(@"vpk pack[^\r\n]*--channel\s+""?\$\{\{\s*matrix\.rid\s*\}\}""?", macOsSection);
        Assert.Matches(@"vpk pack[^\r\n]*--runtime\s+""?\$\{\{\s*matrix\.rid\s*\}\}""?", macOsSection);
        Assert.DoesNotContain("--signAppIdentity", macOsSection);
        Assert.DoesNotContain("--signInstallIdentity", macOsSection);
        Assert.DoesNotContain("--notaryProfile", macOsSection);
        Assert.Contains("releases.osx.json", macOsSection);
        Assert.Contains("name: release-${{ matrix.rid }}", macOsSection);
        Assert.Contains("name: ${{ matrix.rid }}", macOsSection);

        var releaseSection = ExtractTopLevelJobSection(yaml, "release", null);
        Assert.Matches(@"needs:\s*\[\s*build-windows\s*,\s*build-linux\s*,\s*build-macos\s*\]", releaseSection);
        Assert.Contains("name: release-win-x64", releaseSection);
        Assert.Contains("name: release-linux-x64", releaseSection);
        Assert.Contains("name: release-osx-arm64", releaseSection);
        Assert.Contains("name: release-osx-x64", releaseSection);
        Assert.Contains("./stage/win-x64", releaseSection);
        Assert.Contains("./stage/linux-x64", releaseSection);
        Assert.Contains("./stage/osx-arm64", releaseSection);
        Assert.Contains("./stage/osx-x64", releaseSection);
        Assert.Contains("Hakata-osx-arm64-Setup.pkg", releaseSection);
        Assert.Contains("Hakata-osx-arm64-Portable.zip", releaseSection);
        Assert.Contains("releases.osx-arm64.json", releaseSection);
        Assert.Contains("Hakata-osx-x64-Setup.pkg", releaseSection);
        Assert.Contains("Hakata-osx-x64-Portable.zip", releaseSection);
        Assert.Contains("releases.osx-x64.json", releaseSection);
        Assert.Contains("Duplicate filename across release artifacts", releaseSection);
        Assert.Contains("SHA256SUMS.txt", releaseSection);
        Assert.Contains("draft=true", releaseSection);
        Assert.Contains("make_latest=false", releaseSection);
        Assert.Contains("--clobber", releaseSection);

        var collisionIdx = releaseSection.IndexOf("Duplicate filename across release artifacts", StringComparison.Ordinal);
        var shaIdx = releaseSection.IndexOf("sha256sum", StringComparison.Ordinal);
        Assert.True(collisionIdx > 0 && shaIdx > collisionIdx,
            "Collision check must run before generating SHA256SUMS.txt.");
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

    static Dictionary<string, XElement> ReadPlistDict(string path)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var reader = XmlReader.Create(path, settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root;
        Assert.NotNull(root);
        Assert.Equal("plist", root.Name.LocalName);
        var dict = root.Element("dict");
        Assert.NotNull(dict);

        var children = dict.Elements().ToList();
        Assert.True(children.Count % 2 == 0, $"Plist dict in {path} must contain key/value pairs.");

        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var i = 0; i < children.Count; i += 2)
        {
            Assert.Equal("key", children[i].Name.LocalName);
            map[children[i].Value] = children[i + 1];
        }
        return map;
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

    static (TestVelopackLocator Locator, string PackagesDir) CreateLocator(string root, string version, string channel)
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
            updateExe: Path.Combine(root, "UpdateMac"),
            channel: channel);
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

    static HttpResponseMessage JsonOk(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    sealed class TestUpdateManagerAdapter(UpdateManager manager, string packagesDir) : IVelopackManager
    {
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
            if (manager.UpdatePendingRestart is not { } pending)
                throw new InvalidOperationException("No pending update to apply.");
            manager.WaitExitThenApplyUpdates(pending, silent: silent, restart: restart);
        }
    }

    sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
