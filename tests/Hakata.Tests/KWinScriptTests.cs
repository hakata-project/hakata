using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Hakata.Services;
using Xunit;

namespace Hakata;

/// <summary>Runs the real KWin script in Node.js against a stand-in for the KWin API. Skipped without Node.js.</summary>
public sealed class KWinScriptTests
{
    [Fact]
    public async Task Script_CarriesOutEveryCommand()
    {
        var script = KWinScriptBridge.FindScriptPath();
        Assert.NotNull(script);
        var checks = Path.Combine(AppContext.BaseDirectory, "KWinScript", "main.test.js");

        using var node = StartNode(checks, script);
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
