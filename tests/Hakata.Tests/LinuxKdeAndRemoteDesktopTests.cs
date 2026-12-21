using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
        public bool ScriptFindsWindow = true;
        public KWinBridgeCommand? TakenCommand;

        public Task<bool> NameHasOwnerAsync(CancellationToken ct)
        {
            Calls.Add("NameHasOwner");
            return Task.FromResult(HasOwner);
        }

        public Task EnsureHostRegisteredAsync(Func<KWinBridgeCommand> takeCommand, Action<bool> reportResult, CancellationToken ct)
        {
            Calls.Add("EnsureHost");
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
            TakenCommand = TakeCommand?.Invoke();
            ReportResult?.Invoke(ScriptFindsWindow);
            return Task.CompletedTask;
        }

        public Task<bool> UnloadScriptAsync(string pluginName, CancellationToken ct)
        {
            Calls.Add($"Unload:{pluginName}");
            return Task.FromResult(true);
        }

        public void Dispose() { }
    }

    sealed class FakeRemoteDesktopTransport : IRemoteDesktopPortalTransport
    {
        public bool Available = true;
        public ObjectPath? SessionPath = new("/org/freedesktop/portal/desktop/session/1/s1");
        public uint SelectResponse;
        public uint StartResponse;
        public string? ReturnedToken = "rotated-token-2";
        public string? LastPassedRestoreToken;
        public readonly List<string> Calls = [];
        public readonly List<(int Keysym, uint State)> KeyEvents = [];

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

        public Task<(uint Response, string? RestoreToken)> StartSessionAsync(ObjectPath sessionHandle, string parentWindow, string handleToken, CancellationToken ct)
        {
            Calls.Add("Start");
            return Task.FromResult((StartResponse, ReturnedToken));
        }

        public Task NotifyKeyboardKeysymAsync(ObjectPath sessionHandle, int keysym, uint state, CancellationToken ct)
        {
            KeyEvents.Add((keysym, state));
            return Task.CompletedTask;
        }

        public Task CloseSessionAsync(ObjectPath sessionHandle, CancellationToken ct)
        {
            Calls.Add("Close");
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    sealed class InMemoryTokenStore(string? initial = null) : IRemoteDesktopTokenStore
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
        Assert.Equal("EnsureHost", fake.Calls[1]);
        Assert.StartsWith("Load:", fake.Calls[2]);
        Assert.Equal("Run:42", fake.Calls[3]);
        Assert.StartsWith("Unload:", fake.Calls[4]);
        Assert.Equal(scriptPath, fake.LastLoadedPath);
        Assert.Equal(new KWinBridgeCommand("pin", "Quick Translate", 0, 0), fake.TakenCommand);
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
        Assert.StartsWith("Unload:", fake.Calls[^1]);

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
        Assert.Single(fake.Calls);

        clock += KWinScriptBridge.UnavailableCacheDuration + TimeSpan.FromSeconds(1);
        fake.HasOwner = true;
        Assert.True(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18));
        Assert.Equal(new KWinBridgeCommand("place", "Quick Translate", 12, 18), fake.TakenCommand);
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
        Assert.Equal((XdgPortalRemoteDesktopClient.KeysymControlL, 1u), fake.KeyEvents[0]);
        Assert.Equal((XdgPortalRemoteDesktopClient.KeysymLowerV, 1u), fake.KeyEvents[1]);
        Assert.Equal((XdgPortalRemoteDesktopClient.KeysymLowerV, 0u), fake.KeyEvents[2]);
        Assert.Equal((XdgPortalRemoteDesktopClient.KeysymControlL, 0u), fake.KeyEvents[3]);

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
