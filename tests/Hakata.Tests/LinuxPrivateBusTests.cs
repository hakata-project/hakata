using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Services;
using Tmds.DBus.Protocol;
using Xunit;

namespace Hakata;

/// <summary>
/// The real D-Bus code of the KDE support on a private bus, never on the session bus of the desktop.
/// Skipped without dbus-daemon.
/// </summary>
public sealed class LinuxPrivateBusTests
{
    static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Two Hakata instances share the bus name that the KWin script calls.</summary>
    [Fact]
    public async Task KWinHostName_IsPassedOnBetweenInstances()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bus = PrivateBus.TryStart();
        Assert.SkipWhen(bus is null, "dbus-daemon is not installed.");
        using var first = new LiveKWinScriptingTransport(bus.Address);
        using var second = new LiveKWinScriptingTransport(bus.Address);

        for (var round = 0; round < 3; round++)
        {
            await AcquireAsync(first, ct);
            var waiting = AcquireAsync(second, ct);
            await Task.Delay(100, ct); // long enough for several attempts
            Assert.False(waiting.IsCompleted, "both instances own the name");

            await first.ReleaseHostAsync(ct);
            await waiting.WaitAsync(HangTimeout, ct);
            await second.ReleaseHostAsync(ct);
        }
    }

    static Task AcquireAsync(LiveKWinScriptingTransport transport, CancellationToken ct) =>
        transport.AcquireHostAsync(() => KWinBridgeCommand.Empty, _ => { }, (_, _, _) => { }, ct);

    [Fact]
    public async Task KWinBridge_RunsTheScriptAndReadsItsAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bus = PrivateBus.TryStart();
        Assert.SkipWhen(bus is null, "dbus-daemon is not installed.");
        using var kwinConnection = new DBusConnection(bus.Address);
        await kwinConnection.ConnectAsync();
        var kwin = new FakeKWin(kwinConnection);
        kwinConnection.AddMethodHandler(kwin);
        await kwinConnection.RequestNameAsync("org.kde.KWin", RequestNameOptions.None);
        var bridge = new KWinScriptBridge(
            () => new LiveKWinScriptingTransport(bus.Address),
            () => true,
            key => key == "XDG_CURRENT_DESKTOP" ? "KDE" : null,
            () => "/opt/hakata/main.js",
            popupRule: new KWinPopupRule((_, _, _) => Task.FromResult<string?>("")));

        Assert.Equal(new ShellWindow(0x0123456789abcdef, IsHakata: false, "kate"), await bridge.GetActiveWindowAsync(ct));
        Assert.True(await bridge.PlaceNearPointerAsync("Quick Translate", 12, 18, ct));
        Assert.True(await bridge.PlaceNearPointerAsync("Hakata status", 12, 18, ct));
        Assert.Equal(2, kwin.Scripts.Count);

        // The popup's script unloads itself, so the next script gets the number of the toast's script.
        kwin.Scripts.RemoveAt(0);
        Assert.Equal(0, kwin.StartCalls);
        Assert.True(await bridge.SetAboveAsync("Quick Translate", true, ct));
        Assert.Equal(1, kwin.StartCalls);

        Assert.Equal(
            ["active '' 0 0", "place 'Quick Translate' 12 18", "place 'Hakata status' 12 18", "pin 'Quick Translate' 0 0"],
            kwin.TakenCommands);
        Assert.Equal("/opt/hakata/main.js", kwin.LoadedFile);
        Assert.Single(kwin.Scripts);
        Assert.True(await WaitForAsync(() => kwin.WasReconfigured, ct), "KWin was not told about the new rule");
    }

    static async Task<bool> WaitForAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 50 && !condition(); attempt++)
            await Task.Delay(20, ct);
        return condition();
    }

    /// <summary>A dbus-daemon of its own that stops with the test.</summary>
    sealed class PrivateBus : IDisposable
    {
        readonly Process process;

        PrivateBus(Process process, string address)
        {
            this.process = process;
            Address = address;
        }

        public string Address { get; }

        public static PrivateBus? TryStart()
        {
            var startInfo = new ProcessStartInfo("dbus-daemon", ["--session", "--nofork", "--print-address"])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            try
            {
                var process = Process.Start(startInfo)!;
                return new PrivateBus(process, process.StandardOutput.ReadLine() ?? "");
            }
            catch (Win32Exception)
            {
                return null;
            }
        }

        public void Dispose()
        {
            process.Kill();
            process.Dispose();
        }
    }

    /// <summary>KWin's scripting service. "Running" a script makes the same D-Bus calls as main.js.</summary>
    sealed class FakeKWin(DBusConnection connection) : IPathMethodHandler
    {
        public sealed class LoadedScript(string pluginName, int number)
        {
            public string PluginName => pluginName;
            public int Number => number;
            public bool IsRunning;
        }

        public string? LoadedFile { get; private set; }
        public List<LoadedScript> Scripts { get; } = [];
        public List<string> TakenCommands { get; } = [];
        public int StartCalls { get; private set; }
        public bool WasReconfigured { get; private set; }
        public string Path => "/";
        public bool HandlesChildPaths => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var request = context.Request;
            switch ($"{request.InterfaceAsString}.{request.MemberAsString}")
            {
                case "org.kde.kwin.Scripting.loadScript":
                    var reader = request.GetBodyReader();
                    LoadedFile = reader.ReadString();
                    // As in KWin: the number may belong to another script already.
                    var script = new LoadedScript(reader.ReadString(), Scripts.Count);
                    Scripts.Add(script);
                    using (var writer = context.CreateReplyWriter("i"))
                    {
                        writer.WriteInt32(script.Number);
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                case "org.kde.kwin.Scripting.unloadScript":
                    var pluginName = request.GetBodyReader().ReadString();
                    var count = Scripts.RemoveAll(loaded => loaded.PluginName == pluginName);
                    using (var writer = context.CreateReplyWriter("b"))
                    {
                        writer.WriteBool(count > 0);
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                case "org.kde.kwin.Script.run":
                    var number = int.Parse(request.PathAsString!["/Scripting/Script".Length..]);
                    RunIfNeeded(Scripts.First(loaded => loaded.Number == number));
                    ReplyEmpty(context);
                    break;
                case "org.kde.kwin.Scripting.start":
                    StartCalls++;
                    foreach (var loaded in Scripts.ToArray())
                        RunIfNeeded(loaded);
                    ReplyEmpty(context);
                    break;
                case "org.kde.KWin.supportInformation":
                    using (var writer = context.CreateReplyWriter("s"))
                    {
                        writer.WriteString("KWin Support Information:\n\nVersion\n=======\nKWin version: 6.4.0\nQt Version: 6.9.0\n");
                        context.Reply(writer.CreateMessage());
                    }
                    break;
                case "org.kde.KWin.reconfigure":
                    WasReconfigured = true; // KWin never answers this one
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
            return ValueTask.CompletedTask;
        }

        static void ReplyEmpty(MethodContext context)
        {
            using var writer = context.CreateReplyWriter(null);
            context.Reply(writer.CreateMessage());
        }

        /// <summary>The script sends its first call before KWin answers "run".</summary>
        void RunIfNeeded(LoadedScript script)
        {
            if (script.IsRunning)
                return;
            script.IsRunning = true;
            _ = RunScriptAsync();
        }

        async Task RunScriptAsync()
        {
            var action = await connection.CallMethodAsync(CreateHostCall("TakeCommand"), (message, _) =>
            {
                var reader = message.GetBodyReader();
                var action = reader.ReadString();
                TakenCommands.Add($"{action} '{reader.ReadString()}' {reader.ReadInt32()} {reader.ReadInt32()}");
                Assert.StartsWith("hakata_kwin_", reader.ReadString());
                return action;
            }, null);

            if (action == "active")
                await connection.CallMethodAsync(CreateHostCall("ReportActiveWindow", "0123456789abcdef", false, "kate"));
            else
                await connection.CallMethodAsync(CreateHostCall("ReportResult", true));
        }

        MessageBuffer CreateHostCall(string method, params object[] arguments)
        {
            const string host = "io.github.regularentropy.Hakata.KWinHost";
            var signature = string.Concat(arguments.Select(argument => argument is string ? "s" : "b"));
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                host, "/io/github/regularentropy/Hakata/KWinHost", host, method, signature.Length == 0 ? null : signature);
            foreach (var argument in arguments)
            {
                if (argument is string text)
                    writer.WriteString(text);
                else
                    writer.WriteBool((bool)argument);
            }
            return writer.CreateMessage();
        }
    }
}
