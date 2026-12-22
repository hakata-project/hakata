using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;
using Hakata.Services;
using Tmds.DBus.Protocol;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Hakata;

public sealed class LinuxKdeAndRemoteDesktopTests
{
    sealed class FakeKWinTransport : IKWinScriptingTransport
    {
        public bool HasOwner = true;
        public int NextScriptId = 42;
        public readonly List<string> Calls = [];
        public string? LastLoadedPath;
        public Func<KWinBridgeCommand>? TakeCommand;
        public Action<bool>? ReportResult;
        public Action<string, bool, string>? ReportActiveWindow;
        public string ActiveAppId = "";
        public string ActiveWindowId = "";
        public bool ActiveWindowIsHakata;
        public bool ScriptFindsWindow = true;
        public KWinBridgeCommand? TakenCommand;

        public Task<bool> NameHasOwnerAsync(CancellationToken ct)
        {
            Calls.Add("NameHasOwner");
            return Task.FromResult(HasOwner);
        }

        public Exception? RunFailure;
        public bool ScriptAnswers = true;

        public Task ReleaseHostAsync(CancellationToken ct)
        {
            Calls.Add("ReleaseHost");
            return Task.CompletedTask;
        }

        public Task AcquireHostAsync(
            Func<KWinBridgeCommand> takeCommand,
            Action<bool> reportResult,
            Action<string, bool, string> reportActiveWindow,
            CancellationToken ct)
        {
            ReportActiveWindow = reportActiveWindow;
            Calls.Add("AcquireHost");
            TakeCommand = takeCommand;
            ReportResult = reportResult;
            return Task.CompletedTask;
        }

        public Task<int> LoadScriptAsync(string filePath, string pluginName, CancellationToken ct)
        {
            Calls.Add($"Load:{pluginName}");
            LastLoadedPath = filePath;
            return Task.FromResult(NextScriptId);
        }

        public Task RunScriptAsync(int scriptId, CancellationToken ct)
        {
            Calls.Add($"Run:{scriptId}");
            if (RunFailure is not null)
                throw RunFailure;
            if (!ScriptAnswers)
                return Task.CompletedTask;
            TakenCommand = TakeCommand?.Invoke();
            if (TakenCommand is { Action: "active" })
                ReportActiveWindow?.Invoke(ActiveWindowId, ActiveWindowIsHakata, ActiveAppId);
            else
                ReportResult?.Invoke(ScriptFindsWindow);
            return Task.CompletedTask;
        }

        public Task StartScriptsAsync(CancellationToken ct)
        {
            Calls.Add("Start");
            return Task.CompletedTask;
        }

        public Version? KWinVersion;

        public Task<Version?> GetVersionAsync(CancellationToken ct) => Task.FromResult(KWinVersion);

        public Task ReconfigureAsync(CancellationToken ct)
        {
            Calls.Add("Reconfigure");
            return Task.CompletedTask;
        }

        public Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct)
        {
            Calls.Add($"Unload:{pluginName}");
            return Task.FromResult(true);
        }

        public void Dispose() => Calls.Add("Dispose");
    }

    internal sealed class FakeRemoteDesktopTransport : IRemoteDesktopPortalTransport
    {
        public bool Available = true;
        public ObjectPath? SessionPath = new("/org/freedesktop/portal/desktop/session/1/s1");
        public uint SelectResponse;
        public uint StartResponse;
        public string? ReturnedToken = "rotated-token-2";
        public string? LastPassedRestoreToken;
        public readonly List<string> Calls = [];
        public readonly List<(string Kind, int Key, uint State)> KeyEvents = [];

        public Task<bool> ProbeAvailabilityAsync(CancellationToken ct)
        {
            Calls.Add("Probe");
            return Task.FromResult(Available);
        }

        public Task<ObjectPath?> CreateSessionAsync(string handleToken, string sessionHandleToken, CancellationToken ct)
        {
            Calls.Add("CreateSession");
            return Task.FromResult(SessionPath);
        }

        public Task<uint> SelectKeyboardDeviceAsync(ObjectPath sessionHandle, string handleToken, string? restoreToken, CancellationToken ct)
        {
            Calls.Add("SelectDevices");
            LastPassedRestoreToken = restoreToken;
            return Task.FromResult(SelectResponse);
        }

        public TaskCompletionSource? OpenDialog; // set = the permission dialog waits for the user

        public async Task<(uint Response, string? RestoreToken)> StartSessionAsync(ObjectPath sessionHandle, string parentWindow, string handleToken, CancellationToken ct)
        {
            Calls.Add("Start");
            if (OpenDialog is not null)
                await OpenDialog.Task.WaitAsync(ct);
            return (StartResponse, ReturnedToken);
        }

        public Task NotifyKeyboardKeysymAsync(ObjectPath sessionHandle, int keysym, uint state, CancellationToken ct)
        {
            KeyEvents.Add(("keysym", keysym, state));
            return Task.CompletedTask;
        }

        public Task NotifyKeyboardKeycodeAsync(ObjectPath sessionHandle, int keycode, uint state, CancellationToken ct)
        {
            KeyEvents.Add(("keycode", keycode, state));
            return Task.CompletedTask;
        }

        public Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct)
        {
            Calls.Add("Close");
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    internal sealed class InMemoryTokenStore(string? initial = null) : IRemoteDesktopTokenStore
    {
        public string? Value = initial;
        public int Cleared;

        public string? Read() => Value;
        public void Write(string token) => Value = token;
        public void Clear()
        {
            Cleared++;
            Value = null;
        }
    }

    static Func<string, string?> DesktopEnv(string desktop) => key => key switch
    {
        "XDG_CURRENT_DESKTOP" => desktop,
        "XDG_RUNTIME_DIR" => Path.GetTempPath(),
        _ => null,
    };

    [Theory]
    [InlineData("KDE", true)]
    [InlineData("ubuntu:KDE", true)]
    [InlineData("plasma", true)]
    [InlineData("ubuntu:GNOME", false)]
    [InlineData("sway", false)]
    [InlineData("", false)]
    public void IsKdeDesktop_MatchesExpectedEnvironments(string desktop, bool expected) =>
        Assert.Equal(expected, KWinScriptBridge.IsKdeDesktop(DesktopEnv(desktop)));

    [Fact]
    public async Task KWinScriptBridge_SkipsWhenNotWaylandNotKdeOrScriptMissing()
    {
        var calls = 0;
        var nonWayland = new KWinScriptBridge(() => { calls++; return new FakeKWinTransport(); }, () => false, DesktopEnv("KDE"), () => "/tmp/main.js");
        Assert.False(await nonWayland.SetAboveAsync("Quick Translate", true));
        Assert.False(await nonWayland.PlaceNearPointerAsync("Quick Translate", 12, 18));

        var gnome = new KWinScriptBridge(() => { calls++; return new FakeKWinTransport(); }, () => true, DesktopEnv("ubuntu:GNOME"), () => "/tmp/main.js");
        Assert.False(await gnome.SetAboveAsync("Quick Translate", true));

        var missingScript = new KWinScriptBridge(() => { calls++; return new FakeKWinTransport(); }, () => true, DesktopEnv("KDE"), () => null);
        Assert.False(await missingScript.SetAboveAsync("Quick Translate", true));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task KWinScriptBridge_DispatchesCommandToPackagedScriptAndUnloads()
    {
        var fake = new FakeKWinTransport();
        const string scriptPath = "/home/user/.local/share/kwin/scripts/hakata-kwin-bridge/contents/code/main.js";
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => scriptPath);

        Assert.True(await bridge.SetAboveAsync("Quick Translate", true));
        Assert.Equal("NameHasOwner", fake.Calls[0]);
        Assert.Equal("AcquireHost", fake.Calls[1]);
        Assert.StartsWith("Load:", fake.Calls[2]);
        Assert.Equal("Run:42", fake.Calls[3]);
        Assert.StartsWith("Unload:", fake.Calls[4]);
        Assert.Equal("ReleaseHost", fake.Calls[5]);
        Assert.Equal(scriptPath, fake.LastLoadedPath);
        Assert.Equal(new KWinBridgeCommand("pin", "Quick Translate", 0, 0), fake.TakenCommand!.Value with { PluginName = "" });
        // One-shot consumption: second read is empty.
        Assert.Equal(KWinBridgeCommand.Empty, bridge.TakePendingCommand());
        Assert.Null(await bridge.GetSelectionTextAsync("clipboard"));
        Assert.False(await bridge.SendPasteAsync());
    }

    [Fact]
    public async Task KWinScriptBridge_ReturnsFalseWhenScriptDoesNotFindWindow()
    {
        var fake = new FakeKWinTransport { ScriptFindsWindow = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.False(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18));
        Assert.StartsWith("Unload:", fake.Calls[^2]);

        // A not-yet-mapped window is not an outage: the next attempt goes through.
        fake.ScriptFindsWindow = true;
        Assert.True(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18));
    }

    [Fact]
    public async Task KWinScriptBridge_CachesUnavailableWhenOwnerMissing()
    {
        var fake = new FakeKWinTransport { HasOwner = false };
        var clock = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js", () => clock);

        Assert.False(await bridge.SetAboveAsync("Quick Translate", true));
        Assert.False(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18));
        Assert.Equal(["NameHasOwner", "ReleaseHost"], fake.Calls); // the second request did not touch the bus

        clock += KWinScriptBridge.UnavailableCacheDuration + TimeSpan.FromSeconds(1);
        fake.HasOwner = true;
        Assert.True(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18));
        Assert.Equal(new KWinBridgeCommand("place", "Quick Translate", 12, 18), fake.TakenCommand!.Value with { PluginName = "" });
    }

    [Fact]
    public async Task KWinScriptBridge_LeavesTheScriptLoaded_ThatFollowsAWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new FakeKWinTransport { ScriptFindsWindow = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.False(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18, ct)); // not there yet
        Assert.Contains(fake.Calls, call => call.StartsWith("Unload:"));

        fake.Calls.Clear();
        fake.ScriptFindsWindow = true;
        Assert.True(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.DoesNotContain(fake.Calls, call => call.StartsWith("Unload:"));
    }

    static KWinPopupRule CreatePopupRule(Dictionary<string, string> config) => new((tool, arguments, _) =>
    {
        Assert.Equal(["--file", "kwinrulesrc", "--group", arguments[3], "--key", arguments[5]], arguments.Take(6));
        var key = $"{arguments[3]}/{arguments[5]}";
        if (tool == "kwriteconfig6")
            config[key] = arguments[6];
        return Task.FromResult<string?>(tool == "kreadconfig6" ? config.GetValueOrDefault(key) + "\n" : "");
    });

    [Theory]
    [InlineData("mine,other", "mine,other,hakata-quick-translate")]
    [InlineData("", "hakata-quick-translate")]
    public async Task KWinPopupRule_IsAddedToTheListOfTheUser(string list, string expectedList)
    {
        var ct = TestContext.Current.CancellationToken;
        var config = new Dictionary<string, string> { ["General/rules"] = list };
        var rule = CreatePopupRule(config);

        Assert.True(await rule.EnsureAsync(new Version(6, 7, 5), ct));
        Assert.Equal(expectedList, config["General/rules"]);
        Assert.Equal("popup", config["hakata-quick-translate/layer"]);

        config["hakata-quick-translate/layer"] = "above"; // changed by the user
        Assert.False(await rule.EnsureAsync(new Version(6, 7, 5), ct));
        Assert.Equal("above", config["hakata-quick-translate/layer"]);

        config["hakata-quick-translate/title"] = "Quick Translate"; // from another version of Hakata
        Assert.True(await rule.EnsureAsync(new Version(6, 7, 5), ct));
        Assert.Equal(KWinPopupRule.TitlePattern, config["hakata-quick-translate/title"]);
        Assert.Equal(expectedList, config["General/rules"]);
    }

    /// <summary>
    /// KWin 6.8 takes a file with "rules" for one from an older version, and deletes all rules that are not in there.
    /// </summary>
    [Theory]
    [InlineData("6.8.4", "mine,other")]
    [InlineData("6.8.0", "")]
    [InlineData("6.7.80", "")] // development version of 6.8
    public async Task KWinPopupRule_LeavesTheNewListAlone(string kwinVersion, string order)
    {
        var ct = TestContext.Current.CancellationToken;
        var config = new Dictionary<string, string> { ["General/Order"] = order };
        var rule = CreatePopupRule(config);

        Assert.True(await rule.EnsureAsync(Version.Parse(kwinVersion), ct));
        Assert.Equal("popup", config["hakata-quick-translate/layer"]);
        Assert.Equal(["General/Order"], config.Keys.Where(key => key.StartsWith("General/")));
        Assert.Equal(order, config["General/Order"]);
        Assert.False(await rule.EnsureAsync(Version.Parse(kwinVersion), ct));
    }

    [Theory]
    [InlineData("6.7.5", "mine,other")] // updated to 6.8, but not logged in again
    [InlineData("6.7.5", null)] // could not be read
    [InlineData("6.0.5", "")]
    public async Task KWinPopupRule_ChangesNothing_WhenTheSettingsMayNotFitKWin(string kwinVersion, string? order)
    {
        var writes = 0;
        var rule = new KWinPopupRule((tool, arguments, _) =>
        {
            if (tool == "kwriteconfig6")
                writes++;
            return Task.FromResult(arguments[5] == "Order" ? order : "");
        });

        Assert.False(await rule.EnsureAsync(Version.Parse(kwinVersion), TestContext.Current.CancellationToken));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void KWinPopupRule_MatchesPopupAndToast_InEveryLanguage()
    {
        string[] titles = ["Quick Translate", "Быстрый перевод", "Traduction rapide", "Traducción rápida", "Hakata status"];
        foreach (var title in titles)
            Assert.Matches(KWinPopupRule.TitlePattern, title);
        Assert.DoesNotMatch(KWinPopupRule.TitlePattern, "Hakata");
    }

    [Fact]
    public async Task KWinPopupRule_DoesNothing_WithoutKdesConfigTools()
    {
        var calls = 0;
        var rule = new KWinPopupRule((_, _, _) =>
        {
            calls++;
            return Task.FromResult<string?>(null);
        });

        Assert.False(await rule.EnsureAsync(new Version(6, 4), TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("6.4.0", true)]
    [InlineData(null, false)] // unknown: better no rule than a damaged file
    public async Task KWinScriptBridge_Pin_AddsTheRuleOnce_AndUnpinDoesNot(string? kwinVersion, bool isAdded)
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new FakeKWinTransport { KWinVersion = kwinVersion is null ? null : Version.Parse(kwinVersion) };
        var config = new Dictionary<string, string>();
        var bridge = new KWinScriptBridge(
            () => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js", popupRule: CreatePopupRule(config));

        Assert.True(await bridge.SetAboveAsync("Quick Translate", false, ct));
        Assert.Empty(config);
        Assert.True(await bridge.SetAboveAsync("Quick Translate", true, ct));
        Assert.True(await bridge.SetAboveAsync("Quick Translate", true, ct));
        Assert.Equal(isAdded, config.Count > 0);
        Assert.Equal(isAdded ? 1 : 0, fake.Calls.Count(call => call == "Reconfigure"));
    }

    [Fact]
    public async Task KWinScriptBridge_FailedMessage_DoesNotStopThePaste()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new FakeKWinTransport { ScriptAnswers = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.False(await bridge.ShowOverFullScreenAsync("Translating", ct));

        fake.RunFailure = new TimeoutException("KWin hangs");
        Assert.False(await bridge.ShowOverFullScreenAsync("Translating", ct));

        fake.RunFailure = null;
        fake.ScriptAnswers = true;
        Assert.True(await bridge.FocusWindowAsync(42, activateWindow: false, ct));
    }

    [Fact]
    public void LinuxAppNames_ReadsTheNameFromTheDesktopFile()
    {
        var dataHome = Directory.CreateTempSubdirectory("hakata-apps").FullName;
        try
        {
            var apps = Directory.CreateDirectory(Path.Combine(dataHome, "applications")).FullName;
            File.WriteAllText(Path.Combine(apps, "org.kde.kate.desktop"),
                "[Desktop Entry]\nName=Kate\nName[ru]=Кейт\nName[pt_BR]=Kate BR\n[Desktop Action new]\nName=New Window\n");
            File.WriteAllText(Path.Combine(apps, "gimp.desktop"), "[Desktop Entry]\nName=GIMP\n");
            File.WriteAllText(Path.Combine(apps, "code-url-handler.desktop"),
                "[Desktop Entry]\nName=Code - URL Handler\nStartupWMClass=Code\nNoDisplay=true\n");
            File.WriteAllText(Path.Combine(apps, "org.telegram.desktop.desktop"), "[Desktop Entry]\nName=Telegram\n");
            File.WriteAllText(Path.Combine(apps, "helper.desktop"),
                "[Desktop Entry]\nName=Opens links\nStartupWMClass=only-hidden\nNoDisplay=true\n");
            File.WriteAllText(Path.Combine(apps, "vscode.desktop"), "[Desktop Entry]\nName=VS Code\nStartupWMClass=code\n");

            string? Resolve(string appId, string culture = "en-US") => LinuxAppNames.Resolve(
                appId, key => key is "XDG_DATA_HOME" or "XDG_DATA_DIRS" ? dataHome : null, new CultureInfo(culture));

            Assert.Equal("Kate", Resolve("org.kde.kate"));
            Assert.Equal("Кейт", Resolve("org.kde.kate", "ru-RU"));
            Assert.Equal("Kate BR", Resolve("org.kde.kate", "pt-BR"));
            Assert.Equal("Telegram", Resolve("org.telegram.desktop"));
            Assert.Equal("GIMP", Resolve("Gimp")); // window class of an X11 app
            Assert.Equal("VS Code", Resolve("Code"));
            Assert.Null(Resolve("steam_app_570"));
            Assert.Null(Resolve("org.example.Unknown"));
            Assert.Equal("only-hidden", Resolve("only-hidden"));
            Assert.Equal("some-app", Resolve("some-app"));
            Assert.Null(Resolve(""));
        }
        finally
        {
            Directory.Delete(dataHome, recursive: true);
        }
    }

    [Theory]
    [InlineData("0123456789abcdef", false, 0x0123456789abcdeful)]
    [InlineData("00000000000000ff", true, 255ul)]
    [InlineData("", false, 0ul)] // no window has focus
    public async Task KWinScriptBridge_ReportsActiveWindow(string reportedId, bool isHakata, ulong expectedId)
    {
        var fake = new FakeKWinTransport { ActiveWindowId = reportedId, ActiveWindowIsHakata = isHakata, ActiveAppId = "kate" };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        var active = await bridge.GetActiveWindowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new ShellWindow(expectedId, isHakata, "kate"), active);
        Assert.Equal("active", fake.TakenCommand?.Action);
    }

    [Theory]
    [InlineData(true, "activate")]
    [InlineData(false, "leave-toast")]
    public async Task KWinScriptBridge_FocusWindow_SendsTheWindowIdAsHex(bool activateWindow, string expectedAction)
    {
        var fake = new FakeKWinTransport();
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.True(await bridge.FocusWindowAsync(255, activateWindow, TestContext.Current.CancellationToken));

        Assert.Equal(new KWinBridgeCommand(expectedAction, "00000000000000ff", 0, 0), fake.TakenCommand!.Value with { PluginName = "" });
    }

    [Fact]
    public async Task KWinScriptBridge_FocusWindow_RetriesThenGivesUp()
    {
        var fake = new FakeKWinTransport { ScriptFindsWindow = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.False(await bridge.FocusWindowAsync(255, activateWindow: true, TestContext.Current.CancellationToken));

        Assert.Equal(KWinScriptBridge.FocusAttempts, fake.Calls.FindAll(call => call == "Run:42").Count);
    }

    [Fact]
    public async Task KWinScriptBridge_UnloadsTheScript_EvenWhenRunningItFails()
    {
        var fake = new FakeKWinTransport { RunFailure = new InvalidOperationException("no such object") };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");

        Assert.Null(await bridge.GetActiveWindowAsync(TestContext.Current.CancellationToken));

        Assert.StartsWith("Unload:", fake.Calls[^3]);
        Assert.Equal(["ReleaseHost", "Dispose"], fake.Calls[^2..]);
    }

    [Fact]
    public async Task KWinScriptBridge_SilentScript_IsNotWaitedForEveryTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new FakeKWinTransport { ScriptAnswers = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");
        Assert.Null(await bridge.GetActiveWindowAsync(ct));
        Assert.StartsWith("Unload:", fake.Calls[^2]);
        fake.Calls.Clear();

        Assert.Null(await bridge.GetActiveWindowAsync(ct));

        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task KWinScriptBridge_CancelledFocusRequest_IsNotAnOutage()
    {
        var fake = new FakeKWinTransport { ScriptFindsWindow = false };
        var bridge = new KWinScriptBridge(() => fake, () => true, DesktopEnv("KDE"), () => "/tmp/main.js");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.FocusWindowAsync(255, activateWindow: true, cts.Token));

        Assert.DoesNotContain("Dispose", fake.Calls);
        Assert.NotNull(await bridge.GetActiveWindowAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RemoteDesktopClient_GivingUpWhileTheDialogIsOpen_ClosesItAndAllowsTheNextAttempt()
    {
        var fake = new FakeRemoteDesktopTransport { OpenDialog = new TaskCompletionSource() };
        using var client = new XdgPortalRemoteDesktopClient(() => fake, () => true, new InMemoryTokenStore());
        using var cts = new CancellationTokenSource();

        var waiting = client.EnsureSessionAsync(ct: cts.Token);
        Assert.False(waiting.IsCompleted);
        await cts.CancelAsync();

        Assert.False(await waiting);
        Assert.Equal("Close", fake.Calls[^1]);
        fake.OpenDialog = null;
        Assert.True(await client.EnsureSessionAsync(ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void KWinScript_IsCopiedNextToTheApp()
    {
        var path = KWinScriptBridge.FindScriptPath();

        Assert.NotNull(path);
        Assert.StartsWith(AppContext.BaseDirectory, path);
    }

    [Fact]
    public async Task RemoteDesktopClient_OnKde_SendsVAsKeycode_ButCtrlAsKeysym()
    {
        var fake = new FakeRemoteDesktopTransport();
        using var client = new XdgPortalRemoteDesktopClient(
            () => fake, () => true, new InMemoryTokenStore(), sendVAsKeycode: true);

        Assert.True(await client.SendPasteAsync(ct: TestContext.Current.CancellationToken));

        const int controlL = XdgPortalRemoteDesktopClient.KeysymControlL;
        Assert.Equal(
            [("keysym", controlL, 1u), ("keycode", 47, 1u), ("keycode", 47, 0u), ("keysym", controlL, 0u)],
            fake.KeyEvents);
    }

    [Fact]
    public async Task RemoteDesktopClient_NonWayland_NeverCallsTransport()
    {
        var created = false;
        using var client = new XdgPortalRemoteDesktopClient(() => { created = true; return new FakeRemoteDesktopTransport(); }, () => false);
        Assert.False(await client.SendPasteAsync());
        Assert.False(created);
    }

    [Fact]
    public async Task RemoteDesktopClient_RotatesTokenReusesSessionAndRateLimits()
    {
        var fake = new FakeRemoteDesktopTransport { ReturnedToken = "new-token" };
        var store = new InMemoryTokenStore("old-token");
        var clock = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        using var client = new XdgPortalRemoteDesktopClient(() => fake, () => true, store, () => clock);

        Assert.True(await client.SendPasteAsync());
        Assert.Equal("old-token", fake.LastPassedRestoreToken);
        Assert.Equal("new-token", store.Value);
        Assert.Equal(["Probe", "CreateSession", "SelectDevices", "Start"], fake.Calls);
        Assert.Equal(4, fake.KeyEvents.Count);
        Assert.Equal(("keysym", XdgPortalRemoteDesktopClient.KeysymControlL, 1u), fake.KeyEvents[0]);
        Assert.Equal(("keysym", XdgPortalRemoteDesktopClient.KeysymLowerV, 1u), fake.KeyEvents[1]);
        Assert.Equal(("keysym", XdgPortalRemoteDesktopClient.KeysymLowerV, 0u), fake.KeyEvents[2]);
        Assert.Equal(("keysym", XdgPortalRemoteDesktopClient.KeysymControlL, 0u), fake.KeyEvents[3]);

        // Rate-limited immediately after.
        Assert.False(await client.SendPasteAsync());

        // After interval: reuses existing session without re-calling CreateSession/Start.
        clock += XdgPortalRemoteDesktopClient.PasteMinInterval + TimeSpan.FromMilliseconds(10);
        Assert.True(await client.SendPasteAsync());
        Assert.Equal(4, fake.Calls.Count);
        Assert.Equal(8, fake.KeyEvents.Count);
    }

    [Fact]
    public async Task RemoteDesktopClient_ProbeNeverPromptsAndEnsureSessionPromptsOnce()
    {
        var fake = new FakeRemoteDesktopTransport();
        var store = new InMemoryTokenStore();
        using var client = new XdgPortalRemoteDesktopClient(() => fake, () => true, store);

        Assert.True(await client.ProbeAvailabilityAsync());
        Assert.Equal(["Probe"], fake.Calls);

        Assert.True(await client.EnsureSessionAsync());
        Assert.Contains("Start", fake.Calls);
        fake.Calls.Clear();
        Assert.True(await client.EnsureSessionAsync());
        Assert.Empty(fake.Calls);

        fake.Available = false;
        using var absent = new XdgPortalRemoteDesktopClient(() => fake, () => true, new InMemoryTokenStore());
        Assert.False(await absent.ProbeAvailabilityAsync());
    }

    // On the UI thread: session changes notify any settings view model an earlier UI test left alive.
    [AvaloniaFact]
    public void RemoteDesktopPortal_MakesPasteSupportedOnWaylandWithoutShellExtension()
    {
        var before = Hakata.Infrastructure.LinuxSession.CurrentCapabilities;
        try
        {
            Hakata.Infrastructure.LinuxSession.SetShellExtensionAvailable(false);
            var caps = Hakata.Infrastructure.LinuxSession.SetRemoteDesktopPortalAvailable(true);
            if (caps.IsNativeWayland)
            {
                Assert.True(caps.CanSynthesizeInput);
                Assert.False(Hakata.Infrastructure.LinuxSession.SetRemoteDesktopPortalAvailable(false).CanSynthesizeInput);
            }
        }
        finally
        {
            Hakata.Infrastructure.LinuxSession.SetRemoteDesktopPortalAvailable(before.RemoteDesktopPortalAvailable);
            Hakata.Infrastructure.LinuxSession.SetShellExtensionAvailable(before.ShellExtensionAvailable);
        }
    }

    [Fact]
    public async Task RemoteDesktopClient_CancelBacksOffAndFailureClearsToken()
    {
        var fake = new FakeRemoteDesktopTransport { StartResponse = 1 };
        var store = new InMemoryTokenStore("saved");
        var clock = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        using var client = new XdgPortalRemoteDesktopClient(() => fake, () => true, store, () => clock);

        Assert.False(await client.SendPasteAsync());
        Assert.Equal("saved", store.Value); // cancel keeps token
        Assert.Contains("Close", fake.Calls);

        // Cooldown prevents re-prompting immediately.
        fake.Calls.Clear();
        Assert.False(await client.SendPasteAsync());
        Assert.Empty(fake.Calls);

        // Hard failure (response 2) clears stale token.
        clock += XdgPortalRemoteDesktopClient.CancelledCooldown + TimeSpan.FromSeconds(1);
        fake.StartResponse = 2;
        Assert.False(await client.SendPasteAsync());
        Assert.Equal(1, store.Cleared);
        Assert.Null(store.Value);
    }
}
