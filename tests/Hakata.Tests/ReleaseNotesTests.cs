using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Velopack;
using Xunit;

namespace Hakata.Tests;

/// <summary>How release notes are read, and when they open by themselves after an update.</summary>
public sealed class ReleaseNotesTests
{
    static NoteRun Single(string markdown) => Assert.Single(Assert.Single(ReleaseNotesFormatter.Parse(markdown)).Runs);

    [Fact]
    public void ListsKeepNestingNumbersAndContinuations()
    {
        var lines = ReleaseNotesFormatter.Parse("- one\n  - inner\n    - deep\n  more inner\n- two\n\n1. first\n2. second\n   its detail");

        Assert.Equal([("•", 0), ("•", 1), ("•", 2), ("•", 0)],
            lines.TakeWhile(l => l.Kind == NoteLineKind.Bullet).Select(l => (l.Marker, l.Level)));
        Assert.Equal(["1.", "2."], lines.Where(l => l.Marker != "•").Select(l => l.Marker));
        Assert.Equal("second\nits detail", string.Concat(lines[^1].Runs.Select(r => r.Text)));
    }

    [Fact]
    public void CodeBlocksAreKeptAsWritten()
    {
        var lines = ReleaseNotesFormatter.Parse("```bash\n# not a heading\n- **not** a list\n```\nafter");

        Assert.Equal([NoteLineKind.Code, NoteLineKind.Paragraph], lines.Select(l => l.Kind));
        Assert.Equal("# not a heading\n- **not** a list", Assert.Single(lines[0].Runs).Text);
        Assert.Equal(NoteLineKind.Code, Assert.Single(ReleaseNotesFormatter.Parse("```\nnever closed")).Kind);
        // a block on one line is inline code and must not swallow what follows
        Assert.Equal([NoteLineKind.Paragraph, NoteLineKind.Heading],
            ReleaseNotesFormatter.Parse("```npm i```\n## Next").Select(l => l.Kind));
    }

    [Fact]
    public void QuotesAndCalloutsAreMarked()
    {
        var lines = ReleaseNotesFormatter.Parse("> [!WARNING]\n> back up **first**\n\nplain");

        Assert.True(lines[0] is { Quoted: true } && lines[0].Runs[0] is { Text: "Warning", Bold: true });
        Assert.True(lines[1].Quoted);
        Assert.False(lines[^1].Quoted);
        // an empty quoted line does not end the quote, and code inside it belongs to it
        Assert.All(ReleaseNotesFormatter.Parse("> a\n>\n> ```\n> code\n> ```\n> b"), l => Assert.True(l.Quoted));
    }

    [Fact]
    public void EmphasisNestsAndLeavesNamesAlone()
    {
        Assert.Equal(new NoteRun("x", Bold: true, Italic: true), Single("***x***"));
        Assert.Equal(new NoteRun("x", Strike: true), Single("~~x~~"));
        Assert.Equal(new NoteRun("a_b", Code: true), Single("`a_b`"));
        Assert.Equal(new NoteRun("npm i", Code: true), Single("```npm i```"));
        Assert.Equal(new NoteRun("docs", Bold: true, Url: "https://example.com/d"), Single("**[docs](https://example.com/d)**"));
        Assert.Equal(new NoteRun("docs", Url: "https://example.com/d"), Single("[`docs`](https://example.com/d)"));
        Assert.Equal(new NoteRun("settings_backup_file and 2 * 3 * 4"), Single("settings_backup_file and 2 * 3 * 4"));
        Assert.Equal("*kept*", ReleaseNotesFormatter.ToPlainText(@"\*kept\*"));
    }

    [Theory]
    [InlineData("https://github.com/a/b/pull/12", "#12")]
    [InlineData("https://github.com/a/b/issues/7", "#7")]
    [InlineData("https://github.com/a/b/compare/v1.4.2...v1.5.0", "v1.4.2...v1.5.0")]
    [InlineData("https://github.com/a/b/commit/0123456789abcdef", "0123456")]
    [InlineData("https://example.com/pull/12", "https://example.com/pull/12")]
    [InlineData("https://example.com/Diff_(x)", "https://example.com/Diff_(x)")]
    public void BareAddressesBecomeShortLinks(string url, string label)
    {
        var runs = Assert.Single(ReleaseNotesFormatter.Parse($"see {url}.")).Runs;

        Assert.Equal([new NoteRun("see "), new NoteRun(label, Url: url), new NoteRun(".")], runs);
    }

    [Theory]
    [InlineData("http://127.0.0.1/x")]
    [InlineData("https://user@github.com/a/b/pull/1")]
    public void UnsafeBareAddressesStayText(string url) =>
        Assert.All(ReleaseNotesFormatter.Parse($"**{url}**").SelectMany(l => l.Runs), r => Assert.Null(r.Url));

    [Theory]
    [InlineData("**")]
    [InlineData("`")]
    [InlineData("```a")]
    [InlineData("**a")]
    [InlineData("*a ")]
    [InlineData("_a ")]
    [InlineData("~~a")]
    [InlineData("[")]
    [InlineData("<a")]
    [InlineData("  - ")]
    [InlineData("https://")]
    [InlineData("https://(a)")]
    [InlineData("https://a(")]
    [InlineData("**_~~")]
    public void HostileNotesAreReadQuickly(string piece)
    {
        var notes = string.Concat(Enumerable.Repeat(piece, ReleaseNotesFormatter.MaxBodyLength / piece.Length));
        var watch = Stopwatch.StartNew();

        ReleaseNotesFormatter.Parse(notes);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("", "1.5.0", true)] // settings from 1.4.2 have no such value
    [InlineData("1.5.0", "1.5.0", false)]
    [InlineData("1.6.0-beta.1", "1.6.0-beta.2", true)]
    [InlineData("1.6.0-beta.2", "1.6.0", true)]
    [InlineData("1.6.0-beta.2", "1.5.0", false)] // went back to stable
    public void NotesAreForANewerVersionOnly(string last, string running, bool expected) =>
        Assert.Equal(expected, UpdateService.IsNewVersion(new AppSettings { LastNotesVersion = last },
            new AppMetadata { Version = SemanticVersion.Parse(running) }));

    [Fact]
    public void ANewUserHasNothingToCatchUpOn() =>
        Assert.False(UpdateService.IsNewVersion(SettingsNormalizer.FreshInstall(), new AppMetadata()));

    [AvaloniaFact]
    public async Task NotesOpenOnceAfterAnUpdate()
    {
        await using var app = new Startup(_ => Release("## New"));
        app.Window.Show();

        await app.RunAsync();
        var opened = Assert.IsType<WhatsNewWindow>(Assert.Single(app.Window.OwnedWindows));
        Assert.Equal(Running, app.Settings.LastNotesVersion);

        opened.Close();
        await app.RunAsync();
        Assert.Empty(app.Window.OwnedWindows);
        Assert.Equal(1, app.Requests);
    }

    [AvaloniaFact]
    public async Task NotesWaitForTheWindowAfterAStartInTheTray()
    {
        await using var app = new Startup(_ => Release("## New"));

        await app.RunAsync();
        Assert.Equal("", app.Settings.LastNotesVersion);

        app.Window.Show();
        Pump();
        Assert.IsType<WhatsNewWindow>(Assert.Single(app.Window.OwnedWindows)).Close();

        app.Window.Hide();
        app.Window.Show();
        Pump();
        Assert.Empty(app.Window.OwnedWindows);
    }

    [AvaloniaTheory]
    [InlineData("offline", 1, false)]
    [InlineData("not published", 1, false)]
    [InlineData("empty notes", 1, true)]
    [InlineData("checks off", 0, true)]
    [InlineData("notes off", 0, true)]
    [InlineData("went back", 0, true)]
    [InlineData("not saved", 0, false)]
    [InlineData("another window is open", 1, false)]
    public async Task NothingOpensOtherwise(string reason, int requests, bool remembered)
    {
        await using var app = new Startup(_ => reason switch
        {
            "offline" => throw new HttpRequestException("offline"),
            "not published" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "empty notes" => Release(""),
            _ => Release("## New"),
        });
        app.Settings.CheckUpdatesOnLaunch = reason != "checks off";
        app.Settings.ShowNotesAfterUpdate = reason != "notes off";
        app.Settings.PersistenceDisabled = reason == "not saved";
        if (reason == "went back") app.Settings.LastNotesVersion = "999.0.0-beta.1";
        app.Window.Show();
        var other = new Window();
        if (reason == "another window is open") other.Show(app.Window);

        await app.RunAsync();

        Assert.DoesNotContain(app.Window.OwnedWindows, w => w is WhatsNewWindow);
        other.Close();
        Assert.Equal(requests, app.Requests);
        Assert.Equal(remembered, app.Settings.LastNotesVersion == Running);
    }

    [AvaloniaFact]
    public void TheNotesCanBeTurnedOffInSettings()
    {
        var settings = new AppSettings { Providers = [new ProviderConfig { Name = "p", BaseUrl = "https://example.test/v1", Model = "m" }] };
        using var vm = new SettingsViewModel(new SettingsService(settings));
        Assert.True(vm.About.ShowNotesAfterUpdate);

        vm.About.ShowNotesAfterUpdate = false;
        Assert.True(vm.IsDirty);
        Assert.True(settings.ShowNotesAfterUpdate);

        vm.SaveCommand.Execute(null);
        Assert.False(settings.ShowNotesAfterUpdate);
        Assert.False(vm.IsDirty);
    }

    static string Running => new AppMetadata().Version.ToString();

    static HttpResponseMessage Release(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            tag_name = "v" + Running,
            html_url = "https://github.com/hakata-project/hakata/releases/tag/v" + Running,
            body,
        }), Encoding.UTF8, "application/json"),
    };

    static void Pump()
    {
        for (var i = 0; i < 10; i++) Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The app's own services with settings that have seen no notes yet and a fake GitHub.</summary>
    sealed class Startup : IAsyncDisposable
    {
        readonly ServiceProvider app = AppServices.Create();
        readonly ServiceProvider services;
        readonly HttpClient http;

        public Startup(Func<HttpRequestMessage, HttpResponseMessage> gitHub)
        {
            Window = app.GetRequiredService<MainWindow>();
            Settings.OnboardingCompleted = true;
            // the tests share one data folder, so another test may have saved these switched off
            Settings.CheckUpdatesOnLaunch = true;
            Settings.ShowNotesAfterUpdate = true;
            Settings.LastNotesVersion = "";
            http = new HttpClient(new StubHandler(request =>
            {
                Requests++;
                return gitHub(request);
            }));
            services = new ServiceCollection()
                .AddSingleton(app.GetRequiredService<SettingsService>())
                .AddSingleton(http)
                .BuildServiceProvider();
        }

        public MainWindow Window { get; }
        public int Requests { get; private set; }
        public AppSettings Settings => app.GetRequiredService<SettingsService>().Settings;

        public async Task RunAsync()
        {
            await App.ShowWhatsNewAfterUpdateAsync(Window, services);
            Pump();
        }

        public ValueTask DisposeAsync()
        {
            Settings.PersistenceDisabled = false;
            Window.ForceClose();
            http.Dispose();
            return app.DisposeAsync();
        }
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
