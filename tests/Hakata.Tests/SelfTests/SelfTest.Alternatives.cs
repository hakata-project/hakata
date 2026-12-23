using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hakata.Controls;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views.Main;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hakata;

/// <summary>The Alternative translations card: requests, choosing a wording, undo and the insights each wording keeps.</summary>
public partial class SelfTest
{
    const string FirstWording = "Он дал мне совет.";
    const string OtherWording = "Он мне кое-что порекомендовал.";

    sealed class AlternativesProvider : StubTranslationProvider, ITranslationProvider
    {
        public readonly Queue<Func<Task<(string, List<Alternative>)>>> Answers = new();
        public readonly List<AlternativeRequestOptions> Requests = [];

        public readonly Queue<WordInsight> Insights = new();
        public TaskCompletionSource<List<WordInsight>>? InsightsGate;
        public TaskCompletionSource? TranslationGate;

        public override async IAsyncEnumerable<string> TranslateAsync(string text, string from, string to,
            TranslationOptions options, QualityTier tier, [EnumeratorCancellation] CancellationToken ct,
            Action<TokenUsage>? onUsage = null, Action<bool>? onCut = null)
        {
            if (TranslationGate is not null) await TranslationGate.Task.WaitAsync(ct);
            yield return "Перевод.";
        }

        public override Task<List<WordInsight>> InsightsAsync(string text, string translation, string from, string to,
            CancellationToken ct, Action<TokenUsage>? onUsage = null) =>
            InsightsGate?.Task.WaitAsync(ct) ?? Task.FromResult(new List<WordInsight> { Insights.Dequeue() });

        public void Answer(params string[] texts) =>
            Answers.Enqueue(() => Task.FromResult(("Neutral.", texts.Select(t => new Alternative { Text = t }).ToList())));

        public Task<(string Description, List<Alternative> Items)> AlternativesWithOptionsAsync(string text, string existing,
            string from, string to, AlternativeRequestOptions options, ProviderRoute? routeOverride, CancellationToken ct,
            Action<TokenUsage>? onUsage = null)
        {
            Requests.Add(options);
            return Answers.Dequeue()().WaitAsync(ct);
        }
    }

    static async Task WithAlternatives(Func<TranslateViewModel, AlternativesProvider, HistoryEntry, string, Task> body,
        params WordInsight[] insights)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = lastAlternativesSettings = InsightFixSettings();
            using var history = new History(dir);
            var entry = new HistoryEntry
            {
                From = "en", To = "ru", Source = "He gave me advice.", Output = FirstWording, OriginalOutput = FirstWording,
                Insights = [.. insights],
            };
            var other = lastAlternativesOther = new HistoryEntry
            {
                From = "en", To = "ru", Source = "Hi.", Output = "Привет.", OriginalOutput = "Привет.",
                AlternativesDescription = "Other.", Alternatives = [new Alternative { Text = "Здравствуй." }],
            };
            history.Add(other);
            history.Add(entry);
            var stub = new AlternativesProvider();
            using var http = new HttpClient();
            var catalog = new OpenAiCompatibleProvider(http, settings);
            using var vm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(stub, settings, history), catalog, new FakeRecorder(), new FakePlayer());
            vm.History.SelectedEntry = entry;
            await body(vm, stub, entry, dir);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static string[] TextsOf(IEnumerable<Alternative> alternatives) => alternatives.Select(a => a.Text).ToArray();

    // ---- requests ------------------------------------------------------------

    [Fact]
    public Task Alternatives_ButtonShowsAndHides_WithoutAnotherRequest() => WithAlternatives(async (vm, stub, _, _) =>
    {
        stub.Answer("А", "Б");
        await vm.AlternativesAsync();
        Assert.True(vm.AlternativesVisible);

        await vm.AlternativesAsync();
        Assert.False(vm.AlternativesVisible);

        await vm.AlternativesAsync();
        Assert.True(vm.AlternativesVisible);
        Assert.Equal(["А", "Б"], TextsOf(vm.Alternatives));
        Assert.Equal("Neutral.", vm.AlternativesDescription);
        Assert.Single(stub.Requests);
    });

    [Fact]
    public Task Alternatives_More_AddsOnlyNewOnes() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer("А", FirstWording, "А");
        await vm.AlternativesAsync();
        Assert.Equal(["А"], TextsOf(vm.Alternatives));

        vm.ApplyAlternative("А");
        stub.Answer("Б", "А", FirstWording);
        await vm.MoreAlternativesAsync();

        Assert.Equal(["А", "Б"], TextsOf(vm.Alternatives));
        Assert.Equal(["А", "Б"], TextsOf(entry.Alternatives));
        Assert.Equal([FirstWording], stub.Requests[1].ExcludeTexts);
        Assert.Equal("English", stub.Requests[1].ExplanationLanguage);
    });

    [Theory]
    [InlineData("empty")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public Task Alternatives_More_WithoutResult_KeepsTheOldOnes(string outcome) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer("А");
        await vm.AlternativesAsync();
        if (outcome == "empty") stub.Answer();
        else stub.Answers.Enqueue(() => throw (outcome == "failed" ? new HttpRequestException("boom") : new OperationCanceledException()));

        await vm.MoreAlternativesAsync();

        Assert.True(vm.AlternativesVisible);
        Assert.Equal(["А"], TextsOf(vm.Alternatives));
        Assert.Equal(["А"], TextsOf(entry.Alternatives));
        Assert.Equal(outcome == "failed", vm.AlternativesFailed);
        Assert.Equal(outcome != "failed", vm.CanAskMoreAlternatives);

        stub.Answer("Б"); // "Retry" and "+ More" are the same command
        await vm.MoreAlternativesAsync();
        Assert.False(vm.AlternativesFailed);
        Assert.Equal("Neutral.", vm.AlternativesDescription);
        Assert.Equal(["А", "Б"], TextsOf(vm.Alternatives));
    });

    [Fact]
    public void Alternatives_Prompt_NamesTheLanguageAndTheKnownTexts()
    {
        Assert.Contains("in plain Russian", Prompts.AlternativesSystem("en", "de", 3, explanationLanguage: "Russian"));
        var user = Prompts.AlternativesUserText("hello", "hallo", ["servus"]);
        Assert.StartsWith(Prompts.UserText("hello", "hallo"), user);
        Assert.Contains("servus", user);
    }

    // ---- choosing ------------------------------------------------------------

    [Fact]
    public Task Alternatives_Rows_StartWithTheOriginalAndMarkTheOneInUse() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer("А", "Б");
        await vm.AlternativesAsync();
        Assert.Equal([FirstWording, "А", "Б"], TextsOf(vm.AlternativeRows));
        Assert.Equal([true, false, false], vm.AlternativeRows.Select(r => r.IsOriginal));
        Assert.Equal([true, false, false], vm.AlternativeRows.Select(r => r.IsActive));

        vm.ApplyAlternativeRow(vm.AlternativeRows[2]);
        Assert.Equal("Б", vm.OutputText);
        Assert.Equal([false, false, true], vm.AlternativeRows.Select(r => r.IsActive));

        vm.OutputText = "Б!";
        Assert.DoesNotContain(vm.AlternativeRows, r => r.IsActive);

        vm.ApplyAlternativeRow(vm.AlternativeRows[0]);
        Assert.Equal(FirstWording, vm.OutputText);
        Assert.Equal(FirstWording, entry.Output);
        Assert.Equal([true, false, false], vm.AlternativeRows.Select(r => r.IsActive));
    });

    [Fact]
    public Task Alternatives_EveryWordingKeepsItsInsights() => WithAlternatives(async (vm, _, entry, dir) =>
    {
        vm.ApplyAlternative(OtherWording);
        Assert.Empty(vm.Insights);
        vm.Insights = [NewInsight("advice", "порекомендовал", "посоветовал")];
        Assert.True(vm.ApplyInsightVariant(vm.Insights[0], "посоветовал", 0, 0) >= 0);

        vm.RevertOutputCommand.Execute(null);
        Assert.Equal("совет", Assert.Single(vm.Insights).Current);

        vm.ApplyAlternative(OtherWording);
        Assert.Equal("порекомендовал", Assert.Single(vm.Insights).Current);

        // The same after a restart
        using var reloaded = new History(dir);
        reloaded.Load();
        var saved = Assert.Single(reloaded.Entries, e => e.Source == entry.Source);
        Assert.Equal("порекомендовал", Assert.Single(saved.Insights).Current);
        var hidden = Assert.Single(saved.InsightVersions, v => !v.IsShown);
        Assert.Equal("совет", Assert.Single(hidden.Insights).Current);

        // and after another entry was open
        vm.History.SelectedEntry = null;
        vm.History.SelectedEntry = entry;
        vm.RevertOutputCommand.Execute(null);
        Assert.Equal("совет", Assert.Single(vm.Insights).Current);
        Assert.Equal("совет", Assert.Single(entry.Insights).Current);
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Alternatives_InsightsAskedForAnAlternative_ReturnAfterAnotherEntry() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        vm.ApplyAlternative(OtherWording); // no wording has insights yet
        stub.Insights.Enqueue(NewInsight("advice", "порекомендовал", "посоветовал"));
        await vm.InsightsAsync();
        Assert.Single(vm.Insights);

        vm.History.SelectedEntry = null;
        vm.History.SelectedEntry = entry;
        vm.RevertOutputCommand.Execute(null);
        Assert.Empty(vm.Insights);
        vm.ApplyAlternative(OtherWording);
        Assert.Equal("порекомендовал", Assert.Single(vm.Insights).Current);
    });

    [AvaloniaFact]
    public Task Alternatives_InsightsAskedRightAfterUndo_BelongToThatWordingOnly() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var workspace = new TranslationWorkspace { DataContext = vm };
        var host = new Window { Width = 1000, Height = 900, Content = workspace };
        host.Show();
        try
        {
            Settle(host);
            vm.ApplyAlternative(OtherWording);
            stub.Insights.Enqueue(NewInsight("advice", "порекомендовал", "посоветовал"));
            await vm.InsightsAsync();
            workspace.FindControl<TextBox>("OutputBox")!.Undo();
            Settle(host);
            Assert.Equal(FirstWording, vm.OutputText);

            Assert.Null(vm.FindCachedInsightForPhrase("advice", fromOutput: false));
            stub.Insights.Enqueue(NewInsight("gave", "дал", "предложил"));
            await vm.InsightsAsync();
            Assert.Equal("дал", Assert.Single(vm.Insights).Current);
            Assert.Equal("дал", Assert.Single(entry.Insights).Current);
        }
        finally { host.Close(); }
    });

    [AvaloniaFact]
    public Task Alternatives_UndoWithSavingOff_KeepsTheSavedInsightsShown() => WithAlternatives((vm, _, entry, _) =>
    {
        lastAlternativesSettings!.SaveExtras = false;
        var workspace = new TranslationWorkspace { DataContext = vm };
        var host = new Window { Width = 1000, Height = 900, Content = workspace };
        host.Show();
        try
        {
            Settle(host);
            vm.ApplyAlternative(OtherWording);
            workspace.FindControl<TextBox>("OutputBox")!.Undo();
            Settle(host);
            vm.History.SelectedEntry = null;
            vm.History.SelectedEntry = entry;
            Assert.Equal(FirstWording, vm.OutputText);
            Assert.Equal("совет", Assert.Single(vm.Insights).Current);
        }
        finally { host.Close(); }
        return Task.CompletedTask;
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Alternatives_More_AnsweredAfterLeaving_KeepsTheEntrysOwnDescription() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer("А");
        await vm.AlternativesAsync();
        var gate = new TaskCompletionSource<(string, List<Alternative>)>();
        stub.Answers.Enqueue(() => gate.Task);
        var more = vm.MoreAlternativesAsync();
        vm.History.SelectedEntry = null;
        vm.History.SelectedEntry = lastAlternativesOther;
        gate.SetResult(("New.", [new Alternative { Text = "Б" }]));
        await more;

        Assert.Equal("Neutral.", entry.AlternativesDescription);
        Assert.Equal(["А", "Б"], TextsOf(entry.Alternatives));
        Assert.Equal("Other.", vm.AlternativesDescription);
    });

    [Fact]
    public Task Alternatives_WithoutHistoryEntry_CanReturnToTheOriginal() => WithAlternatives(async (vm, stub, _, _) =>
    {
        vm.LoadFromQuickTranslate("He gave me advice.", "en", "ru", null, FirstWording);
        Assert.Null(vm.History.Current);
        stub.Answer("А");
        await vm.AlternativesAsync();
        Assert.Equal(FirstWording, vm.OriginalTranslation);
        Assert.Equal([FirstWording, "А"], TextsOf(vm.AlternativeRows));

        vm.ApplyAlternativeRow(vm.AlternativeRows[1]);
        stub.Answer("Б");
        await vm.MoreAlternativesAsync();
        Assert.Equal([FirstWording, "А", "Б"], TextsOf(vm.AlternativeRows));

        vm.ApplyAlternativeRow(vm.AlternativeRows[0]);
        Assert.Equal(FirstWording, vm.OutputText);
        Assert.True(vm.AlternativeRows[0].IsActive);
    });

    [Fact]
    public Task Alternatives_More_AfterTheEntryIsDeleted_KeepsTheOriginal() => WithAlternatives(async (vm, stub, _, _) =>
    {
        stub.Answer("А");
        await vm.AlternativesAsync();
        vm.ApplyAlternativeRow(vm.AlternativeRows[1]);
        vm.History.DeleteSelectedCommand.Execute(null);
        vm.History.DeleteSelectedCommand.Execute(null); // confirms
        Assert.Null(vm.History.Current);

        stub.Answer("Б");
        await vm.MoreAlternativesAsync();
        Assert.Equal([FirstWording, "А", "Б"], TextsOf(vm.AlternativeRows));
        vm.ApplyAlternativeRow(vm.AlternativeRows[0]);
        Assert.Equal(FirstWording, vm.OutputText);
    });

    [Fact]
    public Task Alternatives_AppliedAgainAfterReopening_ItsReplacedWordIsFound() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer("Мне он дал совет."); // the word stands in both wordings
        await vm.AlternativesAsync();
        vm.ApplyAlternativeRow(vm.AlternativeRows[1]);
        stub.Insights.Enqueue(NewInsight("advice", "совет", "рекомендацию"));
        await vm.InsightsAsync();
        await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендацию");
        Assert.Equal("Мне он дал рекомендацию.", vm.OutputText);

        vm.History.SelectedEntry = null;
        vm.History.SelectedEntry = entry;
        vm.ApplyAlternativeRow(vm.AlternativeRows[0]);
        vm.ApplyAlternativeRow(vm.AlternativeRows[1]);
        Assert.Equal("Мне он дал совет.", vm.OutputText);
        Assert.Equal("совет", Assert.Single(vm.Insights).Current);
        Assert.False(vm.Insights[0].IsMissing);
    });

    [Fact]
    public Task Alternatives_UndoDuringAnInsightRequest_SaysItWasCancelled() => WithAlternatives(async (vm, stub, _, _) =>
    {
        vm.ApplyAlternative(OtherWording);
        stub.InsightsGate = new();
        var request = vm.InsightsAsync();
        vm.OutputText = FirstWording; // what Ctrl+Z does
        stub.InsightsGate.SetCanceled();
        await request;
        Assert.False(vm.IsExtraBusy);
        Assert.Equal(Loc.T("VM_Translate_InsightsCancelled"), vm.Status);
    });

    [Fact]
    public Task Alternatives_VariantAfterUndoWithSavingOff_KeepsTheSavedInsightsShown() => WithAlternatives(async (vm, _, entry, _) =>
    {
        lastAlternativesSettings!.SaveExtras = false;
        vm.ApplyAlternative(OtherWording);
        vm.OutputText = FirstWording; // what Ctrl+Z does
        await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендацию");
        vm.History.SelectedEntry = null;
        vm.History.SelectedEntry = entry;
        Assert.Equal("Он дал мне рекомендацию.", vm.OutputText);
        Assert.Equal("рекомендацию", Assert.Single(vm.Insights).Current);
    }, NewInsight("advice", "совет", "рекомендацию"));

    // ---- an answer that comes after the user has left the entry ----------------

    static void LeaveAndReturn(TranslateViewModel vm, HistoryEntry entry)
    {
        vm.History.SelectedEntry = lastAlternativesOther;
        Assert.False(vm.IsExtraBusy);
        vm.History.SelectedEntry = entry;
    }

    [Fact]
    public Task Alternatives_LeftAndReopened_RequestGoesOn() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var gate = new TaskCompletionSource<(string, List<Alternative>)>();
        stub.Answers.Enqueue(() => gate.Task);
        var request = vm.AlternativesAsync();
        LeaveAndReturn(vm, entry);
        Assert.True(vm.IsExtraBusy);
        Assert.True(vm.AlternativesVisible);
        await vm.AlternativesAsync(); // must not send a second request

        gate.SetResult(("Neutral.", [new Alternative { Text = "А" }]));
        await request;
        Assert.Single(stub.Requests);
        Assert.False(vm.IsExtraBusy);
        Assert.Equal(["А"], TextsOf(vm.Alternatives));
        Assert.Equal("Neutral.", vm.AlternativesDescription);
        Assert.Equal(["А"], TextsOf(entry.Alternatives));

        LeaveAndReturn(vm, entry);
        Assert.False(vm.IsExtraBusy); // a finished request is not running again
    });

    [Fact]
    public Task Alternatives_LeftAndReopened_CloseStillCancels() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var gate = new TaskCompletionSource<(string, List<Alternative>)>();
        stub.Answers.Enqueue(() => gate.Task);
        var request = vm.AlternativesAsync();
        vm.History.SelectedEntry = lastAlternativesOther;
        vm.CloseAlternativesCommand.Execute(null); // the card of the other entry
        vm.History.SelectedEntry = entry;
        Assert.True(vm.IsExtraBusy);

        vm.CloseAlternativesCommand.Execute(null);
        gate.SetResult(("Neutral.", [new Alternative { Text = "А" }]));
        await request;
        Assert.False(vm.IsExtraBusy);
        Assert.Empty(vm.Alternatives);
        Assert.Empty(entry.Alternatives);
    });

    [Theory]
    [InlineData("scan", true)]
    [InlineData("scan", false)]
    [InlineData("phrase", true)]
    [InlineData("phrase", false)]
    [InlineData("more", true)]
    [InlineData("more", false)]
    public Task Insights_LeftWhileAsking_AnswerIsKept(string kind, bool isReopenedBefore) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.InsightsGate = new();
        Task request = kind switch
        {
            "scan" => vm.RefreshInsightsAsync(),
            "phrase" => vm.InsightsForPhraseAsync("gave", fromOutput: false),
            _ => vm.MoreInsightVariantsAsync(vm.Insights[0]),
        };
        if (isReopenedBefore) LeaveAndReturn(vm, entry);
        else vm.History.SelectedEntry = lastAlternativesOther;
        Assert.Equal(isReopenedBefore, vm.IsExtraBusy);

        stub.InsightsGate.SetResult([kind == "phrase" ? NewInsight("gave", "дал", "предложил") : NewInsight("advice", "совет", "подсказку")]);
        await request;
        Assert.False(vm.IsExtraBusy);
        if (!isReopenedBefore)
        {
            Assert.Empty(vm.Insights); // the other entry has none
            vm.History.SelectedEntry = entry;
        }

        var variants = vm.Insights.SelectMany(i => i.Alternatives).Select(a => a.Text).ToList();
        Assert.Contains(kind == "phrase" ? "предложил" : "подсказку", variants);
        if (kind != "scan") Assert.Contains("рекомендацию", variants);
        Assert.Equal(variants, entry.Insights.SelectMany(i => i.Alternatives).Select(a => a.Text));
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Insights_PhraseInAnotherForm_AnsweredWhileAway_CanBeApplied() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        vm.OutputText = "Он ждал моего совета.";
        stub.InsightsGate = new();
        var request = vm.InsightsForPhraseAsync("совета", fromOutput: true, outputStart: "Он ждал моего ".Length);
        vm.History.SelectedEntry = lastAlternativesOther;
        stub.InsightsGate.SetResult([NewInsight("advice", "совет", "ответа")]);
        await request;

        vm.History.SelectedEntry = entry;
        Assert.Equal("совета", Assert.Single(vm.Insights).Current);
        Assert.True(await vm.ApplyInsightVariantAsync(vm.Insights[0], "ответа"));
        Assert.Equal("Он ждал моего ответа.", vm.OutputText);
    });

    [Theory]
    [InlineData("phrase", false)]
    [InlineData("phrase", true)]
    [InlineData("more", true)]
    public Task Insights_LeftAndReopened_AnswerLeavesTheOpenWordCardAlone(string kind, bool isFailing) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.InsightsGate = new();
        Task request = kind == "phrase"
            ? vm.InsightsForPhraseAsync("gave", fromOutput: false, openCard: false)
            : vm.MoreInsightVariantsAsync(vm.Insights[0], fromPopover: true);
        LeaveAndReturn(vm, entry);
        var shown = vm.Insights[0];
        vm.SelectPopoverInsight(shown); // the user opens the card of another word
        if (isFailing) stub.InsightsGate.SetException(new HttpRequestException("boom"));
        else stub.InsightsGate.SetResult([NewInsight("gave", "дал", "предложил")]);
        await request;

        Assert.Equal("advice", vm.PopoverInsight?.Word);
        Assert.False(vm.PopoverFailed);
        Assert.Equal("", vm.PopoverStatus);
        if (!isFailing) Assert.Equal(2, vm.Insights.Count);
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Insights_MoreVariants_LeftAndReopenedWithSavingOff_AreShown() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        lastAlternativesSettings!.SaveExtras = false;
        stub.Insights.Enqueue(NewInsight("advice", "совет", "рекомендацию"));
        await vm.InsightsAsync();
        stub.InsightsGate = new();
        var request = vm.MoreInsightVariantsAsync(vm.Insights[0]);
        LeaveAndReturn(vm, entry);
        Assert.Empty(vm.Insights);
        stub.InsightsGate.SetResult([NewInsight("advice", "совет", "подсказку")]);
        await request;
        Assert.Equal(["рекомендацию", "подсказку"], TextsOf(Assert.Single(vm.Insights).Alternatives));
    });

    [Fact]
    public Task Insights_ScanAnsweredWhileAway_ReplacedWordCanStillBeReverted() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        lastAlternativesOther!.Output = "Дай рекомендацию, любую рекомендацию."; // the replacement stands here twice
        await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендацию");
        stub.InsightsGate = new();
        var request = vm.RefreshInsightsAsync();
        vm.History.SelectedEntry = lastAlternativesOther;
        stub.InsightsGate.SetResult([NewInsight("gave", "дал", "предложил")]);
        await request;

        vm.History.SelectedEntry = entry;
        var replaced = Assert.Single(vm.Insights, i => i.Word == "advice");
        Assert.False(replaced.HadIdenticalWords);
        Assert.Contains(vm.Insights, i => i.Word == "gave");
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Insights_MoreVariantsForAMissingWord_AnsweredWhileAway_AreKept() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        vm.OutputText = "Он дал мне наказ.";
        Assert.True(vm.Insights[0].IsMissing);
        stub.InsightsGate = new();
        var request = vm.MoreInsightVariantsAsync(vm.Insights[0]);
        vm.History.SelectedEntry = lastAlternativesOther;
        stub.InsightsGate.SetResult([NewInsight("advice", "наказ", "подсказку")]);
        await request;

        vm.History.SelectedEntry = entry;
        Assert.Equal(["рекомендацию", "подсказку"], TextsOf(Assert.Single(vm.Insights).Alternatives));
    }, NewInsight("advice", "совет", "рекомендацию"));
    [Fact]
    public Task Insights_MoreVariants_LeftAgainWithSavingOff_DoNotReachTheOtherEntry() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        lastAlternativesSettings!.SaveExtras = false;
        stub.Insights.Enqueue(NewInsight("advice", "совет", "рекомендацию"));
        await vm.InsightsAsync();
        stub.InsightsGate = new();
        var request = vm.MoreInsightVariantsAsync(vm.Insights[0]);
        LeaveAndReturn(vm, entry);
        vm.History.SelectedEntry = lastAlternativesOther;
        stub.InsightsGate.SetResult([NewInsight("advice", "совет", "подсказку")]);
        await request;
        Assert.Empty(vm.Insights);
    });
    [Fact]
    public Task Insights_ScanLeftAndReopened_FollowsAWordRestoredByHand() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        await vm.ApplyInsightVariantAsync(vm.Insights[0], "рекомендацию");
        stub.InsightsGate = new();
        var request = vm.RefreshInsightsAsync();
        LeaveAndReturn(vm, entry);
        vm.OutputText = FirstWording;
        stub.InsightsGate.SetResult([NewInsight("gave", "дал", "предложил")]);
        await request;
        Assert.DoesNotContain(vm.Insights, i => i.IsMissing || i.Current == "рекомендацию");
        Assert.Contains(vm.Insights, i => i.Word == "gave");
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Theory]
    [InlineData("alternatives")]
    [InlineData("scan")]
    [InlineData("phrase")]
    [InlineData("more")]
    [InlineData("failed")]
    public Task Request_EntryDeletedMeanwhile_AnswerIsShown(string kind) => WithAlternatives(async (vm, stub, _, _) =>
    {
        var gate = new TaskCompletionSource<(string, List<Alternative>)>();
        stub.Answers.Enqueue(() => gate.Task);
        stub.InsightsGate = new();
        Task request = kind switch
        {
            "scan" => vm.RefreshInsightsAsync(),
            "phrase" => vm.InsightsForPhraseAsync("gave", fromOutput: false),
            "more" => vm.MoreInsightVariantsAsync(vm.Insights[0]),
            _ => vm.AlternativesAsync(),
        };
        vm.History.DeleteSelectedCommand.Execute(null);
        vm.History.DeleteSelectedCommand.Execute(null); // confirms
        Assert.Null(vm.History.Current);
        Assert.Equal(FirstWording, vm.OutputText);

        if (kind == "failed") gate.SetException(new HttpRequestException("boom"));
        else gate.SetResult(("Neutral.", [new Alternative { Text = "А" }]));
        stub.InsightsGate.SetResult([kind == "phrase" ? NewInsight("gave", "дал", "предложил") : NewInsight("advice", "совет", "подсказку")]);
        await request;

        if (kind == "alternatives") Assert.Equal([FirstWording, "А"], TextsOf(vm.AlternativeRows));
        else if (kind == "failed") Assert.True(vm.AlternativesFailed);
        else Assert.Contains(vm.Insights.SelectMany(i => i.Alternatives), a => a.Text == (kind == "phrase" ? "предложил" : "подсказку"));
    }, NewInsight("advice", "совет", "рекомендацию"));

    [AvaloniaFact]
    public Task Insights_AutoScanOpenedByTheUser_LeftAndReopened_StaysVisible()
    {
        var stub = new InsightFixProvider();
        return WithInsightMain(stub, async (vm, _) =>
        {
            var first = vm.History.Current;
            lastInsightSettings!.AutoInsights = true;
            stub.InsightsGate = new();
            vm.InputText = "Useful advice";
            await vm.TranslateAsync();
            await vm.InsightsAsync(); // shows the quiet scan
            Assert.True(vm.IsExtraBusy);
            var entry = vm.History.Current;
            vm.History.SelectedEntry = first;
            vm.History.SelectedEntry = entry;
            Assert.True(vm.IsExtraBusy);

            stub.InsightsGate.SetResult([NewInsight("advice", "совет", "подсказку")]);
            for (var i = 0; i < 100 && vm.IsExtraBusy; i++) await Task.Delay(10);
            Assert.True(vm.InsightsVisible);
        });
    }
    [AvaloniaFact]
    public Task Insights_AutoScanLeftAndReopened_AnswerIsKept()
    {
        var stub = new InsightFixProvider();
        return WithInsightMain(stub, async (vm, _) =>
        {
            var first = vm.History.Current;
            lastInsightSettings!.AutoInsights = true;
            stub.InsightsGate = new();
            vm.InputText = "Useful advice";
            await vm.TranslateAsync();
            var entry = vm.History.Current!;
            Assert.NotSame(first, entry);
            vm.History.SelectedEntry = first;
            vm.History.SelectedEntry = entry;

            stub.InsightsGate.SetResult([NewInsight("advice", "совет", "подсказку")]);
            for (var i = 0; i < 100 && vm.Insights.Count == 0; i++) await Task.Delay(10);
            Assert.Equal("совет", Assert.Single(vm.Insights).Current);
            Assert.Single(entry.Insights);
            Assert.False(vm.IsExtraBusy);
        });
    }

    // ---- several requests at once ------------------------------------------------

    static readonly TimeSpan CancelTimeout = TimeSpan.FromSeconds(5);

    static TaskCompletionSource<(string, List<Alternative>)> HoldNextAnswer(AlternativesProvider stub)
    {
        var gate = new TaskCompletionSource<(string, List<Alternative>)>();
        stub.Answers.Enqueue(() => gate.Task);
        return gate;
    }

    static void Release(TaskCompletionSource<(string, List<Alternative>)> gate, string text) =>
        gate.SetResult(("Neutral.", [new Alternative { Text = text }]));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Alternatives_AskedForTwoEntries_BothAnswersAreKept(bool isFirstAnsweredFirst) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var other = lastAlternativesOther!;
        var firstGate = HoldNextAnswer(stub);
        var first = vm.AlternativesAsync();
        vm.History.SelectedEntry = other;
        var secondGate = HoldNextAnswer(stub);
        var second = vm.MoreAlternativesAsync();
        if (isFirstAnsweredFirst)
        {
            Release(firstGate, "А");
            await first;
            Assert.True(vm.IsExtraBusy); // the shown entry still waits for its own answer
            Assert.Equal(["Здравствуй."], TextsOf(vm.Alternatives));
        }
        Release(secondGate, "Салют.");
        await second;
        if (!isFirstAnsweredFirst) Release(firstGate, "А");
        await first;

        Assert.False(vm.IsExtraBusy);
        Assert.Equal(["Здравствуй.", "Салют."], TextsOf(vm.Alternatives));
        Assert.Equal(["Здравствуй.", "Салют."], TextsOf(other.Alternatives));
        Assert.Equal(["А"], TextsOf(entry.Alternatives));
    });

    [Theory]
    [InlineData("scan")]
    [InlineData("phrase")]
    [InlineData("more")]
    public Task Insights_AskedForTwoEntries_BothAnswersAreKept(string kind) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var other = lastAlternativesOther!;
        var firstGate = stub.InsightsGate = new();
        Task first = kind switch
        {
            "scan" => vm.RefreshInsightsAsync(),
            "phrase" => vm.InsightsForPhraseAsync("gave", fromOutput: false),
            _ => vm.MoreInsightVariantsAsync(vm.Insights[0]),
        };
        vm.History.SelectedEntry = other;
        var secondGate = stub.InsightsGate = new();
        var second = vm.InsightsAsync();
        firstGate.SetResult([kind == "phrase" ? NewInsight("gave", "дал", "предложил") : NewInsight("advice", "совет", "подсказку")]);
        await first;
        Assert.True(vm.IsExtraBusy);
        secondGate.SetResult([NewInsight("Hi", "Привет", "Салют")]);
        await second;

        Assert.Equal("Hi", Assert.Single(vm.Insights).Word);
        Assert.Equal("Hi", Assert.Single(other.Insights).Word);
        Assert.Contains(entry.Insights.SelectMany(i => i.Alternatives), a => a.Text == (kind == "phrase" ? "предложил" : "подсказку"));
        Assert.DoesNotContain(entry.Insights, i => i.Word == "Hi");
    }, NewInsight("advice", "совет", "рекомендацию"));

    [Fact]
    public Task Requests_ForTwoEntries_ReturnToTheFirst_CloseCancelsOnlyIt() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var other = lastAlternativesOther!;
        HoldNextAnswer(stub);
        var firstAlternatives = vm.AlternativesAsync();
        vm.History.SelectedEntry = other;
        var secondGate = HoldNextAnswer(stub);
        var secondAlternatives = vm.MoreAlternativesAsync();
        vm.History.SelectedEntry = entry;
        Assert.True(vm.IsExtraBusy);
        Assert.True(vm.AlternativesVisible);

        vm.CloseAlternativesCommand.Execute(null);
        await firstAlternatives.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        Assert.False(vm.IsExtraBusy);
        Assert.Empty(entry.Alternatives);

        vm.History.SelectedEntry = other;
        Assert.True(vm.IsExtraBusy);
        Release(secondGate, "Салют.");
        await secondAlternatives;
        Assert.Equal(["Здравствуй.", "Салют."], TextsOf(vm.Alternatives));
    });

    [Theory]
    [InlineData("translate", true)]
    [InlineData("translate", false)]
    [InlineData("new", true)]
    [InlineData("new", false)]
    [InlineData("stop", false)]
    [InlineData("escape", false)]
    public Task Requests_AnotherActionMeanwhile_AnswersAreKept(string action, bool isEntryShown) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var alternativesGate = HoldNextAnswer(stub);
        var alternatives = vm.AlternativesAsync();
        if (!isEntryShown) vm.History.SelectedEntry = lastAlternativesOther;
        if (action == "new") vm.ClearInputCommand.Execute(null);
        else
        {
            if (action != "translate") stub.TranslationGate = new();
            vm.InputText = "Good morning";
            var translation = vm.TranslateAsync();
            if (action == "stop") vm.StopCommand.Execute(null);
            if (action == "escape") Assert.True(await vm.HandleShortcutAsync(ShortcutKey.Escape, ctrl: false, shift: false));
            await translation.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        }
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsExtraBusy);
        Release(alternativesGate, "А");
        await alternatives;

        Assert.Empty(vm.Alternatives);
        Assert.False(vm.AlternativesVisible);
        Assert.Equal(["А"], TextsOf(entry.Alternatives));
    });

    [Theory]
    [InlineData("entry")]
    [InlineData("translate")]
    public Task Requests_AnotherEntryStillWaits_ButtonsWork(string next) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        HoldNextAnswer(stub);
        stub.InsightsGate = new();
        var alternatives = vm.AlternativesCommand.ExecuteAsync(null);
        await ShowNextAsync();
        Assert.True(vm.AlternativesCommand.CanExecute(null));
        Assert.True(vm.MoreAlternativesCommand.CanExecute(null));
        HoldNextAnswer(stub);
        var more = vm.MoreAlternativesCommand.ExecuteAsync(null);
        Assert.True(vm.IsExtraBusy);
        Assert.False(vm.MoreAlternativesCommand.CanExecute(null));
        vm.CloseAlternativesCommand.Execute(null);
        await more.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);

        vm.History.SelectedEntry = entry;
        vm.StopCommand.Execute(null);
        await alternatives.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        var insights = vm.InsightsCommand.ExecuteAsync(null);
        vm.History.SelectedEntry = null;
        await ShowNextAsync();
        Assert.True(vm.InsightsCommand.CanExecute(null));
        Assert.True(vm.RefreshInsightsCommand.CanExecute(null));
        vm.Cancel();
        await insights.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);

        async Task ShowNextAsync()
        {
            if (next == "entry") vm.History.SelectedEntry = lastAlternativesOther;
            else
            {
                vm.InputText = "Good morning";
                await vm.TranslateAsync();
            }
        }
    });

    [AvaloniaFact]
    public Task Insights_AutoScan_AnsweredAfterTheNextTranslation_IsKept() => WithAlternatives(async (vm, stub, _, _) =>
    {
        lastAlternativesSettings!.AutoInsights = true;
        var gate = stub.InsightsGate = new();
        vm.InputText = "Useful advice";
        await vm.TranslateAsync();
        var first = vm.History.Current!;
        stub.InsightsGate = new();
        vm.InputText = "Good morning";
        await vm.TranslateAsync();
        var second = vm.History.Current!;
        Assert.NotSame(first, second);

        gate.SetResult([NewInsight("advice", "совет", "подсказку")]);
        await WaitForAsync(() => first.Insights.Count > 0);
        Assert.Empty(vm.Insights);
        stub.InsightsGate.SetResult([NewInsight("morning", "утро", "день")]);
        await WaitForAsync(() => second.Insights.Count > 0);
        Assert.Equal("advice", Assert.Single(first.Insights).Word);
        Assert.Equal("morning", Assert.Single(vm.Insights).Word);
    });

    static async Task WithWorkspace(TranslateViewModel vm, Func<Window, Task> body)
    {
        var host = new Window { Width = 1000, Height = 900, Content = new TranslationWorkspace { DataContext = vm } };
        host.Show();
        try
        {
            host.Activate();
            Settle(host);
            await body(host);
        }
        finally { host.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("new")]
    [InlineData("type")]
    [InlineData("translate")]
    [InlineData("close")]
    public Task WordCard_ClosedByANewText_KeepsItsRequest_ClosedByTheUser_CancelsIt(string action) => WithAlternatives((vm, stub, entry, _) =>
        WithWorkspace(vm, async host =>
        {
            var gate = stub.InsightsGate = new();
            await OpenPinned(host, vm.Insights[0]);
            ClickOn(host, InCard<Button>(host, "MoreVariantsButton"));
            Assert.True(vm.PopoverBusy);

            if (action == "new") vm.ClearInputCommand.Execute(null);
            else if (action == "type") vm.InputText = "Good morning";
            else if (action == "translate") await vm.TranslateAsync();
            else CardOf(host).Close();
            await WaitUi(host);
            Assert.False(CardOf(host).IsOpen);
            Assert.False(vm.PopoverBusy);
            Assert.Equal(action == "type", vm.IsExtraBusy);

            gate.SetResult([NewInsight("advice", "совет", "подсказку")]);
            await vm.WhenIdleAsync();
            await WaitUi(host);
            Assert.False(vm.IsExtraBusy);
            Assert.Equal(action == "close" ? ["рекомендацию"] : ["рекомендацию", "подсказку"], TextsOf(Assert.Single(entry.Insights).Alternatives));
        }), NewInsight("advice", "совет", "рекомендацию"));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WordCard_OpenOnAnotherEntry_AnswerForTheFirstOneLeavesTheFocusAlone(bool isRetry) => WithAlternatives((vm, stub, entry, _) =>
        WithWorkspace(vm, async host =>
        {
            var other = lastAlternativesOther!;
            other.Insights = [NewInsight("Hi", "Привет", "Салют")];
            if (isRetry)
            {
                stub.InsightsGate = new();
                stub.InsightsGate.SetException(new HttpRequestException("boom"));
                await CardOf(host).OpenForPhraseAsync(fromOutput: false, 0, 2,
                    () => vm.InsightsForPhraseAsync("He", fromOutput: false, openCard: false));
                await WaitUi(host);
                Assert.True(vm.PopoverFailed);
            }
            else await OpenPinned(host, vm.Insights[0]);
            var gate = stub.InsightsGate = new();
            ClickOn(host, InCard<Button>(host, isRetry ? "RetryPopoverButton" : "MoreVariantsButton"));
            Assert.True(vm.PopoverBusy);

            vm.History.SelectedEntry = other;
            await WaitUi(host);
            CardOf(host).Close();
            await OpenPinned(host, vm.Insights[0]);
            var elsewhere = host.GetVisualDescendants().OfType<Button>().First(b => b.Command == vm.AlternativesCommand);
            elsewhere.Focus();
            await WaitUi(host);
            Assert.True(CardOf(host).IsOpen);
            Assert.Same(elsewhere, host.FocusManager!.GetFocusedElement());

            gate.SetResult([NewInsight(isRetry ? "He" : "advice", isRetry ? "Он" : "совет", "подсказку")]);
            await vm.WhenIdleAsync();
            await WaitUi(host);
            Assert.True(CardOf(host).IsOpen);
            Assert.Same(elsewhere, host.FocusManager!.GetFocusedElement());
            Assert.Contains(entry.Insights.SelectMany(i => i.Alternatives), a => a.Text == "подсказку");
        }), NewInsight("advice", "совет", "рекомендацию"));

    static async Task WaitForAsync(Func<bool> isReady)
    {
        for (var i = 0; i < 200 && !isReady(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(isReady());
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public Task Requests_StopEndsTheShownOnes_ClosingEndsAll(string action) => WithAlternatives(async (vm, stub, entry, _) =>
    {
        var firstGate = HoldNextAnswer(stub);
        var first = vm.AlternativesAsync();
        vm.History.SelectedEntry = lastAlternativesOther;
        HoldNextAnswer(stub);
        var second = vm.MoreAlternativesAsync();

        if (action == "stop") vm.StopCommand.Execute(null);
        else if (action == "cancel") vm.Cancel();
        else vm.Dispose();
        await second.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        if (action == "stop")
        {
            Assert.Equal(Loc.T("VM_Translate_AlternativesCancelled"), vm.Status);
            Assert.False(first.IsCompleted);
            Release(firstGate, "А");
        }
        await first.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        await vm.WhenIdleAsync().WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(action == "stop" ? ["А"] : [], TextsOf(entry.Alternatives));
        Assert.Equal(["Здравствуй."], TextsOf(lastAlternativesOther!.Alternatives));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Request_WhoseAnswerCannotBeSaved_EndsWhenTheUserLeaves(bool isDeleted) => WithAlternatives(async (vm, stub, _, _) =>
    {
        if (!isDeleted) vm.LoadFromQuickTranslate("He gave me advice.", "en", "ru", null, FirstWording);
        HoldNextAnswer(stub);
        var request = vm.AlternativesAsync();
        if (isDeleted)
        {
            vm.History.DeleteSelectedCommand.Execute(null);
            vm.History.DeleteSelectedCommand.Execute(null); // confirms
            Assert.False(request.IsCompleted);
        }
        vm.History.SelectedEntry = lastAlternativesOther;
        await request.WaitAsync(CancelTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(["Здравствуй."], TextsOf(vm.Alternatives));
    });

    [ThreadStatic] static AppSettings? lastAlternativesSettings;
    [ThreadStatic] static HistoryEntry? lastAlternativesOther;

    [AvaloniaFact]
    public Task Alternatives_ClickApply_CtrlZAndRedo_BringTextAndInsightsBack() => WithAlternatives(async (vm, stub, entry, _) =>
    {
        stub.Answer(OtherWording);
        await vm.AlternativesAsync();
        var workspace = new TranslationWorkspace { DataContext = vm };
        var host = new Window { Width = 1000, Height = 900, Content = workspace };
        host.Show();
        try
        {
            Settle(host);
            var box = workspace.FindControl<TextBox>("OutputBox")!;
            ClickOn(host, ApplyButtons(host)[1]);
            Assert.Equal(OtherWording, vm.OutputText);
            Assert.Empty(vm.Insights);
            Assert.NotNull(host.FocusManager?.GetFocusedElement()); // the keyboard user stays on the row

            box.Undo();
            Settle(host);
            Assert.Equal(FirstWording, vm.OutputText);
            Assert.Equal("совет", Assert.Single(vm.Insights).Current);
            Assert.False(vm.Insights[0].IsMissing);

            box.Redo();
            Settle(host);
            Assert.Equal(OtherWording, vm.OutputText);
            Assert.Empty(vm.Insights);

            ClickOn(host, ApplyButtons(host)[0]);
            Assert.Equal(FirstWording, vm.OutputText);
            box.Undo(); // the return to the original can be undone too
            Settle(host);
            Assert.Equal(OtherWording, vm.OutputText);
            vm.CommitOutputEdit();
            Assert.Equal(OtherWording, entry.Output);
        }
        finally { host.Close(); }
    }, NewInsight("advice", "совет", "рекомендацию"));

    static List<Button> ApplyButtons(Window host) =>
        host.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("alternativeApply")).ToList();

    [AvaloniaFact]
    public Task Alternatives_Apply_KeepsTheRowsInPlace() => WithAlternatives(async (vm, stub, _, _) =>
    {
        stub.Answer(string.Join(" ", Enumerable.Range(1, 90).Select(i => "слово" + i)), "Короткий вариант.");
        await vm.AlternativesAsync();
        var workspace = new TranslationWorkspace { DataContext = vm };
        var host = new Window { Width = 800, Height = 420, Content = workspace };
        host.Show();
        try
        {
            Settle(host);
            ClickOn(host, ApplyButtons(host)[1]);
            Settle(host);
            workspace.FindControl<ScrollViewer>("OutputScroll")!.ScrollToEnd();
            Settle(host);
            var button = ApplyButtons(host)[1];
            double Top() => button.TranslatePoint(default, host)!.Value.Y;
            vm.OutputText += " ещё"; // so that the row can be applied again
            Settle(host);
            var top = Top();
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(host);
            Assert.Equal(top, Top(), tolerance: 1);
        }
        finally { host.Close(); }
    });

    // ---- history file ----------------------------------------------------------

    [Fact]
    public void Alternatives_HistoryWithoutTheNewColumn_Opens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "old.db");
            using (var db = new HistoryDbContext(path)) db.Database.EnsureCreated();
            using (var raw = new SqliteConnection(HistoryDbContext.ConnectionString(path)))
            {
                raw.Open();
                using var drop = raw.CreateCommand();
                drop.CommandText = "ALTER TABLE \"Entries\" DROP COLUMN \"InsightVersionsJson\";";
                drop.ExecuteNonQuery();
            }
            using (var db = new HistoryDbContext(path))
            {
                History.EnsureColumns(db);
                Assert.Empty(db.Entries.ToList());
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---- diff ------------------------------------------------------------------

    static string DiffTextOf(DiffTextBlock block) => string.Concat(block.Inlines!.OfType<Run>().Select(r => r.Text));

    [AvaloniaFact]
    public void DiffText_ShowsOnlyNewWords_AndSeparatesReplacedOnes()
    {
        var block = new DiffTextBlock { OldText = "Le chien rapide dort", NewText = "Un chien agile dort", ShowRemoved = false };
        var host = new Window { Content = block };
        host.Show();
        Assert.Equal("Un chien agile dort", DiffTextOf(block));
        Assert.Equal(["Un", "agile"], block.Inlines!.OfType<Run>().Where(r => r.Background is not null).Select(r => r.Text));

        block.ShowRemoved = true;
        Assert.Equal("Le Un chien rapide agile dort", DiffTextOf(block));
        host.Close();
    }

    [AvaloniaFact]
    public void DiffText_Shortened_KeepsTheChangesAndTheirNeighbours()
    {
        string Filler(string word) => string.Join(" ", Enumerable.Repeat(word, 60));
        var old = $"{Filler("start")} one {Filler("middle")} two {Filler("end")}";
        var block = new DiffTextBlock { OldText = old, NewText = old.Replace(" one ", " FIRST ").Replace(" two ", " SECOND "), ShowRemoved = false, IsShortened = true };
        var host = new Window { Width = 400, Content = block };
        host.Show();
        var text = DiffTextOf(block);
        Assert.StartsWith("… start", text);
        Assert.Contains("start FIRST middle", text);
        Assert.Contains("middle SECOND end", text);
        Assert.EndsWith("end …", text);
        Assert.True(text.Length < 250, text);

        block.NewText = string.Join(" ", Enumerable.Range(1, 3000).Select(i => i % 2 == 0 ? "start" : "new" + i)); // all of it changed
        Assert.True(DiffTextOf(block).Length < 2500); // only six lines are visible

        block.OldText = block.NewText = string.Concat(Enumerable.Repeat("😀漢字", 200)); // no spaces, no changes
        Assert.EndsWith(" …", DiffTextOf(block));
        Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(DiffTextOf(block))));

        block.IsShortened = false;
        Assert.Equal(block.NewText, DiffTextOf(block));
        host.Close();
    }
}
